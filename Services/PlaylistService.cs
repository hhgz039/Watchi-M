using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;
using WatchiM.Audio;
using WatchiM.Models;
using Application = System.Windows.Application;

namespace WatchiM.Services;

/// <summary>
/// Manages the playlist collection, parallel folder import via Channel, deduplication, and playback rules.
/// All mutations on <see cref="Tracks"/> and the play-next queue must execute on the UI thread.
/// </summary>
public sealed class PlaylistService
{
    private readonly MetadataService _metadataService;
    private readonly Stack<int> _shuffleHistory = new();
    private readonly List<TrackItem> _playNextQueue = [];

    public ObservableCollection<TrackItem> Tracks { get; } = [];
    public int CurrentIndex { get; private set; } = -1;
    public TrackItem? CurrentTrack =>
        CurrentIndex >= 0 && CurrentIndex < Tracks.Count ? Tracks[CurrentIndex] : null;

    public PlaylistService(MetadataService metadataService)
    {
        _metadataService = metadataService;
    }

    public IReadOnlyList<TrackItem> ImportPaths(IEnumerable<string> paths)
    {
        List<string> filesToAdd = DiscoverNewAudioFiles(paths);
        var added = new List<TrackItem>(filesToAdd.Count);
        foreach (string file in filesToAdd)
        {
            TrackItem item = _metadataService.ReadTrackMetadata(file);
            Tracks.Add(item);
            added.Add(item);
        }

        return added;
    }

    public async Task<IReadOnlyList<TrackItem>> ImportPathsAsync(
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        var pathSnapshot = paths.ToList();
        var existingSnapshot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TrackItem t in Tracks)
        {
            if (TryNormalizePath(t.FilePath, out string normalized))
            {
                existingSnapshot.Add(normalized);
            }
        }

        List<string> filesToAdd = await Task.Run(() =>
        {
            var found = new List<string>();
            foreach (string rawPath in pathSnapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                if (File.Exists(rawPath) && AudioDecoderFactory.IsSupportedAudioFile(rawPath))
                {
                    if (TryNormalizePath(rawPath, out string full) && existingSnapshot.Add(full))
                    {
                        found.Add(full);
                    }
                }
                else if (Directory.Exists(rawPath))
                {
                    foreach (string file in EnumerateAudioFilesSafe(rawPath, cancellationToken)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        if (TryNormalizePath(file, out string full) && existingSnapshot.Add(full))
                        {
                            found.Add(full);
                        }
                    }
                }
            }
            return found;
        }, cancellationToken).ConfigureAwait(false);

        if (filesToAdd.Count == 0)
            return Array.Empty<TrackItem>();

        var trackChannel = Channel.CreateUnbounded<(int Index, TrackItem Item)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        Task producer = Task.Run(async () =>
        {
            try
            {
                var indexedFiles = filesToAdd.Select((file, index) => (Index: index, File: file));
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = ShaderAccelerationService.Instance.RecommendedBackgroundParallelism,
                    CancellationToken = cancellationToken
                };

                await Parallel.ForEachAsync(indexedFiles, options, async (entry, ct) =>
                {
                    if (ShaderAccelerationService.Instance.IsUserInteractionActive)
                    {
                        await Task.Delay(20, ct).ConfigureAwait(false);
                    }
                    TrackItem item = _metadataService.ReadTrackMetadata(entry.File);
                    await trackChannel.Writer.WriteAsync((entry.Index, item), ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Graceful stop on cancellation; tail flush below preserves already-decoded tracks.
            }
            finally
            {
                trackChannel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        var allAdded = new List<TrackItem>(filesToAdd.Count);
        var bufferedByIndex = new Dictionary<int, TrackItem>();
        int nextOrderedIndex = 0;
        var batch = new List<TrackItem>(64);
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        OperationCanceledException? cancelEx = null;

        void CollectContiguousReadyItems()
        {
            while (bufferedByIndex.Remove(nextOrderedIndex, out TrackItem? orderedItem))
            {
                batch.Add(orderedItem);
                nextOrderedIndex++;
            }
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                while (trackChannel.Reader.TryRead(out var entry))
                {
                    bufferedByIndex[entry.Index] = entry.Item;
                }

                CollectContiguousReadyItems();
                if (batch.Count > 0)
                {
                    TrackItem[] snapshot = batch.ToArray();
                    batch.Clear();
                    allAdded.AddRange(snapshot);
                    await dispatcher.InvokeAsync(() =>
                    {
                        foreach (TrackItem item in snapshot)
                        {
                            Tracks.Add(item);
                        }
                    }, DispatcherPriority.Background, CancellationToken.None);
                }

                if (trackChannel.Reader.Completion.IsCompleted)
                    break;

                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException ex)
        {
            cancelEx = ex;
        }
        finally
        {
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Already tracked in cancelEx.
            }

            while (trackChannel.Reader.TryRead(out var tail))
            {
                bufferedByIndex[tail.Index] = tail.Item;
            }

            // Flush any contiguous items first, then remaining items (when cancelled mid-import) in index order.
            CollectContiguousReadyItems();
            if (bufferedByIndex.Count > 0)
            {
                foreach (var kv in bufferedByIndex.OrderBy(kv => kv.Key))
                {
                    batch.Add(kv.Value);
                }
                bufferedByIndex.Clear();
            }

            if (batch.Count > 0)
            {
                TrackItem[] snapshot = batch.ToArray();
                batch.Clear();
                allAdded.AddRange(snapshot);
                await dispatcher.InvokeAsync(() =>
                {
                    foreach (TrackItem item in snapshot)
                    {
                        Tracks.Add(item);
                    }
                }, DispatcherPriority.Background, CancellationToken.None);
            }
        }

        if (cancelEx != null)
            throw cancelEx;

        return allAdded;
    }

    private static List<string> EnumerateAudioFilesSafe(string rootDirectory, CancellationToken cancellationToken = default)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(rootDirectory);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    if (AudioDecoderFactory.IsSupportedAudioFile(file))
                    {
                        results.Add(file);
                    }
                }

                foreach (string subDir in Directory.EnumerateDirectories(dir))
                {
                    pending.Push(subDir);
                }
            }
            catch
            {
                // Skip inaccessible folders without failing parent folder discovery.
            }
        }

        return results;
    }

    private static bool TryNormalizePath(string? rawPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        try
        {
            fullPath = Path.GetFullPath(rawPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private List<string> DiscoverNewAudioFiles(IEnumerable<string> paths)
    {
        var filesToAdd = new List<string>();
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TrackItem t in Tracks)
        {
            if (TryNormalizePath(t.FilePath, out string normalized))
            {
                existing.Add(normalized);
            }
        }

        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            if (File.Exists(rawPath) && AudioDecoderFactory.IsSupportedAudioFile(rawPath))
            {
                if (TryNormalizePath(rawPath, out string full) && existing.Add(full))
                    filesToAdd.Add(full);
            }
            else if (Directory.Exists(rawPath))
            {
                foreach (string file in EnumerateAudioFilesSafe(rawPath)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (TryNormalizePath(file, out string full) && existing.Add(full))
                        filesToAdd.Add(full);
                }
            }
        }

        return filesToAdd;
    }

    public TrackItem? CreateTrackFromFileOrHint(string filePath, LibrarySong? hint = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !AudioDecoderFactory.IsSupportedAudioFile(filePath) || !File.Exists(filePath))
            return null;

        if (!TryNormalizePath(filePath, out string full))
            return null;

        if (hint != null)
        {
            return new TrackItem
            {
                FilePath = full,
                Title = hint.Title,
                Artist = hint.Artist,
                Album = hint.Album,
                Duration = hint.Duration,
                FormatTag = hint.FormatTag
            };
        }

        return _metadataService.ReadTrackMetadata(full);
    }

    public (TrackItem? Track, bool IsAlreadyPlaying) QueueAsNextTrack(TrackItem preparedTrack)
    {
        if (!TryNormalizePath(preparedTrack.FilePath, out string full))
            return (null, false);

        int existingIdx = -1;
        for (int i = 0; i < Tracks.Count; i++)
        {
            if (TryNormalizePath(Tracks[i].FilePath, out string candidatePath) &&
                string.Equals(candidatePath, full, StringComparison.OrdinalIgnoreCase))
            {
                existingIdx = i;
                break;
            }
        }

        if (existingIdx >= 0 && existingIdx == CurrentIndex)
            return (Tracks[existingIdx], true);

        _playNextQueue.RemoveAll(t =>
            ReferenceEquals(t, preparedTrack) ||
            (TryNormalizePath(t.FilePath, out string qp) && string.Equals(qp, full, StringComparison.OrdinalIgnoreCase)));

        TrackItem target;
        int queueDepth = _playNextQueue.Count;
        if (existingIdx >= 0)
        {
            target = Tracks[existingIdx];
            int rawInsert = CurrentIndex >= 0
                ? (existingIdx < CurrentIndex ? CurrentIndex + queueDepth : CurrentIndex + 1 + queueDepth)
                : queueDepth;
            int insertIdx = Math.Clamp(rawInsert, 0, Math.Max(0, Tracks.Count - 1));
            if (existingIdx != insertIdx)
            {
                Tracks.Move(existingIdx, insertIdx);
                if (existingIdx < CurrentIndex && insertIdx >= CurrentIndex)
                {
                    CurrentIndex--;
                }
                else if (existingIdx > CurrentIndex && insertIdx <= CurrentIndex)
                {
                    CurrentIndex++;
                }
                _shuffleHistory.Clear();
            }
        }
        else
        {
            target = preparedTrack;
            int insertIdx = CurrentIndex >= 0
                ? Math.Min(CurrentIndex + 1 + queueDepth, Tracks.Count)
                : Math.Min(queueDepth, Tracks.Count);
            Tracks.Insert(insertIdx, target);
            _shuffleHistory.Clear();
        }

        // Preserve FIFO play-next order: first queued plays first right after CurrentTrack.
        _playNextQueue.Add(target);
        return (target, false);
    }

    public (TrackItem? Track, bool Added) EnqueueFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !AudioDecoderFactory.IsSupportedAudioFile(filePath))
            return (null, false);

        if (!TryNormalizePath(filePath, out string full))
            return (null, false);

        TrackItem? existing = Tracks.FirstOrDefault(
            t => TryNormalizePath(t.FilePath, out string candidate) &&
                 string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            return (existing, false);

        TrackItem item = _metadataService.ReadTrackMetadata(full);
        Tracks.Add(item);
        return (item, true);
    }

    public void SetCurrentTrack(TrackItem? track)
    {
        if (track != null)
        {
            _playNextQueue.Remove(track);
        }

        bool found = false;
        for (int i = 0; i < Tracks.Count; i++)
        {
            bool match = ReferenceEquals(Tracks[i], track);
            Tracks[i].IsPlaying = match;
            if (match)
            {
                found = true;
                if (CurrentIndex >= 0 && CurrentIndex != i)
                {
                    _shuffleHistory.Push(CurrentIndex);
                }
                CurrentIndex = i;
            }
        }

        if (track == null || !found)
        {
            CurrentIndex = -1;
        }
    }

    public TrackItem? SelectByPath(string? filePath)
    {
        if (!TryNormalizePath(filePath, out string full))
            return null;

        for (int i = 0; i < Tracks.Count; i++)
        {
            if (TryNormalizePath(Tracks[i].FilePath, out string candidate) &&
                string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase))
            {
                SetCurrentTrack(Tracks[i]);
                return Tracks[i];
            }
        }

        return null;
    }

    public void RemoveTrack(TrackItem track)
    {
        _playNextQueue.Remove(track);
        int idx = Tracks.IndexOf(track);
        if (idx < 0)
            return;

        Tracks.RemoveAt(idx);
        _shuffleHistory.Clear();

        if (Tracks.Count == 0)
        {
            CurrentIndex = -1;
        }
        else if (idx < CurrentIndex)
        {
            CurrentIndex--;
        }
        else if (idx == CurrentIndex)
        {
            CurrentIndex = -1;
        }
    }

    public void Clear()
    {
        Tracks.Clear();
        _shuffleHistory.Clear();
        _playNextQueue.Clear();
        CurrentIndex = -1;
    }

    public void SyncFromLibrary(IEnumerable<LibrarySong> songs, string? activePath)
    {
        Tracks.Clear();
        _shuffleHistory.Clear();
        _playNextQueue.Clear();
        CurrentIndex = -1;

        foreach (LibrarySong s in songs)
        {
            if (string.IsNullOrWhiteSpace(s.FilePath) || !File.Exists(s.FilePath))
                continue;

            var item = new TrackItem
            {
                FilePath = s.FilePath,
                Title = s.Title,
                Artist = s.Artist,
                Album = s.Album,
                Duration = s.Duration,
                FormatTag = s.FormatTag
            };
            Tracks.Add(item);
        }

        if (!string.IsNullOrWhiteSpace(activePath))
        {
            SelectByPath(activePath);
        }
    }

    public TrackItem? GetNextTrack(PlaybackMode mode, bool isShuffle, bool isAutoAdvance)
    {
        if (Tracks.Count == 0)
            return null;

        // Drain FIFO play-next queue while pruning stale/missing items.
        while (_playNextQueue.Count > 0)
        {
            TrackItem candidate = _playNextQueue[0];
            if (!Tracks.Contains(candidate))
            {
                _playNextQueue.RemoveAt(0);
                continue;
            }
            if (ReferenceEquals(candidate, CurrentTrack))
            {
                _playNextQueue.RemoveAt(0);
                continue;
            }
            return candidate;
        }

        if (isAutoAdvance && mode == PlaybackMode.SingleLoop && CurrentTrack != null)
        {
            return CurrentTrack;
        }

        bool useShuffle = isShuffle || mode == PlaybackMode.Shuffle;
        if (useShuffle && (!isAutoAdvance || mode != PlaybackMode.SingleLoop))
        {
            if (Tracks.Count == 1)
                return Tracks[0];

            int next;
            do
            {
                next = Random.Shared.Next(Tracks.Count);
            } while (next == CurrentIndex);

            return Tracks[next];
        }

        int nextIndex = CurrentIndex + 1;
        if (nextIndex >= Tracks.Count)
        {
            if (isAutoAdvance && mode == PlaybackMode.Sequential)
                return null;
            nextIndex = 0;
        }

        return Tracks[nextIndex];
    }

    public TrackItem? GetPreviousTrack(bool isShuffle)
    {
        if (Tracks.Count == 0)
            return null;

        if (isShuffle)
        {
            while (_shuffleHistory.Count > 0)
            {
                int prevIdx = _shuffleHistory.Pop();
                if (prevIdx >= 0 && prevIdx < Tracks.Count && prevIdx != CurrentIndex)
                {
                    return Tracks[prevIdx];
                }
            }

            if (Tracks.Count > 1)
            {
                int rand;
                do
                {
                    rand = Random.Shared.Next(Tracks.Count);
                } while (rand == CurrentIndex);
                return Tracks[rand];
            }
        }

        int target = CurrentIndex <= 0 ? Tracks.Count - 1 : CurrentIndex - 1;
        return Tracks[target];
    }
}
