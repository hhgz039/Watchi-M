using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using WatchiM.Models;

namespace WatchiM.Services;

/// <summary>
/// Loads and parses timed .lrc files and embedded lyrics with automatic UTF-8 / GB18030 detection,
/// fuzzy matching, stable chronological ordering, bilingual line merging, and plain-text fallback.
/// </summary>
public sealed partial class LrcParserService
{
    private readonly MetadataService _metadataService;

    [GeneratedRegex(@"\[\s*(\d{1,2})\s*:\s*(\d{2})\s*:\s*(\d{2})(?:\s*[.,]\s*(\d{1,4}))?\s*\]", RegexOptions.Compiled)]
    private static partial Regex HoursTimestampRegex();

    [GeneratedRegex(@"\[\s*(\d{1,3})\s*:\s*(\d{1,2})(?:\s*[.,]\s*(\d{1,4}))?(?:\s*-\s*\d+)?\s*\]", RegexOptions.Compiled)]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"<\s*\d{1,3}\s*:\s*\d{1,2}(?:\s*[.,]\s*(\d{1,4}))?(?:\s*-\s*\d+)?\s*>", RegexOptions.Compiled)]
    private static partial Regex InlineKaraokeTagRegex();

    [GeneratedRegex(@"\[\s*offset\s*:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OffsetTagRegex();

    [GeneratedRegex(@"^\[\s*[a-zA-Z]{1,10}\s*:[^\]]*\]$", RegexOptions.Compiled)]
    private static partial Regex MetadataTagLineRegex();

    [GeneratedRegex(@"^\d{1,3}[\s._-]+", RegexOptions.Compiled)]
    private static partial Regex LeadingTrackNumberRegex();

    public LrcParserService(MetadataService metadataService)
    {
        _metadataService = metadataService;
    }

    public IReadOnlyList<LyricLine> LoadLyricsForTrack(
        string audioFilePath,
        string? title = null,
        string? artist = null,
        TimeSpan? trackDuration = null)
    {
        IReadOnlyList<LyricLine>? plainFallback = null;

        // 1. Exact matching external .lrc file first.
        string? exactLrcPath = FindExactMatchingLrcFile(audioFilePath, title, artist);
        if (exactLrcPath != null)
        {
            string lrcText = ReadTextAutoEncoding(exactLrcPath);
            if (!string.IsNullOrWhiteSpace(lrcText))
            {
                if (HasTimestampedLines(lrcText))
                    return Parse(lrcText, trackDuration);

                plainFallback = Parse(lrcText, trackDuration);
            }
        }

        // 2. Synchronized / timed embedded lyrics (SYLT, SYNCEDLYRICS, timed USLT) beat fuzzy filename guesses.
        IReadOnlyList<string> embeddedCandidates = _metadataService.ReadEmbeddedLyricCandidates(audioFilePath);
        foreach (string candidate in embeddedCandidates)
        {
            if (HasTimestampedLines(candidate))
                return Parse(candidate, trackDuration);
        }

        // 3. Safe unambiguous fuzzy external .lrc fallback when neither exact .lrc nor timed embedded lyrics exist.
        string? fuzzyLrcPath = FindFuzzyMatchingLrcFile(audioFilePath, title);
        if (fuzzyLrcPath != null)
        {
            string fuzzyText = ReadTextAutoEncoding(fuzzyLrcPath);
            if (!string.IsNullOrWhiteSpace(fuzzyText) && HasTimestampedLines(fuzzyText))
                return Parse(fuzzyText, trackDuration);
        }

        // 4. Plain untimed lyrics fallback.
        if (plainFallback is { Count: > 0 })
            return plainFallback;

        foreach (string candidate in embeddedCandidates)
        {
            IReadOnlyList<LyricLine> parsed = Parse(candidate, trackDuration);
            if (parsed.Count > 0)
                return parsed;
        }

        return Array.Empty<LyricLine>();
    }

    public static bool HasTimestampedLines(string rawContent)
        => !string.IsNullOrWhiteSpace(rawContent) &&
           (HoursTimestampRegex().IsMatch(rawContent) || TimestampRegex().IsMatch(rawContent));

    public static IReadOnlyList<LyricLine> LoadFromLrcFile(string lrcPath, TimeSpan? trackDuration = null)
    {
        if (!File.Exists(lrcPath))
            return Array.Empty<LyricLine>();

        string content = ReadTextAutoEncoding(lrcPath);
        return string.IsNullOrWhiteSpace(content)
            ? Array.Empty<LyricLine>()
            : Parse(content, trackDuration);
    }

    public static IReadOnlyList<LyricLine> Parse(string rawContent, TimeSpan? trackDuration = null)
    {
        var results = new List<LyricLine>();
        int globalOffsetMs = 0;

        string[] lines = rawContent.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        // LRC spec: positive [offset:+ms] makes lyrics appear earlier (subtract from timestamp).
        // Honor only the first [offset] tag in the file header before the first timed lyric line.
        bool foundOffset = false;
        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            if (HoursTimestampRegex().IsMatch(trimmed) || TimestampRegex().IsMatch(trimmed))
                break;

            if (!foundOffset)
            {
                var offsetMatch = OffsetTagRegex().Match(trimmed);
                if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, out int parsedOffset))
                {
                    globalOffsetMs = parsedOffset;
                    foundOffset = true;
                }
            }
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            string withoutOffset = OffsetTagRegex().Replace(line, string.Empty).Trim();
            if (string.IsNullOrEmpty(withoutOffset))
                continue;

            MatchCollection hourMatches = HoursTimestampRegex().Matches(withoutOffset);
            string afterHours = hourMatches.Count > 0
                ? HoursTimestampRegex().Replace(withoutOffset, string.Empty)
                : withoutOffset;
            MatchCollection minuteMatches = TimestampRegex().Matches(afterHours);

            if (hourMatches.Count == 0 && minuteMatches.Count == 0)
                continue;

            // Remove line timestamps and enhanced-LRC inline word timestamps <mm:ss.xx>.
            string text = TimestampRegex().Replace(afterHours, string.Empty);
            text = InlineKaraokeTagRegex().Replace(text, string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            foreach (Match m in hourMatches)
            {
                if (!int.TryParse(m.Groups[1].Value, out int hours) ||
                    !int.TryParse(m.Groups[2].Value, out int minutes) ||
                    !int.TryParse(m.Groups[3].Value, out int seconds))
                {
                    continue;
                }

                int milliseconds = ParseFractionMilliseconds(m.Groups[4]);
                long totalMs = ((hours * 3600L) + (minutes * 60L) + seconds) * 1000L + milliseconds - globalOffsetMs;
                results.Add(new LyricLine
                {
                    Time = TimeSpan.FromMilliseconds(Math.Max(0, totalMs)),
                    Text = text
                });
            }

            foreach (Match m in minuteMatches)
            {
                if (!int.TryParse(m.Groups[1].Value, out int minutes) ||
                    !int.TryParse(m.Groups[2].Value, out int seconds))
                {
                    continue;
                }

                int milliseconds = ParseFractionMilliseconds(m.Groups[3]);
                long totalMs = (minutes * 60L + seconds) * 1000L + milliseconds - globalOffsetMs;
                results.Add(new LyricLine
                {
                    Time = TimeSpan.FromMilliseconds(Math.Max(0, totalMs)),
                    Text = text
                });
            }
        }

        if (results.Count > 0)
        {
            // LINQ OrderBy is guaranteed stable so bilingual lines with identical timestamps stay in order.
            var ordered = results.OrderBy(l => l.Time).ToList();
            return MergeSameTimestampLines(ordered);
        }

        // Plain unsynced lyrics fallback: distribute non-empty lines sequentially across track duration.
        return ParseUnsyncedFallback(lines, trackDuration);
    }

    private static IReadOnlyList<LyricLine> MergeSameTimestampLines(List<LyricLine> ordered)
    {
        var merged = new List<LyricLine>(ordered.Count);
        TimeSpan currentGroupAnchor = TimeSpan.Zero;
        foreach (LyricLine item in ordered)
        {
            if (merged.Count > 0 && Math.Abs((item.Time - currentGroupAnchor).TotalMilliseconds) <= 2)
            {
                string combined = string.Equals(merged[^1].Text, item.Text, StringComparison.Ordinal)
                    ? merged[^1].Text
                    : $"{merged[^1].Text}\n{item.Text}";
                merged[^1] = new LyricLine { Time = merged[^1].Time, Text = combined };
            }
            else
            {
                merged.Add(item);
                currentGroupAnchor = item.Time;
            }
        }

        return merged;
    }

    private static IReadOnlyList<LyricLine> ParseUnsyncedFallback(string[] lines, TimeSpan? trackDuration)
    {
        var plainLines = new List<string>();
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || MetadataTagLineRegex().IsMatch(trimmed))
                continue;
            plainLines.Add(trimmed);
        }

        if (plainLines.Count == 0)
            return Array.Empty<LyricLine>();

        double totalSec = trackDuration.HasValue && trackDuration.Value.TotalSeconds > 10
            ? trackDuration.Value.TotalSeconds
            : plainLines.Count * 4.0;

        double startSec = Math.Min(2.0, totalSec * 0.05);
        double usableSec = Math.Max(plainLines.Count * 1.5, totalSec * 0.88 - startSec);
        double step = plainLines.Count > 1 ? usableSec / plainLines.Count : 0;

        var timed = new List<LyricLine>(plainLines.Count);
        for (int i = 0; i < plainLines.Count; i++)
        {
            timed.Add(new LyricLine
            {
                Time = TimeSpan.FromSeconds(startSec + i * step),
                Text = plainLines[i]
            });
        }

        return timed;
    }

    public static int FindActiveLineIndex(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        if (lines.Count == 0)
            return -1;

        int low = 0;
        int high = lines.Count - 1;
        int match = -1;

        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (lines[mid].Time <= position)
            {
                match = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return match;
    }

    private static int ParseFractionMilliseconds(Group fractionGroup)
    {
        if (!fractionGroup.Success)
            return 0;

        string frac = fractionGroup.Value;
        return frac.Length switch
        {
            1 => int.Parse(frac) * 100,
            2 => int.Parse(frac) * 10,
            3 => int.Parse(frac),
            _ => int.Parse(frac[..3])
        };
    }

    private static List<string> CollectLrcSearchDirectories(string audioFilePath)
    {
        string? dir = Path.GetDirectoryName(audioFilePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return [];

        var candidateDirs = new List<string> { dir };
        foreach (string sub in new[] { "Lyrics", "lyrics", "LRC", "lrc", "歌词" })
        {
            string subPath = Path.Combine(dir, sub);
            if (Directory.Exists(subPath))
                candidateDirs.Add(subPath);
        }

        string? parentDir = Directory.GetParent(dir)?.FullName;
        if (!string.IsNullOrEmpty(parentDir))
        {
            foreach (string sub in new[] { "Lyrics", "LRC", "歌词" })
            {
                string pSub = Path.Combine(parentDir, sub);
                if (Directory.Exists(pSub))
                    candidateDirs.Add(pSub);
            }
        }

        return candidateDirs;
    }

    private static string? FindExactMatchingLrcFile(string audioFilePath, string? title, string? artist)
    {
        string exactSameDir = Path.ChangeExtension(audioFilePath, ".lrc");
        if (File.Exists(exactSameDir))
            return exactSameDir;

        List<string> candidateDirs = CollectLrcSearchDirectories(audioFilePath);
        if (candidateDirs.Count == 0)
            return null;

        string stem = Path.GetFileNameWithoutExtension(audioFilePath);
        string cleanStem = LeadingTrackNumberRegex().Replace(stem, string.Empty).Trim();

        var preferredNames = new List<string> { stem, cleanStem };
        if (!string.IsNullOrWhiteSpace(title))
        {
            string trimmedTitle = title.Trim();
            preferredNames.Add(trimmedTitle);
            if (!string.IsNullOrWhiteSpace(artist))
            {
                string trimmedArtist = artist.Trim();
                preferredNames.Add($"{trimmedArtist} - {trimmedTitle}");
                preferredNames.Add($"{trimmedTitle} - {trimmedArtist}");
            }
        }

        foreach (string searchDir in candidateDirs)
        {
            foreach (string name in preferredNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(searchDir, name + ".lrc");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? FindFuzzyMatchingLrcFile(string audioFilePath, string? title)
    {
        List<string> candidateDirs = CollectLrcSearchDirectories(audioFilePath);
        if (candidateDirs.Count == 0)
            return null;

        string stem = Path.GetFileNameWithoutExtension(audioFilePath);
        string cleanStem = LeadingTrackNumberRegex().Replace(stem, string.Empty).Trim();
        string? trimmedTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();

        bool allowLive = stem.Contains("live", StringComparison.OrdinalIgnoreCase) ||
                         (trimmedTitle?.Contains("live", StringComparison.OrdinalIgnoreCase) ?? false);
        bool allowInst = stem.Contains("伴奏", StringComparison.OrdinalIgnoreCase) ||
                         stem.Contains("instrumental", StringComparison.OrdinalIgnoreCase) ||
                         (trimmedTitle?.Contains("伴奏", StringComparison.OrdinalIgnoreCase) ?? false);

        try
        {
            foreach (string searchDir in candidateDirs)
            {
                var matches = new List<string>();
                foreach (string f in Directory.EnumerateFiles(searchDir, "*.lrc", SearchOption.TopDirectoryOnly))
                {
                    string fStem = Path.GetFileNameWithoutExtension(f);
                    if (!allowLive && fStem.Contains("live", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!allowInst && (fStem.Contains("伴奏", StringComparison.OrdinalIgnoreCase) ||
                                       fStem.Contains("instrumental", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    bool stemMatches = cleanStem.Length >= 2 && fStem.Contains(cleanStem, StringComparison.OrdinalIgnoreCase);
                    bool titleMatches = trimmedTitle is { Length: >= 2 } && fStem.Contains(trimmedTitle, StringComparison.OrdinalIgnoreCase);
                    if (stemMatches || titleMatches)
                    {
                        matches.Add(f);
                    }
                }

                // Require an exact stem/title winner if multiple candidates match, or a single unambiguous match.
                if (matches.Count == 1)
                    return matches[0];

                if (matches.Count > 1)
                {
                    var exactWinners = matches.Where(f =>
                    {
                        string candidateStem = Path.GetFileNameWithoutExtension(f);
                        return (!string.IsNullOrWhiteSpace(cleanStem) &&
                                string.Equals(candidateStem, cleanStem, StringComparison.OrdinalIgnoreCase)) ||
                               (trimmedTitle != null &&
                                string.Equals(candidateStem, trimmedTitle, StringComparison.OrdinalIgnoreCase));
                    }).ToList();

                    if (exactWinners.Count == 1)
                        return exactWinners[0];
                }
            }
        }
        catch
        {
            // Ignore directory enumeration permission errors.
        }

        return null;
    }

    private static string ReadTextAutoEncoding(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return string.Empty;

            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
                return string.Empty;

            // Check 4-byte UTF-32 BOMs BEFORE 2-byte UTF-16 BOMs (FF FE is a prefix of FF FE 00 00).
            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
                return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, bytes.Length - 4);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                return strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                try
                {
                    return Encoding.GetEncoding("GB18030").GetString(bytes);
                }
                catch
                {
                    try
                    {
                        return Encoding.GetEncoding(936).GetString(bytes);
                    }
                    catch
                    {
                        return Encoding.UTF8.GetString(bytes);
                    }
                }
            }
        }
        catch
        {
            return string.Empty;
        }
    }
}
