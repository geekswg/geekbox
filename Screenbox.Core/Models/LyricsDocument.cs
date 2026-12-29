using System;
using System.Collections.Generic;

namespace Screenbox.Core.Models;

/// <summary>
/// Parsed lyrics for a media item, with optional LRC metadata.
/// </summary>
public sealed class LyricsDocument
{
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
}
