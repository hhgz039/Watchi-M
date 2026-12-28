using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;
using WatchiM.Audio;
using WatchiM.Models;
using Application = System.Windows.Application;

namespace WatchiM.Services;

/// <summary>
/// Manages the playlist collection, parallel folder import via bounded Channel, deduplication, and playback rules.
/// All mutations on <see cref="Tracks"/> and the play-next queue must execute on the UI thread.
/// </summary>
public sealed class PlaylistService
{
    private const int ImportChannelCapacity = 256;
    private const int MaxUiBatchSize = 128;

    private readonly MetadataService _metadataService;
    private readonly Stack<int> _shuffleHistory = new();
    private readonly List<TrackItem> _playNextQueue = [];
    private readonly HashSet<string> _trackPathIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasPeekedNext;
    private TrackItem? _peekedNextTrack;
    private TrackItem? _peekedForCurrentTrack;
    private PlaybackMode _peekedMode;
    private bool _peekedIsShuffle;
    private bool _peekedIsAutoAdvance;
    private int _peekedTracksCount = -1;
    private bool _suppressResetIndexRebuild;

    public BatchObservableCollection<TrackItem> Tracks { get; } = [];
    public int CurrentIndex { get; private set; } = -1;
    public TrackItem? CurrentTrack =>
        CurrentIndex >= 0 && CurrentIndex < Tracks.Count ? Tracks[CurrentIndex] : null;

    /// <summary>
    /// Raised whenever playlist mutations invalidate any previously peeked upcoming track.
    /// </summary>
    public event EventHandler? NextTrackInvalidated;

    public PlaylistService(MetadataService metadataService)
    {
        _metadataService = metadataService;
        Tracks.CollectionChanged += OnTracksCollectionChanged;
    }

    private void OnTracksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            if (!_suppressResetIndexRebuild)
            {
                _trackPathIndex.Clear();
                foreach (TrackItem item in Tracks)
                {
                    if (TryNormalizePath(item.FilePath, out string full))
                    {
                        _trackPathIndex.Add(full);
                    }
                }
            }
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (object? obj in e.OldItems)
                {
                    if (obj is TrackItem removed &&
                        TryNormalizePath(removed.FilePath, out string removedPath) &&
                        !Tracks.Any(t => TryNormalizePath(t.FilePath, out string p) &&
                                         string.Equals(p, removedPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        _trackPathIndex.Remove(removedPath);
                    }
                }
            }

            if (e.NewItems != null)
            {
                foreach (object? obj in e.NewItems)
                {
                    if (obj is TrackItem added && TryNormalizePath(added.FilePath, out string addedPath))
                    {
                        _trackPathIndex.Add(addedPath);
                    }
                }
            }
        }

        InvalidatePeekedNextTrack();
    }

    public IReadOnlyList<TrackItem> ImportPaths(IEnumerable<string> paths)
    {
        List<string> filesToAdd = DiscoverNewAudioFiles(paths);
        if (filesToAdd.Count == 0)
            return Array.Empty<TrackItem>();

        var added = new List<TrackItem>(filesToAdd.Count);
        foreach (string file in filesToAdd)
        {
            TrackItem item = _metadataService.ReadTrackMetadata(file);
            added.Add(item);
        }

        AddRangeWithIndexSync(added);
        return added;
    }

    private void AddRangeWithIndexSync(IReadOnlyList<TrackItem> items)
    {
        if (items.Count == 0)
            return;

        foreach (TrackItem item in items)
        {
            if (TryNormalizePath(item.FilePath, out string normalized))
            {
                _trackPathIndex.Add(normalized);
            }
        }

        _suppressResetIndexRebuild = true;
        try
        {
            Tracks.AddRange(items);
        }
        finally
        {
            _suppressResetIndexRebuild = false;
        }
    }

    public async Task<IReadOnlyList<TrackItem>> ImportPathsAsync(
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> pathSnapshot = paths as IReadOnlyList<string> ?? paths.ToList();
        if (pathSnapshot.Count == 0)
            return Array.Empty<TrackItem>();

        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        HashSet<string> existingSnapshot = dispatcher.CheckAccess()
            ? new HashSet<string>(_trackPathIndex, StringComparer.OrdinalIgnoreCase)
            : await dispatcher.InvokeAsync(
                () => new HashSet<string>(_trackPathIndex, StringComparer.OrdinalIgnoreCase),
                DispatcherPriority.Normal,
                cancellationToken).Task.ConfigureAwait(false);

        List<string> filesToAdd = await Task.Run(
            () => DiscoverAudioFiles(pathSnapshot, existingSnapshot, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (filesToAdd.Count == 0)
            return Array.Empty<TrackItem>();

        var trackChannel = Channel.CreateBounded<(int Index, TrackItem Item)>(new BoundedChannelOptions(ImportChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task producer = Task.Run(async () =>
        {
            try
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = ShaderAccelerationService.Instance.RecommendedBackgroundParallelism,
                    CancellationToken = producerCts.Token
                };

                await Parallel.ForEachAsync(Enumerable.Range(0, filesToAdd.Count), options, async (index, ct) =>
                {
                    if (ShaderAccelerationService.Instance.IsUserInteractionActive)
                    {
                        await Task.Delay(20, ct).ConfigureAwait(false);
                    }
                    TrackItem item = _metadataService.ReadTrackMetadata(filesToAdd[index]);
                    await trackChannel.Writer.WriteAsync((index, item), ct).ConfigureAwait(false);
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

        var allAdded = new List<TrackItem>(Math.Min(filesToAdd.Count, 256));
        var bufferedByIndex = new Dictionary<int, TrackItem>();
        int nextOrderedIndex = 0;
        var batch = new List<TrackItem>(MaxUiBatchSize);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        OperationCanceledException? cancelEx = null;

        void CollectContiguousReadyItems(int maxCount)
        {
            while (batch.Count < maxCount && bufferedByIndex.Remove(nextOrderedIndex, out TrackItem? orderedItem))
            {
                batch.Add(orderedItem);
                nextOrderedIndex++;
            }
        }

        async Task CommitBatchOnUiAsync(TrackItem[] snapshot)
        {
            var committed = new List<TrackItem>(snapshot.Length);
            await dispatcher.InvokeAsync(() =>
            {
                foreach (TrackItem item in snapshot)
                {
                    // Re-deduplicate against live _trackPathIndex on UI thread so concurrent imports cannot add duplicates.
                    if (TryNormalizePath(item.FilePath, out string normalized) && _trackPathIndex.Add(normalized))
                    {
                        committed.Add(item);
                    }
                }

                if (committed.Count > 0)
                {
                    _suppressResetIndexRebuild = true;
                    try
                    {
                        Tracks.AddRange(committed);
                    }
                    finally
                    {
                        _suppressResetIndexRebuild = false;
                    }
                }
            }, DispatcherPriority.Background, CancellationToken.None);

            if (committed.Count > 0)
            {
                allAdded.AddRange(committed);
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

                CollectContiguousReadyItems(MaxUiBatchSize);
                if (batch.Count > 0)
                {
                    TrackItem[] snapshot = batch.ToArray();
                    batch.Clear();
                    await CommitBatchOnUiAsync(snapshot).ConfigureAwait(false);
                }

                if (trackChannel.Reader.Completion.IsCompleted && bufferedByIndex.Count == 0)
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
            if (!trackChannel.Reader.Completion.IsCompleted)
            {
                try { producerCts.Cancel(); } catch (ObjectDisposedException) { }
            }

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

            // Flush contiguous items first, then any sparse tail items (e.g. cancelled mid-import) in index order.
            CollectContiguousReadyItems(int.MaxValue);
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
                for (int offset = 0; offset < batch.Count; offset += MaxUiBatchSize)
                {
                    int len = Math.Min(MaxUiBatchSize, batch.Count - offset);
                    TrackItem[] snapshot = batch.GetRange(offset, len).ToArray();
                    await CommitBatchOnUiAsync(snapshot).ConfigureAwait(false);
                }
                batch.Clear();
            }
        }

        if (cancelEx != null)
            throw cancelEx;

        return allAdded;
    }

    private static List<string> DiscoverAudioFiles(
        IEnumerable<string> paths,
        HashSet<string> existingSnapshot,
        CancellationToken cancellationToken)
    {
        var found = new List<string>();
        foreach (string rawPath in paths)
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
                int startIndex = found.Count;
                EnumerateAudioFilesInto(rawPath, found, existingSnapshot, cancellationToken);
                int addedCount = found.Count - startIndex;
                if (addedCount > 1)
                {
                    found.Sort(startIndex, addedCount, StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        return found;
    }

    private static void EnumerateAudioFilesInto(
        string rootDirectory,
        List<string> results,
        HashSet<string> seen,
        CancellationToken cancellationToken = default)
    {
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
                    if (AudioDecoderFactory.IsSupportedAudioFile(file) &&
                        TryNormalizePath(file, out string full) &&
                        seen.Add(full))
                    {
                        results.Add(full);
                    }
                }

                foreach (string subDir in Directory.EnumerateDirectories(dir))
                {
                    pending.Push(subDir);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip inaccessible folders without failing parent folder discovery.
            }
        }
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
        var existing = new HashSet<string>(_trackPathIndex, StringComparer.OrdinalIgnoreCase);
        return DiscoverAudioFiles(paths, existing, CancellationToken.None);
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
        InvalidatePeekedNextTrack();
        return (target, false);
    }

    public (TrackItem? Track, bool Added) EnqueueFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !AudioDecoderFactory.IsSupportedAudioFile(filePath))
            return (null, false);

        if (!TryNormalizePath(filePath, out string full))
            return (null, false);

        if (_trackPathIndex.Contains(full))
        {
            TrackItem? existing = Tracks.FirstOrDefault(
                t => TryNormalizePath(t.FilePath, out string candidate) &&
                     string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
                return (existing, false);
        }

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

        InvalidatePeekedNextTrack(notify: false);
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

        InvalidatePeekedNextTrack();
    }

    public void Clear()
    {
        Tracks.Clear();
        _shuffleHistory.Clear();
        _playNextQueue.Clear();
        CurrentIndex = -1;
        InvalidatePeekedNextTrack();
    }

    public void SyncFromLibrary(IEnumerable<LibrarySong> songs, string? activePath)
    {
        Tracks.Clear();
        _shuffleHistory.Clear();
        _playNextQueue.Clear();
        CurrentIndex = -1;

        var items = new List<TrackItem>();
        foreach (LibrarySong s in songs)
        {
            if (!TryNormalizePath(s.FilePath, out string full) ||
                !_trackPathIndex.Add(full) ||
                !File.Exists(full))
                continue;

            items.Add(new TrackItem
            {
                FilePath = full,
                Title = s.Title,
                Artist = s.Artist,
                Album = s.Album,
                Duration = s.Duration,
                FormatTag = s.FormatTag
            });
        }

        if (items.Count > 0)
        {
            _suppressResetIndexRebuild = true;
            try
            {
                Tracks.AddRange(items);
            }
            finally
            {
                _suppressResetIndexRebuild = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(activePath))
        {
            SelectByPath(activePath);
        }

        InvalidatePeekedNextTrack();
    }

    public int AppendFromLibrary(IEnumerable<LibrarySong> songs)
    {
        var items = new List<TrackItem>();
        foreach (LibrarySong s in songs)
        {
            if (!TryNormalizePath(s.FilePath, out string full) ||
                _trackPathIndex.Contains(full) ||
                !File.Exists(full))
            {
                continue;
            }

            _trackPathIndex.Add(full);
            items.Add(new TrackItem
            {
                FilePath = full,
                Title = s.Title,
                Artist = s.Artist,
                Album = s.Album,
                Duration = s.Duration,
                FormatTag = s.FormatTag
            });
        }

        if (items.Count == 0)
            return 0;

        _suppressResetIndexRebuild = true;
        try
        {
            Tracks.AddRange(items);
        }
        finally
        {
            _suppressResetIndexRebuild = false;
        }

        InvalidatePeekedNextTrack();
        return items.Count;
    }

    /// <summary>
    /// Clears any cached peeked upcoming track so the next peek/advance recomputes cleanly.
    /// </summary>
    public void InvalidatePeekedNextTrack(bool notify = true)
    {
        bool hadPeek = _hasPeekedNext;
        _hasPeekedNext = false;
        _peekedNextTrack = null;
        _peekedForCurrentTrack = null;
        _peekedTracksCount = -1;
        if (notify && (hadPeek || Tracks.Count > 0))
        {
            NextTrackInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Peeks the upcoming track without advancing queue or playback history state.
    /// In Shuffle mode, remembers the chosen candidate so subsequent consumption returns the same track.
    /// </summary>
    public TrackItem? PeekNextTrack(PlaybackMode mode, bool isShuffle, bool isAutoAdvance)
    {
        if (Tracks.Count == 0)
        {
            InvalidatePeekedNextTrack(notify: false);
            return null;
        }

        TrackItem? queuedCandidate = PeekPlayNextCandidate(prune: false);
        if (queuedCandidate != null)
        {
            CachePeekResult(queuedCandidate, mode, isShuffle, isAutoAdvance);
            return queuedCandidate;
        }

        if (HasValidCachedPeek(mode, isShuffle, isAutoAdvance))
        {
            return _peekedNextTrack;
        }

        TrackItem? computed = ComputeFallbackNextTrack(mode, isShuffle, isAutoAdvance);
        CachePeekResult(computed, mode, isShuffle, isAutoAdvance);
        return computed;
    }

    public TrackItem? GetNextTrack(PlaybackMode mode, bool isShuffle, bool isAutoAdvance)
    {
        if (Tracks.Count == 0)
        {
            InvalidatePeekedNextTrack(notify: false);
            return null;
        }

        TrackItem? queuedCandidate = PeekPlayNextCandidate(prune: true);
        if (queuedCandidate != null)
        {
            InvalidatePeekedNextTrack(notify: false);
            return queuedCandidate;
        }

        if (HasValidCachedPeek(mode, isShuffle, isAutoAdvance))
        {
            TrackItem? cached = _peekedNextTrack;
            InvalidatePeekedNextTrack(notify: false);
            return cached;
        }

        InvalidatePeekedNextTrack(notify: false);
        return ComputeFallbackNextTrack(mode, isShuffle, isAutoAdvance);
    }

    private TrackItem? PeekPlayNextCandidate(bool prune)
    {
        for (int i = 0; i < _playNextQueue.Count; i++)
        {
            TrackItem candidate = _playNextQueue[i];
            if (!Tracks.Contains(candidate) || ReferenceEquals(candidate, CurrentTrack))
            {
                if (prune)
                {
                    _playNextQueue.RemoveAt(i);
                    i--;
                }
                continue;
            }

            return candidate;
        }

        return null;
    }

    private bool HasValidCachedPeek(PlaybackMode mode, bool isShuffle, bool isAutoAdvance)
    {
        if (!_hasPeekedNext)
            return false;

        if (!ReferenceEquals(_peekedForCurrentTrack, CurrentTrack) ||
            _peekedMode != mode ||
            _peekedIsShuffle != isShuffle ||
            _peekedIsAutoAdvance != isAutoAdvance ||
            _peekedTracksCount != Tracks.Count)
        {
            return false;
        }

        if (_peekedNextTrack != null && !Tracks.Contains(_peekedNextTrack))
            return false;

        return true;
    }

    private void CachePeekResult(TrackItem? candidate, PlaybackMode mode, bool isShuffle, bool isAutoAdvance)
    {
        _hasPeekedNext = true;
        _peekedNextTrack = candidate;
        _peekedForCurrentTrack = CurrentTrack;
        _peekedMode = mode;
        _peekedIsShuffle = isShuffle;
        _peekedIsAutoAdvance = isAutoAdvance;
        _peekedTracksCount = Tracks.Count;
    }

    private TrackItem? ComputeFallbackNextTrack(PlaybackMode mode, bool isShuffle, bool isAutoAdvance)
    {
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
