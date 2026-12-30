using System;
using System.Collections.Generic;

namespace Screenbox.Core.Models;

/// <summary>
/// Parsed lyrics for a media item, with optional LRC metadata.
/// </summary>
public sealed class LyricsDocument
{
    /// <summary>
    /// Minimum gap (in ms) between the end of a line's singing and the next line's start
    /// that is treated as an instrumental pause / interlude rather than a normal breath.
    /// </summary>
    public const long InstrumentalGapThresholdMs = 800;

    public IReadOnlyList<LyricLine> Lines { get; }

    public string SourceName { get; }

    public string? Title { get; init; }

    public string? Artist { get; init; }

    public string? Album { get; init; }

    public TimeSpan Offset { get; init; }

    public bool HasTimestamps => Lines.Count > 0;

    /// <summary>
    /// True when at least one line contains per-word timing (Enhanced LRC or YRC).
    /// Views can use this to switch between word-by-word and line-by-line highlighting.
    /// </summary>
    public bool HasWordTiming { get; }

    public LyricsDocument(IReadOnlyList<LyricLine> lines, string sourceName)
    {
        Lines = lines;
        SourceName = sourceName;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].HasWordTiming)
            {
                HasWordTiming = true;
                break;
            }
        }
    }

    /// <summary>
    /// Finds the index of the line that should be active at <paramref name="position"/>.
    /// Returns -1 when playback is before the first timestamp.
    /// </summary>
    public int FindLineIndex(TimeSpan position)
    {
        long ms = (long)position.TotalMilliseconds;
        int low = 0;
        int high = Lines.Count - 1;
        int result = -1;

        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            if (Lines[mid].TimestampMs <= ms)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the timestamp at which this line has finished singing, excluding any following
    /// instrumental pause. Always clamped to the next line's timestamp so lines never overlap.
    /// </summary>
    public long GetSungEndMs(int index)
    {
        if (index < 0 || index >= Lines.Count) return 0;

        LyricLine line = Lines[index];
        long nextLineStart = index + 1 < Lines.Count ? Lines[index + 1].TimestampMs : long.MaxValue;
        long end = line.End is { } explicitEnd
            ? (long)explicitEnd.TotalMilliseconds
            : line.Words is { Count: > 0 } words
                ? words[^1].EndMs
                : line.TimestampMs + 1000;

        if (end < line.TimestampMs) end = line.TimestampMs;
        if (end > nextLineStart) end = nextLineStart;
        return end;
    }

    /// <summary>
    /// Returns true when the given position falls inside an instrumental pause after a line
    /// has been completely sung. Views should freeze the highlight instead of animating it
    /// across the pause.
    /// </summary>
    public bool IsInstrumentalGap(TimeSpan position, out int completedIndex)
    {
        int index = FindLineIndex(position);
        completedIndex = index;
        if (index < 0 || index + 1 >= Lines.Count) return false;

        long sungEnd = GetSungEndMs(index);
        long positionMs = (long)position.TotalMilliseconds;
        return Lines[index + 1].TimestampMs - sungEnd >= InstrumentalGapThresholdMs
               && positionMs >= sungEnd;
    }
}
