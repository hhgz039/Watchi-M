using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TagLib.Id3v2;
using WatchiM.Models;
using Application = System.Windows.Application;

namespace WatchiM.Services;

/// <summary>
/// Reads audio metadata, album artwork thumbnails, and embedded lyrics (USLT, SYLT, Xiph, Apple tags).
/// Single-pass TagLib reading + ArrayPool pixel buffers + frozen Bitmaps for zero-GC cross-thread safety.
/// </summary>
public sealed class MetadataService
{
    public const int LibraryCoverPixelWidth = 320;
    private static readonly Lazy<ImageSource?> AppIconCoverLazy = new(LoadAppIconCover);
    private static readonly object CacheWriteGate = new();
    private static readonly ConcurrentDictionary<string, WeakReference<ImageSource>> ThumbnailCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim ThumbnailDecodeGate = new(4, 4);
    private static int _thumbnailCacheOps;

    /// <summary>
    /// Shared frozen high-resolution application icon used as fallback cover art when a song has no embedded cover.
    /// </summary>
    public static ImageSource? AppIconCover => AppIconCoverLazy.Value;

    private static ImageSource? LoadAppIconCover()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "watchi_m.ico");
            if (File.Exists(iconPath))
            {
                using var fs = new FileStream(iconPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                BitmapSource? frame = DecodeBestIconFrame(fs);
                if (frame != null)
                    return frame;
            }

            var uri = new Uri("pack://application:,,,/Assets/watchi_m.ico", UriKind.Absolute);
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo != null)
            {
                using Stream stream = streamInfo.Stream;
                return DecodeBestIconFrame(stream);
            }
        }
        catch
        {
            // Keep null fallback if the application icon cannot be decoded.
        }

        return null;
    }

    private static BitmapSource? DecodeBestIconFrame(Stream stream)
    {
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        BitmapFrame? best = decoder.Frames
            .OrderByDescending(f => f.PixelWidth * f.PixelHeight)
            .FirstOrDefault();
        if (best == null)
            return null;

        // Materialize into a standalone Bgra32 WriteableBitmap/BitmapSource so the frame is fully independent of the stream.
        var converted = best.Format == PixelFormats.Bgra32
            ? (BitmapSource)best
            : new FormatConvertedBitmap(best, PixelFormats.Bgra32, null, 0);
        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        converted.CopyPixels(pixels, stride, 0);

        BitmapSource standalone = BitmapSource.Create(
            w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        standalone.Freeze();
        return standalone;
    }

    public TrackItem ReadTrackMetadata(string filePath)
    {
        var item = new TrackItem
        {
            FilePath = filePath,
            FormatTag = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant()
        };

        try
        {
            using var file = TagLib.File.Create(filePath);
            ExtractMetadata(file, item);
        }
        catch
        {
            // Keep filename-based fallback metadata if tags are missing or malformed.
        }

        return item;
    }

    public LibrarySong ReadLibrarySong(string filePath, string coverCacheDir)
    {
        var meta = new TrackItem
        {
            FilePath = filePath,
            FormatTag = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant()
        };
        string? cachePath = null;

        // Single-pass TagLib open: read both tags and album cover thumbnail without opening file twice.
        try
        {
            using var file = TagLib.File.Create(filePath);
            ExtractMetadata(file, meta);

            var pic = file.Tag.Pictures.FirstOrDefault();
            if (pic?.Data?.Data is { Length: > 0 } picBytes)
            {
                cachePath = SaveThumbnailBytesToCache(picBytes, coverCacheDir);
            }
        }
        catch
        {
            // Keep filename fallback if tags fail.
        }

        long sizeBytes = 0;
        try
        {
            sizeBytes = new FileInfo(filePath).Length;
        }
        catch
        {
            // Ignore transient file stat error.
        }

        return new LibrarySong
        {
            FilePath = filePath,
            Title = meta.Title,
            Artist = meta.Artist,
            Album = meta.Album,
            DurationSeconds = meta.Duration.TotalSeconds,
            FileSizeBytes = sizeBytes,
            AddedAtUtc = DateTime.UtcNow,
            FormatTag = meta.FormatTag,
            CoverCachePath = cachePath
        };
    }

    private static void ExtractMetadata(TagLib.File file, TrackItem item)
    {
        item.Title = file.Tag.Title?.Trim() ?? string.Empty;
        string? firstPerformer = file.Tag.FirstPerformer?.Trim();
        item.Artist = !string.IsNullOrWhiteSpace(firstPerformer)
            ? firstPerformer
            : string.Join(" / ", (file.Tag.Performers ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim()));
        item.Album = file.Tag.Album?.Trim() ?? string.Empty;
        item.Duration = file.Properties.Duration;
        item.SampleRate = file.Properties.AudioSampleRate;
        item.BitsPerSample = file.Properties.BitsPerSample;
    }

    private static string? SaveThumbnailBytesToCache(byte[] picBytes, string coverCacheDir)
    {
        try
        {
            byte[] hash = SHA256.HashData(picBytes);
            string hashName = Convert.ToHexString(hash)[..16].ToLowerInvariant();
            string cachePath = Path.Combine(coverCacheDir, $"{hashName}_hd.png");

            if (File.Exists(cachePath))
                return cachePath;

            BitmapSource? thumb = DecodeImageBytes(picBytes, LibraryCoverPixelWidth);
            if (thumb == null)
                return null;

            // Encode PNG off-lock so parallel metadata reads do not stall each other behind CacheWriteGate.
            using var pngStream = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(thumb));
            encoder.Save(pngStream);
            byte[] pngBytes = pngStream.ToArray();

            lock (CacheWriteGate)
            {
                if (!File.Exists(cachePath))
                {
                    Directory.CreateDirectory(coverCacheDir);
                    string tmpPath = cachePath + ".tmp";
                    File.WriteAllBytes(tmpPath, pngBytes);
                    File.Move(tmpPath, cachePath, overwrite: true);
                }
            }

            StoreThumbnailInMemoryCache(cachePath, thumb);
            return cachePath;
        }
        catch
        {
            return null;
        }
    }

    public ImageSource? ReadAlbumCover(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var pic = file.Tag.Pictures.FirstOrDefault();
            if (pic?.Data?.Data == null || pic.Data.Data.Length == 0)
                return AppIconCover;

            return DecodeImageBytes(pic.Data.Data, 360) ?? AppIconCover;
        }
        catch
        {
            return AppIconCover;
        }
    }

    public string? SaveThumbnailToCache(string filePath, string coverCacheDir)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var pic = file.Tag.Pictures.FirstOrDefault();
            if (pic?.Data?.Data == null || pic.Data.Data.Length == 0)
                return null;

            return SaveThumbnailBytesToCache(pic.Data.Data, coverCacheDir);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryGetCachedThumbnail(string? cachePath, out ImageSource? thumbnail)
    {
        thumbnail = null;
        if (string.IsNullOrWhiteSpace(cachePath))
            return false;

        if (ThumbnailCache.TryGetValue(cachePath, out WeakReference<ImageSource>? weakRef))
        {
            if (weakRef.TryGetTarget(out ImageSource? target))
            {
                thumbnail = target;
                return true;
            }

            ThumbnailCache.TryRemove(new KeyValuePair<string, WeakReference<ImageSource>>(cachePath, weakRef));
        }

        return false;
    }

    public static void RequestThumbnailAsync(string? cachePath, Action<ImageSource?> onLoaded)
    {
        if (string.IsNullOrWhiteSpace(cachePath))
        {
            onLoaded(null);
            return;
        }

        if (TryGetCachedThumbnail(cachePath, out ImageSource? cached))
        {
            onLoaded(cached);
            return;
        }

        _ = Task.Run(async () =>
        {
            if (TryGetCachedThumbnail(cachePath, out ImageSource? memHit))
            {
                onLoaded(memHit);
                return;
            }

            await ThumbnailDecodeGate.WaitAsync().ConfigureAwait(false);
            ImageSource? loaded = null;
            try
            {
                loaded = LoadThumbnail(cachePath);
            }
            finally
            {
                ThumbnailDecodeGate.Release();
            }

            onLoaded(loaded);
        });
    }

    public static ImageSource? GetOrRequestLazyThumbnail(
        string? cachePath,
        ref ImageSource? backingField,
        ref int loadState,
        Action<ImageSource?> completeLoad)
    {
        ImageSource? existing = Volatile.Read(ref backingField);
        if (existing != null)
            return existing;

        if (string.IsNullOrWhiteSpace(cachePath))
            return AppIconCover;

        if (TryGetCachedThumbnail(cachePath, out ImageSource? memCached) && memCached != null)
        {
            Volatile.Write(ref backingField, memCached);
            Volatile.Write(ref loadState, 2);
            return memCached;
        }

        if (Interlocked.CompareExchange(ref loadState, 1, 0) == 0)
        {
            string pathSnapshot = cachePath;
            RequestThumbnailAsync(pathSnapshot, loaded =>
            {
                ImageSource? resolved = loaded ?? AppIconCover;
                if (resolved == null)
                {
                    completeLoad(null);
                    return;
                }

                Dispatcher? dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(
                        DispatcherPriority.Background,
                        new Action(() => completeLoad(resolved)));
                }
                else
                {
                    completeLoad(resolved);
                }
            });
        }

        return null;
    }

    public static ImageSource? LoadThumbnail(string? cachePath)
    {
        if (string.IsNullOrWhiteSpace(cachePath))
            return null;

        if (TryGetCachedThumbnail(cachePath, out ImageSource? cached))
            return cached;

        if (!File.Exists(cachePath))
            return null;

        try
        {
            // Load via stream instead of Uri(string) so file paths containing '#' or '%' never fail URI parsing.
            using var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = LibraryCoverPixelWidth;
            bitmap.StreamSource = fs;
            bitmap.EndInit();
            bitmap.Freeze();
            StoreThumbnailInMemoryCache(cachePath, bitmap);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static void StoreThumbnailInMemoryCache(string cachePath, ImageSource bitmap)
    {
        ThumbnailCache[cachePath] = new WeakReference<ImageSource>(bitmap);
        if (Interlocked.Increment(ref _thumbnailCacheOps) % 128 == 0)
        {
            foreach (var kv in ThumbnailCache)
            {
                if (!kv.Value.TryGetTarget(out _))
                {
                    ThumbnailCache.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    public string? ReadEmbeddedLyrics(string filePath)
    {
        IReadOnlyList<string> candidates = ReadEmbeddedLyricCandidates(filePath);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    public IReadOnlyList<string> ReadEmbeddedLyricCandidates(string filePath)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddCandidate(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            string trimmed = text.Trim();
            if (seen.Add(trimmed))
            {
                results.Add(trimmed);
            }
        }

        try
        {
            using var file = TagLib.File.Create(filePath);

            // 1. Synchronized embedded lyrics first (ID3v2 SYLT, Xiph SYNCEDLYRICS) so untimed USLT never shadows timed lyrics.
            if (file.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3v2)
            {
                foreach (SynchronisedLyricsFrame sylt in id3v2.GetFrames<SynchronisedLyricsFrame>())
                {
                    if (sylt.Format != TimestampFormat.AbsoluteMilliseconds && sylt.Format != TimestampFormat.Unknown)
                        continue;

                    if (sylt.Text == null || sylt.Text.Length == 0)
                        continue;

                    var sb = new StringBuilder();
                    foreach (SynchedText line in sylt.Text.OrderBy(t => t.Time))
                    {
                        if (string.IsNullOrWhiteSpace(line.Text))
                            continue;
                        var ts = TimeSpan.FromMilliseconds(Math.Max(0, line.Time));
                        sb.Append('[');
                        sb.Append(((int)ts.TotalMinutes).ToString("00"));
                        sb.Append(':');
                        sb.Append(ts.Seconds.ToString("00"));
                        sb.Append('.');
                        sb.Append(ts.Milliseconds.ToString("000"));
                        sb.Append(']');
                        sb.AppendLine(line.Text.Trim());
                    }

                    if (sb.Length > 0)
                    {
                        AddCandidate(sb.ToString());
                    }
                }
            }

            if (file.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
            {
                foreach (string key in new[] { "SYNCEDLYRICS", "LYRICS", "UNSYNCEDLYRICS", "UNSYNCED LYRICS" })
                {
                    string[] vals = xiph.GetField(key);
                    string joined = string.Join("\n", vals.Where(v => !string.IsNullOrWhiteSpace(v)));
                    AddCandidate(joined);
                }
            }

            // 2. Multiple ID3v2 USLT frames (often one plain text and one LRC-timed frame).
            if (file.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3Tag)
            {
                foreach (UnsynchronisedLyricsFrame uslt in id3Tag.GetFrames<UnsynchronisedLyricsFrame>())
                {
                    AddCandidate(uslt.Text);
                }
            }

            // 3. Generic TagLib Lyrics (covers Apple/MP4 tags and single-tag containers).
            AddCandidate(file.Tag.Lyrics);
        }
        catch
        {
            // Ignore malformed tags gracefully.
        }

        return results;
    }

    private static BitmapSource? DecodeImageBytes(byte[] bytes, int decodeWidth)
    {
        using var ms = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.StreamSource = ms;
        bitmap.EndInit();

        BitmapSource result = TrimDarkBorders(bitmap);
        result.Freeze();
        return result;
    }

    private static BitmapSource TrimDarkBorders(BitmapSource source)
    {
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        if (w < 32 || h < 32)
            return source;

        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        long strideLong = (long)w * 4L;
        long neededBytesLong = strideLong * h;
        const long maxTrimBufferBytes = 64L * 1024L * 1024L;
        if (strideLong <= 0 || neededBytesLong <= 0 || neededBytesLong > maxTrimBufferBytes)
            return source;

        int stride = (int)strideLong;
        int neededBytes = (int)neededBytesLong;
        byte[] pixels = ArrayPool<byte>.Shared.Rent(neededBytes);
        try
        {
            bgra.CopyPixels(pixels, stride, 0);

            bool IsDarkRow(int y)
            {
                int rowOffset = y * stride;
                int step = Math.Max(1, w / 32);
                int samples = 0;
                int darkSamples = 0;
                for (int x = 0; x < w; x += step)
                {
                    int idx = rowOffset + x * 4;
                    byte b = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte r = pixels[idx + 2];
                    samples++;
                    if (r < 26 && g < 26 && b < 26)
                        darkSamples++;
                }
                return samples > 0 && darkSamples >= samples * 0.92;
            }

            bool IsDarkCol(int x, int topBound, int bottomBound)
            {
                int step = Math.Max(1, (bottomBound - topBound) / 32);
                int samples = 0;
                int darkSamples = 0;
                for (int y = topBound; y <= bottomBound; y += step)
                {
                    int idx = y * stride + x * 4;
                    byte b = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte r = pixels[idx + 2];
                    samples++;
                    if (r < 26 && g < 26 && b < 26)
                        darkSamples++;
                }
                return samples > 0 && darkSamples >= samples * 0.92;
            }

            int maxTrimY = (int)(h * 0.22);
            int maxTrimX = (int)(w * 0.22);

            int top = 0;
            while (top < maxTrimY && IsDarkRow(top)) top++;

            int bottom = h - 1;
            while (bottom > h - 1 - maxTrimY && bottom > top + 16 && IsDarkRow(bottom)) bottom--;

            int left = 0;
            while (left < maxTrimX && IsDarkCol(left, top, bottom)) left++;

            int right = w - 1;
            while (right > w - 1 - maxTrimX && right > left + 16 && IsDarkCol(right, top, bottom)) right--;

            int cropW = right - left + 1;
            int cropH = bottom - top + 1;

            if (cropW < w || cropH < h)
            {
                return new CroppedBitmap(bgra, new System.Windows.Int32Rect(left, top, cropW, cropH));
            }

            return source;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }
}
