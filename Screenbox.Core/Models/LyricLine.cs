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
}
