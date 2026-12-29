using System;

namespace Screenbox.Core.Models;

/// <summary>
/// A single word (or token) inside a lyric line with its own timing.
/// Produced by word-level lyric formats such as Enhanced LRC (A2) and YRC.
/// </summary>
public readonly record struct LyricWord(TimeSpan Start, TimeSpan End, string Text)
{
    /// <summary>
    /// Gets the start timestamp in whole milliseconds.
    /// </summary>
    public long StartMs => (long)Start.TotalMilliseconds;

    /// <summary>
    /// Gets the end timestamp in whole milliseconds.
    /// </summary>
    public long EndMs => (long)End.TotalMilliseconds;
}
