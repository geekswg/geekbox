using System.Threading;
using System.Threading.Tasks;
using Screenbox.Core.Models;
using Screenbox.Core.ViewModels;
using Windows.Storage;

namespace Screenbox.Core.Services;

/// <summary>
/// Loads and parses synchronized lyrics for the currently playing media.
/// </summary>
public interface ILyricsService
{
    /// <summary>
    /// Loads lyrics for <paramref name="media"/> by priority:
    /// embedded lyrics tag in the audio file, then a sidecar .lrc file next to it.
    /// Returns <see langword="null"/> when no lyrics are found.
    /// </summary>
    Task<LyricsDocument?> LoadForMediaAsync(MediaViewModel media, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and parses lyrics from an explicit .lrc file (e.g. dropped onto the player or picked manually).
    /// </summary>
    Task<LyricsDocument?> LoadFromFileAsync(StorageFile file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Parses LRC text content. When <paramref name="allowPlainText"/> is true, non-timestamped
    /// lyrics are returned as a single static line starting at zero.
    /// </summary>
    LyricsDocument? Parse(string content, string sourceName, bool allowPlainText = false);
}
