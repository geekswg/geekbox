using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Screenbox.Core.Helpers;
using Screenbox.Core.MediaSources;
using Screenbox.Core.Models;
using Screenbox.Core.ViewModels;
using Windows.Security.Cryptography;
using Windows.Storage;

namespace Screenbox.Core.Services;

/// <summary>
/// Discovers and parses lyrics for local audio media.
/// Priority: embedded lyrics tag in the audio file, then a sidecar .lrc file next to it.
/// </summary>
public sealed partial class LyricsService : ILyricsService
{
    private static readonly Regex TimestampRegex = GenerateTimestampRegex();
    private static readonly Regex WordTagRegex = GenerateWordTagRegex();
    private static readonly Regex YrcLineRegex = GenerateYrcLineRegex();
    private static readonly Regex YrcWordRegex = GenerateYrcWordRegex();
    private static readonly Regex MetadataRegex = GenerateMetadataRegex();
    private static readonly Regex AnyTagRegex = GenerateAnyTagRegex();

    private readonly IFilesService _filesService;

    public LyricsService(IFilesService filesService)
    {
        _filesService = filesService;
    }

    public async Task<LyricsDocument?> LoadForMediaAsync(MediaViewModel media, CancellationToken cancellationToken = default)
    {
        if (media.Source is not IFileMediaSource fileSource) return null;

        string path = fileSource.Path;

        // 1. Prefer lyrics embedded in the audio file's tags.
        StorageFile? mediaFile = null;
        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                mediaFile = await _filesService.ResolveFileAsync(fileSource);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                mediaFile = null;
            }

            if (mediaFile is not null)
            {
                LyricsDocument? embedded = await LoadEmbeddedAsync(mediaFile, cancellationToken);
                if (embedded is not null) return embedded;
            }
        }

        if (string.IsNullOrEmpty(path)) return null;

        // 2. Fall back to a sidecar .lrc file next to the audio file.
        string[] candidates =
        [
            Path.ChangeExtension(path, ".lrc"),
            path + ".lrc"
        ];

        foreach (string candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StorageFile? file = await _filesService.TryGetFileFromPathAsync(candidate);
            if (file is null) continue;

            LyricsDocument? document = await LoadFromFileAsync(file, cancellationToken);
            if (document is not null) return document;
        }

        return null;
    }

    public async Task<LyricsDocument?> LoadFromFileAsync(StorageFile file, CancellationToken cancellationToken = default)
    {
        string text = await ReadTextAsync(file, cancellationToken);
        return Parse(text, file.Name, allowPlainText: true);
    }

    private async Task<LyricsDocument?> LoadEmbeddedAsync(StorageFile file, CancellationToken cancellationToken)
    {
        try
        {
            using Stream stream = await file.OpenStreamForReadAsync();
            cancellationToken.ThrowIfCancellationRequested();
            string? content = EmbeddedLyricsReader.TryReadLyrics(stream, cancellationToken);
            if (string.IsNullOrWhiteSpace(content)) return null;

            return Parse(content, file.Name, allowPlainText: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Unreadable or unsupported tag should simply fall through to sidecar lyrics.
            return null;
        }
    }

    private static async Task<string> ReadTextAsync(StorageFile file, CancellationToken cancellationToken)
    {
        Windows.Storage.Streams.IBuffer buffer = await FileIO.ReadBufferAsync(file).AsTask(cancellationToken);
        CryptographicBuffer.CopyToByteArray(buffer, out byte[]? bytes);
        if (bytes is null || bytes.Length == 0) return string.Empty;

        // Honor BOM first, then try strict UTF-8, then GB18030/GBK for Chinese LRC files.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                return Encoding.GetEncoding(936).GetString(bytes);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    public LyricsDocument? Parse(string content, string sourceName, bool allowPlainText = false)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        List<LyricLine> lines = [];
        TimeSpan offset = TimeSpan.Zero;
        string? title = null;
        string? artist = null;
        string? album = null;

        foreach (string rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            // YRC (NetEase Cloud Music word-level format):
            // [lineStartMs,lineDurationMs](wordStartMs,wordDurationMs,flag)word...
            Match yrc = YrcLineRegex.Match(line);
            if (yrc.Success)
            {
                if (TryParseYrcLine(yrc, offset, out LyricLine? yrcLine) && yrcLine is not null)
                {
                    lines.Add(yrcLine);
                }

                continue;
            }

            foreach (Match metadata in MetadataRegex.Matches(line))
            {
                string key = metadata.Groups[1].Value.ToLowerInvariant();
                string value = metadata.Groups[2].Value.Trim();
                switch (key)
                {
                    case "ti" when title is null:
                        title = value;
                        break;
                    case "ar" when artist is null:
                        artist = value;
                        break;
                    case "al" when album is null:
                        album = value;
                        break;
                    case "offset" when int.TryParse(value, out int offsetMs):
                        offset = TimeSpan.FromMilliseconds(offsetMs);
                        break;
                }
            }

            MatchCollection timestamps = TimestampRegex.Matches(line);
            if (timestamps.Count == 0) continue;

            // Enhanced LRC (A2 extension): [mm:ss.xx]<mm:ss.xx>word<mm:ss.xx>word...
            MatchCollection wordTags = WordTagRegex.Matches(line);
            if (wordTags.Count > 0)
            {
                List<LyricWord> words = BuildEnhancedWords(line, wordTags, timestamps[0], offset);
                if (words.Count > 0)
                {
                    string wordedText = string.Concat(words.Select(static w => w.Text)).Trim();
                    TimeSpan baseLineTime = ParseLrcTime(timestamps[0], offset);
                    foreach (Match timestamp in timestamps)
                    {
                        TimeSpan lineTime = ParseLrcTime(timestamp, offset);
                        TimeSpan delta = lineTime - baseLineTime;
                        IReadOnlyList<LyricWord> lineWords;
                        if (delta == TimeSpan.Zero)
                        {
                            lineWords = words;
                        }
                        else
                        {
                            lineWords = words
                                .Select(w => new LyricWord(ShiftNonNegative(w.Start, delta), ShiftNonNegative(w.End, delta), w.Text))
                                .ToArray();
                        }

                        lines.Add(new LyricLine(lineTime, wordedText, lineWords));
                    }

                    continue;
                }
            }

            string text = AnyTagRegex.Replace(line, string.Empty).Trim();
            foreach (Match timestamp in timestamps)
            {
                TimeSpan time = ParseLrcTime(timestamp, offset);
                lines.Add(new LyricLine(time, text));
            }
        }

        if (lines.Count == 0)
        {
            if (!allowPlainText) return null;

            // Unsynchronized embedded lyrics: show the whole text statically from the start.
            string[] plainLines = content
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim('\0', ' ', '\t'))
                .Where(l => l.Length > 0)
                .ToArray();
            if (plainLines.Length == 0) return null;

            lines.Add(new LyricLine(TimeSpan.Zero, string.Join("\n", plainLines)));
            return new LyricsDocument(lines, sourceName);
        }

        lines = lines.OrderBy(static l => l.TimestampMs).ToList();
        lines = MergeTranslations(lines);
        FinalizeTimings(lines);
        return new LyricsDocument(lines, sourceName)
        {
            Title = title,
            Artist = artist,
            Album = album,
            Offset = offset
        };
    }

    private static List<LyricWord> BuildEnhancedWords(string line, MatchCollection wordTags, Match firstLineTimestamp, TimeSpan offset)
    {
        List<LyricWord> words = [];

        // Any text placed before the first word tag belongs to the line start.
        string prefix = AnyTagRegex.Replace(line.Substring(0, wordTags[0].Index), string.Empty).Trim();
        if (prefix.Length > 0)
        {
            TimeSpan lineTime = ParseLrcTime(firstLineTimestamp, offset);
            words.Add(new LyricWord(lineTime, lineTime, prefix));
        }

        for (int i = 0; i < wordTags.Count; i++)
        {
            Match tag = wordTags[i];
            TimeSpan start = ParseLrcTime(tag, offset);
            int textStart = tag.Index + tag.Length;
            int textEnd = i + 1 < wordTags.Count ? wordTags[i + 1].Index : line.Length;
            string wordText = textEnd > textStart ? line.Substring(textStart, textEnd - textStart) : string.Empty;

            if (wordText.Length == 0)
            {
                // A closing tag with no text marks the end of the previous word: <t1>word<t2>
                if (words.Count > 0 && start > words[^1].Start && words[^1].End == words[^1].Start)
                {
                    words[^1] = words[^1] with { End = start };
                }

                continue;
            }

            words.Add(new LyricWord(start, start, wordText));
        }

        return words;
    }

    private static bool TryParseYrcLine(Match yrc, TimeSpan offset, out LyricLine? line)
    {
        line = null;
        if (!int.TryParse(yrc.Groups[1].Value, out int startMs)) return false;
        if (!int.TryParse(yrc.Groups[2].Value, out _)) return false;

        string content = yrc.Groups[3].Value;
        TimeSpan lineTime = ShiftNonNegative(TimeSpan.FromMilliseconds(startMs), offset);

        MatchCollection tokens = YrcWordRegex.Matches(content);
        if (tokens.Count == 0)
        {
            line = new LyricLine(lineTime, content.Trim());
            return true;
        }

        List<LyricWord> words = [];
        for (int i = 0; i < tokens.Count; i++)
        {
            Match token = tokens[i];
            if (!int.TryParse(token.Groups[1].Value, out int wordStartMs)) continue;
            if (!int.TryParse(token.Groups[2].Value, out int wordDurationMs)) wordDurationMs = 0;

            int textStart = token.Index + token.Length;
            int textEnd = i + 1 < tokens.Count ? tokens[i + 1].Index : content.Length;
            if (textEnd <= textStart) continue;

            string wordText = content.Substring(textStart, textEnd - textStart);
            if (wordText.Length == 0) continue;

            TimeSpan start = ShiftNonNegative(TimeSpan.FromMilliseconds(wordStartMs), offset);
            TimeSpan end = ShiftNonNegative(TimeSpan.FromMilliseconds(wordStartMs + Math.Max(wordDurationMs, 0)), offset);
            if (end < start) end = start;
            words.Add(new LyricWord(start, end, wordText));
        }

        if (words.Count == 0)
        {
            line = new LyricLine(lineTime, content.Trim());
            return true;
        }

        string text = string.Concat(words.Select(static w => w.Text)).Trim();
        line = new LyricLine(lineTime, text, words);
        return true;
    }

    /// <summary>
    /// Bilingual lyrics usually list the original line and its translation with the same (or nearly
    /// the same) timestamp. Fold the duplicates into a single line so the translation can be shown
    /// underneath the original instead of as a second lyric line.
    /// </summary>
    private const int TranslationWindowMs = 150;

    private static List<LyricLine> MergeTranslations(List<LyricLine> lines)
    {
        List<LyricLine> result = new(lines.Count);
        int i = 0;
        while (i < lines.Count)
        {
            LyricLine first = lines[i];
            int j = i + 1;
            List<LyricLine>? group = null;
            while (j < lines.Count && lines[j].TimestampMs - first.TimestampMs <= TranslationWindowMs)
            {
                (group ??= []).Add(lines[j]);
                j++;
            }

            if (group is null)
            {
                result.Add(first);
                i = j;
                continue;
            }

            // When one of the lines carries word-level timing, keep it as the main line so the
            // karaoke highlight keeps working and the plain line becomes its translation.
            LyricLine main = first;
            if (!main.HasWordTiming)
            {
                foreach (LyricLine candidate in group)
                {
                    if (candidate.HasWordTiming)
                    {
                        main = candidate;
                        break;
                    }
                }
            }

            List<string> translations = [];
            if (!ReferenceEquals(main, first)) TryAddTranslation(translations, first.Text, main.Text);
            foreach (LyricLine other in group)
            {
                if (ReferenceEquals(other, main)) continue;
                TryAddTranslation(translations, other.Text, main.Text);
            }

            result.Add(translations.Count > 0
                ? main with { Translation = string.Join("\n", translations) }
                : main);
            i = j;
        }

        return result;
    }

    private static void TryAddTranslation(List<string> translations, string? text, string? mainText)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        string candidate = text.Trim();
        string primary = mainText?.Trim() ?? string.Empty;
        if (candidate.Length == 0 || string.Equals(candidate, primary, StringComparison.Ordinal)) return;
        if (translations.Contains(candidate, StringComparer.Ordinal)) return;

        translations.Add(candidate);
    }

    private const int MinWordDurationMs = 140;
    private const int MaxWordDurationMs = 900;
    private const int MinLineDurationMs = 700;
    private const int MaxLineDurationMs = 7000;
    private const int DefaultTailLineMs = 4000;

    /// <summary>
    /// Fills in missing word end times and computes a bounded "singing end" for every line.
    /// Word-level formats either provide durations (YRC) or only start tags (Enhanced LRC).
    /// Naively extending the final word to the next line's timestamp makes the karaoke sweep
    /// crawl through long instrumental breaks, so the last word and plain lines get an
    /// estimated duration capped well before the next line.
    /// </summary>
    private static void FinalizeTimings(List<LyricLine> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            LyricLine line = lines[i];
            TimeSpan nextLineTime = i + 1 < lines.Count ? lines[i + 1].Timestamp : TimeSpan.MaxValue;
            TimeSpan cap = nextLineTime != TimeSpan.MaxValue
                ? nextLineTime
                : line.Timestamp + TimeSpan.FromMilliseconds(DefaultTailLineMs);

            if (line.Words is { Count: > 0 } words)
            {
                LyricWord[] fixedWords = new LyricWord[words.Count];
                for (int w = 0; w < words.Count; w++)
                {
                    LyricWord word = words[w];
                    TimeSpan nextWordStart = w + 1 < words.Count ? words[w + 1].Start : cap;
                    TimeSpan end;
                    if (word.End > word.Start)
                    {
                        end = word.End;
                    }
                    else if (w + 1 < words.Count)
                    {
                        end = nextWordStart;
                    }
                    else
                    {
                        // Last word has no explicit end: estimate from this line's pace instead
                        // of absorbing the whole instrumental gap before the next line.
                        end = word.Start + EstimateLastWordDuration(words);
                    }

                    if (end > nextWordStart) end = nextWordStart;
                    if (end > cap) end = cap;
                    if (end < word.Start) end = word.Start;
                    fixedWords[w] = word with { End = end };
                }

                lines[i] = line with { Words = fixedWords, End = fixedWords[^1].End };
            }
            else
            {
                TimeSpan end = line.Timestamp + EstimateSungDuration(line.Text);
                if (end > cap) end = cap;
                lines[i] = line with { End = end };
            }
        }
    }

    /// <summary>
    /// Estimates how long the last word of a line is sung, using an explicit duration of a
    /// preceding word when available and otherwise the spacing between word starts.
    /// </summary>
    private static TimeSpan EstimateLastWordDuration(IReadOnlyList<LyricWord> words)
    {
        for (int i = words.Count - 2; i >= 0; i--)
        {
            double explicitMs = (words[i].End - words[i].Start).TotalMilliseconds;
            if (explicitMs is > 0 and < 3000)
            {
                return TimeSpan.FromMilliseconds(Math.Clamp(explicitMs, MinWordDurationMs, MaxWordDurationMs));
            }
        }

        double sum = 0;
        int count = 0;
        for (int i = 0; i < words.Count - 1; i++)
        {
            double step = (words[i + 1].Start - words[i].Start).TotalMilliseconds;
            if (step is > 0 and < 3000)
            {
                sum += step;
                count++;
            }
        }

        double avg = count > 0 ? sum / count : 350;
        return TimeSpan.FromMilliseconds(Math.Clamp(avg, MinWordDurationMs, MaxWordDurationMs));
    }

    /// <summary>
    /// Estimates the singing duration of a plain (non word-timed) lyric line from its text,
    /// so a long instrumental break is not filled at a crawling pace.
    /// </summary>
    private static TimeSpan EstimateSungDuration(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return TimeSpan.FromMilliseconds(400);

        double ms = 0;
        bool inLatinWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inLatinWord = false;
                ms += 60;
            }
            else if (c >= 0x2E80 || char.IsSurrogate(c))
            {
                inLatinWord = false;
                ms += 270;
            }
            else if (char.IsPunctuation(c) || char.IsSymbol(c))
            {
                inLatinWord = false;
                ms += 90;
            }
            else if (!inLatinWord)
            {
                inLatinWord = true;
                ms += 210;
            }
            else
            {
                ms += 35;
            }
        }

        return TimeSpan.FromMilliseconds(Math.Clamp(ms, MinLineDurationMs, MaxLineDurationMs));
    }

    private static TimeSpan ParseLrcTime(Match timestamp, TimeSpan offset)
    {
        int minutes = int.Parse(timestamp.Groups[1].Value, CultureInfo.InvariantCulture);
        int seconds = int.Parse(timestamp.Groups[2].Value, CultureInfo.InvariantCulture);
        string fraction = timestamp.Groups[3].Value;
        double millis = 0;
        if (!string.IsNullOrEmpty(fraction))
        {
            string padded = fraction.PadRight(3, '0');
            millis = int.Parse(padded.Substring(0, 3), CultureInfo.InvariantCulture);
        }

        TimeSpan time = TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds) +
                        TimeSpan.FromMilliseconds(millis) + offset;
        return time < TimeSpan.Zero ? TimeSpan.Zero : time;
    }

    private static TimeSpan ShiftNonNegative(TimeSpan time, TimeSpan delta)
    {
        TimeSpan shifted = time + delta;
        return shifted < TimeSpan.Zero ? TimeSpan.Zero : shifted;
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex GenerateTimestampRegex();

    [GeneratedRegex(@"<(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?>")]
    private static partial Regex GenerateWordTagRegex();

    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$")]
    private static partial Regex GenerateYrcLineRegex();

    [GeneratedRegex(@"\((\d+),(\d+)(?:,-?\d+)?\)")]
    private static partial Regex GenerateYrcWordRegex();

    [GeneratedRegex(@"\[(ti|ar|al|offset):([^\]]*)\]", RegexOptions.IgnoreCase)]
    private static partial Regex GenerateMetadataRegex();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex GenerateAnyTagRegex();
}
