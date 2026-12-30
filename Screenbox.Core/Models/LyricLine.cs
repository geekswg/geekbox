using System;
using System.Collections.Generic;

namespace Screenbox.Core.Models;

/// <summary>
/// A single timed lyric line parsed from an LRC document.
/// </summary>
public sealed record LyricLine(TimeSpan Timestamp, string Text, IReadOnlyList<LyricWord>? Words = null, string? Translation = null)
{
    /// <summary>
    /// Gets the timestamp in whole milliseconds, used for fast binary search during playback.
    /// </summary>
    public long TimestampMs => (long)Timestamp.TotalMilliseconds;

    /// <summary>
    /// True when this line carries per-word timing information (karaoke / word-by-word mode).
    /// </summary>
    public bool HasWordTiming => Words is { Count: > 0 };

    /// <summary>
    /// True when a translation (bilingual lyrics) is attached to this line.
    /// </summary>
    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

    /// <summary>
    /// Estimated end of the actual singing for this line. Word-level or plain lines may be
    /// followed by a long instrumental pause; that gap must not be stretched into the last
    /// word or the line's color-sweep animation. When absent, consumers fall back to
    /// <see cref="Timestamp"/> or the next line's start.
    /// </summary>
    public TimeSpan? End { get; init; }

    /// <summary>
    /// Gets the singing end in whole milliseconds, or <see cref="TimestampMs"/> when unknown.
    /// </summary>
    public long EndMs => End is { } end ? (long)end.TotalMilliseconds : TimestampMs;
}
