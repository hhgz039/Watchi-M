using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using WatchiM.Audio;
using WatchiM.Models;

namespace WatchiM.Services;

/// <summary>
/// Indexes local music folders using Parallel.ForEachAsync + Channel&lt;T&gt; + 50ms PeriodicTimer
/// so startup hydration and large folder scans never block the UI thread.
/// </summary>
public sealed class MusicLibraryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly MetadataService _metadataService;
    private readonly string _rootDir;
    private readonly string _libraryPath;
    private readonly string _backupPath;
    private readonly string _coverCacheDir;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly object _dataMutationLock = new();
    private readonly HashSet<string> _pendingRemovalsDuringHydration = new(StringComparer.OrdinalIgnoreCase);
    private Task? _hydrationTask;
    private volatile bool _isHydrating;

    public string? LastLoadWarning { get; private set; }

    public LibraryData Data { get; private set; } = new();

    public MusicLibraryService(MetadataService metadataService)
    {
        _metadataService = metadataService;
        string appData = string.Empty;
        try { appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); } catch { }
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Path.GetTempPath();
        }

        _rootDir = Path.Combine(appData, "Watchi M");
        _libraryPath = Path.Combine(_rootDir, "library.json");
        _backupPath = Path.Combine(_rootDir, "library.json.bak");
        _coverCacheDir = Path.Combine(_rootDir, "covers");
    }

    public static bool TryNormalizePath(string? rawPath, out string fullPath)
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

    private LibraryData ReadLibraryFromDisk()
    {
        LastLoadWarning = null;
        if (!File.Exists(_libraryPath))
        {
            if (File.Exists(_backupPath) && TryDeserialize(_backupPath, out LibraryData? fromBak))
            {
                LastLoadWarning = "音乐库索引缺失，已从备份恢复。";
                return SanitizeLibraryData(fromBak!);
            }
            return new LibraryData();
        }

        if (TryDeserialize(_libraryPath, out LibraryData? loaded))
        {
            return SanitizeLibraryData(loaded!);
        }

        try
        {
            Directory.CreateDirectory(_rootDir);
            string corruptBackup = Path.Combine(_rootDir, $"library.json.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            File.Move(_libraryPath, corruptBackup, overwrite: true);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MusicLibraryService] Failed to archive corrupt library index: {ex.Message}");
        }

        if (File.Exists(_backupPath) && TryDeserialize(_backupPath, out LibraryData? recovered))
        {
            LastLoadWarning = "音乐库索引已损坏（旧文件已保留），已从上次备份恢复。";
            return SanitizeLibraryData(recovered!);
        }

        LastLoadWarning = "音乐库索引已损坏（旧文件已保留），已重置为空库。";
        return new LibraryData();
    }

    private static bool TryDeserialize(string path, out LibraryData? data)
    {
        data = null;
        try
        {
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return false;

            data = JsonSerializer.Deserialize<LibraryData>(json, JsonOptions);
            return data != null;
        }
        catch
        {
            return false;
        }
    }

    private static LibraryData SanitizeLibraryData(LibraryData data)
    {
        data.Folders ??= [];
        data.Songs ??= [];
        data.Playlists ??= [];

        var cleanFolders = new List<string>(data.Folders.Count);
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in data.Folders)
        {
            if (TryNormalizePath(f, out string normalized) && seenFolders.Add(normalized))
            {
                cleanFolders.Add(normalized);
            }
        }
        data.Folders = cleanFolders;

        var cleanSongs = new List<LibrarySong>(data.Songs.Count);
        var seenSongs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LibrarySong? song in data.Songs)
        {
            if (song == null || !TryNormalizePath(song.FilePath, out string normalizedPath))
                continue;
            if (!seenSongs.Add(normalizedPath))
                continue;

            song.Title ??= string.Empty;
            song.Artist ??= string.Empty;
            song.Album ??= string.Empty;
            song.FormatTag ??= string.Empty;
            if (!double.IsFinite(song.DurationSeconds) || song.DurationSeconds < 0)
            {
                song.DurationSeconds = 0;
            }
            cleanSongs.Add(song);
        }
        data.Songs = cleanSongs;

        foreach (CustomPlaylist? playlist in data.Playlists)
        {
            if (playlist == null)
                continue;

            playlist.Name ??= "未命名歌单";
            playlist.SongPaths = (playlist.SongPaths ?? [])
                .Where(p => TryNormalizePath(p, out _))
                .ToList();
        }
        data.Playlists = data.Playlists.Where(p => p != null).ToList();
        return data;
    }

    public void Load()
    {
        lock (_dataMutationLock)
        {
            Data = ReadLibraryFromDisk();
        }
    }

    public Task LoadAndHydrateAsync(
        Action<IReadOnlyList<LibrarySong>> onBatchReady,
        Action<LibraryData> onIndexLoaded,
        CancellationToken cancellationToken = default)
    {
        Task task = LoadAndHydrateCoreAsync(onBatchReady, onIndexLoaded, cancellationToken);
        _hydrationTask = task;
        return task;
    }

    private async Task LoadAndHydrateCoreAsync(
        Action<IReadOnlyList<LibrarySong>> onBatchReady,
        Action<LibraryData> onIndexLoaded,
        CancellationToken cancellationToken = default)
    {
        _isHydrating = true;
        _pendingRemovalsDuringHydration.Clear();
        try
        {
            LibraryData loaded = await Task.Run(ReadLibraryFromDisk, cancellationToken).ConfigureAwait(false);

            lock (_dataMutationLock)
            {
                Data = loaded;
            }
            onIndexLoaded(loaded);

            if (loaded.Songs.Count == 0)
                return;

            var rawSongs = loaded.Songs.ToList();
            var validatedChannel = Channel.CreateUnbounded<LibrarySong>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            var validSongsBag = new System.Collections.Concurrent.ConcurrentBag<LibrarySong>();

            Task producer = Task.Run(async () =>
            {
                try
                {
                    var parallelOptions = new ParallelOptions
                    {
                        MaxDegreeOfParallelism = ShaderAccelerationService.Instance.RecommendedBackgroundParallelism,
                        CancellationToken = cancellationToken
                    };

                    await Parallel.ForEachAsync(
                        rawSongs.Select((song, idx) => (song, idx)),
                        parallelOptions,
                        async (entry, ct) =>
                        {
                            if (ShaderAccelerationService.Instance.IsUserInteractionActive)
                            {
                                await Task.Delay(20, ct).ConfigureAwait(false);
                            }
                            LibrarySong song = entry.song;
                            if (!TryNormalizePath(song.FilePath, out string fullPath) || !File.Exists(fullPath))
                                return;

                            if (song.CustomOrder == 0 && entry.idx > 0)
                            {
                                song.CustomOrder = entry.idx;
                            }

                            if (song.FileSizeBytes <= 0 || song.AddedAtUtc == default)
                            {
                                try
                                {
                                    var fi = new FileInfo(fullPath);
                                    if (song.FileSizeBytes <= 0) song.FileSizeBytes = fi.Length;
                                    if (song.AddedAtUtc == default) song.AddedAtUtc = fi.CreationTimeUtc;
                                }
                                catch
                                {
                                    if (song.AddedAtUtc == default) song.AddedAtUtc = DateTime.UtcNow;
                                }
                            }

                            if (!string.IsNullOrWhiteSpace(song.CoverCachePath) &&
                                !song.CoverCachePath.EndsWith("_hd.png", StringComparison.OrdinalIgnoreCase))
                            {
                                string hdCandidate = Path.Combine(
                                    _coverCacheDir,
                                    Path.GetFileNameWithoutExtension(song.CoverCachePath) + "_hd.png");
                                if (File.Exists(hdCandidate))
                                {
                                    song.CoverCachePath = hdCandidate;
                                }
                            }

                            song.CoverThumbnail = MetadataService.LoadThumbnail(song.CoverCachePath);
                            validSongsBag.Add(song);
                            await validatedChannel.Writer.WriteAsync(song, ct).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stop gracefully.
                }
                finally
                {
                    validatedChannel.Writer.TryComplete();
                }
            }, CancellationToken.None);

            await DrainChannelIn50MsBatchesAsync(
                validatedChannel.Reader,
                onBatchReady,
                cancellationToken).ConfigureAwait(false);

            try { await producer.ConfigureAwait(false); } catch (OperationCanceledException) { }

            lock (_dataMutationLock)
            {
                loaded.Songs = validSongsBag
                    .Where(s => !_pendingRemovalsDuringHydration.Contains(s.NormalizedPath))
                    .OrderBy(s => s.CustomOrder)
                    .ToList();
                _pendingRemovalsDuringHydration.Clear();
            }
        }
        finally
        {
            _isHydrating = false;
        }
    }

    public void Save()
    {
        _ = SaveAsync().ContinueWith(
            t => Trace.WriteLine($"[MusicLibraryService] Background save failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public async Task SaveAsync()
    {
        string snapshotJson;
        try
        {
            LibraryData snapshot;
            lock (_dataMutationLock)
            {
                snapshot = new LibraryData
                {
                    Folders = Data.Folders.ToList(),
                    Songs = Data.Songs.ToList(),
                    Playlists = Data.Playlists.Select(p => new CustomPlaylist
                    {
                        Id = p.Id,
                        Name = p.Name,
                        SongPaths = p.SongPaths.ToList()
                    }).ToList()
                };
            }
            snapshotJson = JsonSerializer.Serialize(snapshot, JsonOptions);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MusicLibraryService] Serialize failed: {ex.Message}");
            return;
        }

        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_rootDir);
            string tmp = _libraryPath + ".tmp";
            await File.WriteAllTextAsync(tmp, snapshotJson).ConfigureAwait(false);
            if (File.Exists(_libraryPath))
            {
                File.Copy(_libraryPath, _backupPath, overwrite: true);
            }
            File.Move(tmp, _libraryPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MusicLibraryService] Write failed: {ex.Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>
    /// Upgrades legacy 96px cover caches to 320px HD thumbnails in parallel background threads.
    /// </summary>
    public async Task<bool> UpgradeLegacyThumbnailsAsync(CancellationToken cancellationToken = default)
    {
        List<LibrarySong> legacySongs;
        lock (_dataMutationLock)
        {
            legacySongs = Data.Songs
                .Where(s => !string.IsNullOrWhiteSpace(s.CoverCachePath) &&
                            !s.CoverCachePath.EndsWith("_hd.png", StringComparison.OrdinalIgnoreCase) &&
                            TryNormalizePath(s.FilePath, out string fp) &&
                            File.Exists(fp))
                .ToList();
        }

        if (legacySongs.Count == 0)
            return false;

        int upgradedCount = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = ShaderAccelerationService.Instance.RecommendedBackgroundParallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(legacySongs, parallelOptions, async (song, ct) =>
        {
            if (ShaderAccelerationService.Instance.IsUserInteractionActive)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            string? hdPath = _metadataService.SaveThumbnailToCache(song.FilePath, _coverCacheDir);
            if (!string.IsNullOrWhiteSpace(hdPath))
            {
                song.CoverCachePath = hdPath;
                song.CoverThumbnail = MetadataService.LoadThumbnail(hdPath);
                Interlocked.Increment(ref upgradedCount);
            }
        }).ConfigureAwait(false);

        if (upgradedCount > 0)
        {
            await SaveAsync().ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public async Task<IReadOnlyList<LibrarySong>> ScanFoldersAsync(
        IEnumerable<string> folders,
        Action<IReadOnlyList<LibrarySong>, int>? onBatchAdded = null,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Wait for startup index load/hydration if still in flight so Data.Songs cannot be overwritten.
        if (_hydrationTask != null && !_hydrationTask.IsCompleted)
        {
            try { await _hydrationTask.ConfigureAwait(false); } catch { }
        }

        var targetFolders = new List<string>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in folders)
        {
            if (TryNormalizePath(f, out string normalized) && Directory.Exists(normalized) && seenFolders.Add(normalized))
            {
                targetFolders.Add(normalized);
            }
        }

        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_dataMutationLock)
        {
            foreach (string folder in targetFolders)
            {
                if (!Data.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    Data.Folders.Add(folder);
                }
            }

            foreach (LibrarySong s in Data.Songs)
            {
                if (!string.IsNullOrEmpty(s.NormalizedPath))
                {
                    existingPaths.Add(s.NormalizedPath);
                }
            }
        }

        int skippedSubdirs = 0;
        List<string> pendingFiles = await Task.Run(() =>
        {
            var found = new List<string>();
            var stack = new Stack<string>();
            foreach (string folder in targetFolders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stack.Push(folder);
                while (stack.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string currentDir = stack.Pop();
                    try
                    {
                        foreach (string rawFile in Directory.EnumerateFiles(currentDir))
                        {
                            if (AudioDecoderFactory.IsSupportedAudioFile(rawFile) &&
                                TryNormalizePath(rawFile, out string full) &&
                                existingPaths.Add(full))
                            {
                                found.Add(full);
                            }
                        }

                        foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                        {
                            stack.Push(subDir);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        Interlocked.Increment(ref skippedSubdirs);
                    }
                }
            }

            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }, cancellationToken).ConfigureAwait(false);

        if (skippedSubdirs > 0)
        {
            Trace.WriteLine($"[MusicLibraryService] Skipped {skippedSubdirs} inaccessible directories during library scan.");
        }

        if (pendingFiles.Count == 0)
        {
            await SaveAsync().ConfigureAwait(false);
            return Array.Empty<LibrarySong>();
        }

        var songChannel = Channel.CreateUnbounded<LibrarySong>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        int processedCount = 0;
        var allAdded = new List<LibrarySong>(pendingFiles.Count);

        Task producer = Task.Run(async () =>
        {
            try
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = ShaderAccelerationService.Instance.RecommendedBackgroundParallelism,
                    CancellationToken = cancellationToken
                };

                await Parallel.ForEachAsync(pendingFiles, parallelOptions, async (file, ct) =>
                {
                    if (ShaderAccelerationService.Instance.IsUserInteractionActive)
                    {
                        await Task.Delay(20, ct).ConfigureAwait(false);
                    }
                    LibrarySong song = _metadataService.ReadLibrarySong(file, _coverCacheDir);
                    await songChannel.Writer.WriteAsync(song, ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Graceful stop.
            }
            finally
            {
                songChannel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        await DrainChannelIn50MsBatchesAsync(
            songChannel.Reader,
            batch =>
            {
                allAdded.AddRange(batch);
                processedCount += batch.Count;
                onBatchAdded?.Invoke(batch, processedCount);
                progress?.Report(processedCount);
            },
            cancellationToken).ConfigureAwait(false);

        try { await producer.ConfigureAwait(false); } catch (OperationCanceledException) { }

        if (allAdded.Count > 0)
        {
            lock (_dataMutationLock)
            {
                int nextOrder = Data.Songs.Count > 0 ? Data.Songs.Max(s => s.CustomOrder) + 1 : 0;
                foreach (LibrarySong s in allAdded)
                {
                    s.CustomOrder = nextOrder++;
                }
                Data.Songs.AddRange(allAdded);
            }
        }

        await SaveAsync().ConfigureAwait(false);
        return allAdded;
    }

    private static async Task DrainChannelIn50MsBatchesAsync<T>(
        ChannelReader<T> reader,
        Action<IReadOnlyList<T>> handleBatch,
        CancellationToken cancellationToken)
    {
        var batchBuffer = new List<T>(64);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));

        while (!cancellationToken.IsCancellationRequested)
        {
            while (reader.TryRead(out T? item))
            {
                batchBuffer.Add(item);
            }

            if (batchBuffer.Count > 0)
            {
                handleBatch(batchBuffer.ToArray());
                batchBuffer.Clear();
            }

            if (reader.Completion.IsCompleted)
                break;

            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        while (reader.TryRead(out T? tailItem))
        {
            batchBuffer.Add(tailItem);
        }

        if (batchBuffer.Count > 0)
        {
            handleBatch(batchBuffer.ToArray());
            batchBuffer.Clear();
        }
    }

    public void MoveSongOrder(LibrarySong song, int delta, CustomPlaylist? activePlaylist)
    {
        string full = song.NormalizedPath;
        if (string.IsNullOrEmpty(full))
            return;

        lock (_dataMutationLock)
        {
            if (activePlaylist != null)
            {
                int idx = activePlaylist.SongPaths.FindIndex(
                    p => TryNormalizePath(p, out string normalized) &&
                         string.Equals(normalized, full, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                    return;

                int target = Math.Clamp(idx + delta, 0, activePlaylist.SongPaths.Count - 1);
                if (target == idx)
                    return;

                string item = activePlaylist.SongPaths[idx];
                activePlaylist.SongPaths.RemoveAt(idx);
                activePlaylist.SongPaths.Insert(target, item);
                Save();
                return;
            }

            List<LibrarySong> ordered = Data.Songs.OrderBy(s => s.CustomOrder).ToList();
            int songIdx = ordered.IndexOf(song);
            if (songIdx < 0)
                return;

            int swapIdx = Math.Clamp(songIdx + delta, 0, ordered.Count - 1);
            if (swapIdx == songIdx)
                return;

            ordered.RemoveAt(songIdx);
            ordered.Insert(swapIdx, song);
            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].CustomOrder = i;
            }
        }
        Save();
    }

    public void RemoveSongFromLibrary(LibrarySong song)
    {
        string full = song.NormalizedPath;
        if (string.IsNullOrEmpty(full))
            return;

        lock (_dataMutationLock)
        {
            if (_isHydrating)
            {
                _pendingRemovalsDuringHydration.Add(full);
            }

            Data.Songs.RemoveAll(s => string.Equals(s.NormalizedPath, full, StringComparison.OrdinalIgnoreCase));
            foreach (CustomPlaylist playlist in Data.Playlists)
            {
                playlist.SongPaths.RemoveAll(
                    p => TryNormalizePath(p, out string normalized) &&
                         string.Equals(normalized, full, StringComparison.OrdinalIgnoreCase));
            }
        }
        Save();
    }

    public CustomPlaylist CreatePlaylist(string name)
    {
        var playlist = new CustomPlaylist
        {
            Name = name.Trim()
        };
        lock (_dataMutationLock)
        {
            Data.Playlists.Add(playlist);
        }
        Save();
        return playlist;
    }

    public void DeletePlaylist(CustomPlaylist playlist)
    {
        lock (_dataMutationLock)
        {
            Data.Playlists.RemoveAll(p => p.Id == playlist.Id);
        }
        Save();
    }

    public void AddSongToPlaylist(CustomPlaylist playlist, LibrarySong song)
    {
        string full = song.NormalizedPath;
        if (string.IsNullOrEmpty(full))
            return;

        bool added = false;
        lock (_dataMutationLock)
        {
            if (!playlist.SongPaths.Any(
                p => TryNormalizePath(p, out string normalized) &&
                     string.Equals(normalized, full, StringComparison.OrdinalIgnoreCase)))
            {
                playlist.SongPaths.Add(full);
                added = true;
            }
        }
        if (added)
        {
            Save();
        }
    }

    public void RemoveSongFromPlaylist(CustomPlaylist playlist, LibrarySong song)
    {
        string full = song.NormalizedPath;
        if (string.IsNullOrEmpty(full))
            return;

        lock (_dataMutationLock)
        {
            playlist.SongPaths.RemoveAll(
                p => TryNormalizePath(p, out string normalized) &&
                     string.Equals(normalized, full, StringComparison.OrdinalIgnoreCase));
        }
        Save();
    }

    public sealed class LibraryData
    {
        public List<string> Folders { get; set; } = [];
        public List<LibrarySong> Songs { get; set; } = [];
        public List<CustomPlaylist> Playlists { get; set; } = [];
    }
}
