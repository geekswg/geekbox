using System.Collections.Generic;
using System.Linq;
using Screenbox.Core.Enums;
using Windows.Storage;

namespace Screenbox.Core.Helpers;

public static class FilesHelpers
{
    // Backed by raw string[] (not ImmutableArray<string>) so these collections can cross the
    // WinRT ABI boundary (e.g. QueryOptions) directly without CsWinRT marshaling failures.
    public static IReadOnlyList<string> SupportedAudioFormats { get; } =
        new[] { ".mp3", ".wav", ".wma", ".aac", ".mid", ".midi", ".mpa", ".ogg", ".oga", ".opus", ".weba", ".flac", ".m4a", ".m4b", ".wv", ".wvc", ".aiff", ".aif", ".aifc", ".ac3", ".ape", ".dts", ".nist", ".ra", ".spx" };

    public static IReadOnlyList<string> SupportedVideoFormats { get; } =
        new[] { ".avi", ".mp4", ".wmv", ".mov", ".mkv", ".flv", ".3gp", ".3g2", ".m4v", ".mpg", ".mpeg", ".webm", ".rm", ".rmvb", ".asf", ".wm", ".wtv", ".f4v", ".swf", ".vob", ".mxf", ".ogv", ".ogm", ".ts", ".mts", ".m2ts", ".m2t" };

    public static IReadOnlyList<string> SupportedPlaylistFormats { get; } =
        new[] { ".m3u8", ".m3u" };

    public static IReadOnlyList<string> SupportedFormats { get; } =
        SupportedVideoFormats.Concat(SupportedAudioFormats).Concat(SupportedPlaylistFormats).ToArray();

    public static IReadOnlyList<string> SupportedSubtitleFormats { get; } =
        new[] { ".srt", ".vtt", ".ass", ".idx", ".sub" };

    public static IReadOnlyList<string> SupportedLyricsFormats { get; } =
        new[] { ".lrc" };

    /// <summary>
    /// Image formats indexed by the GeekBox Gallery module. Kept separate from
    /// <see cref="SupportedFormats"/> so image files are not routed to the media player.
    /// Backed by raw string[] for the WinRT QueryOptions ABI boundary.
    /// </summary>
    public static IReadOnlyList<string> SupportedImageFormats { get; } =
        new[] { ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".heif", ".avif", ".ico" };

    public static bool IsSupportedAudio(this IStorageFile file) => IsSupportedAudio(file.FileType);
    public static bool IsSupportedVideo(this IStorageFile file) => IsSupportedVideo(file.FileType);
    public static bool IsSupportedPlaylist(this IStorageFile file) => IsSupportedPlaylist(file.FileType);
    public static bool IsSupported(this IStorageFile file) => IsSupported(file.FileType);
    public static bool IsSupportedSubtitle(this IStorageFile file) => IsSupportedSubtitle(file.FileType);
    public static bool IsSupportedLyrics(this IStorageFile file) => IsSupportedLyrics(file.FileType);
    public static bool IsSupportedImage(this IStorageFile file) => IsSupportedImage(file.FileType);

    public static bool IsSupportedAudio(string extension) => SupportedAudioFormats.Contains(NormalizeExtension(extension));
    public static bool IsSupportedVideo(string extension) => SupportedVideoFormats.Contains(NormalizeExtension(extension));
    public static bool IsSupportedPlaylist(string extension) => SupportedPlaylistFormats.Contains(NormalizeExtension(extension));
    public static bool IsSupported(string extension) => SupportedFormats.Contains(NormalizeExtension(extension));
    public static bool IsSupportedSubtitle(string extension) => SupportedSubtitleFormats.Contains(NormalizeExtension(extension));
    public static bool IsSupportedLyrics(string extension) => SupportedLyricsFormats.Contains(NormalizeExtension(extension));
    public static bool IsSupportedImage(string extension) => SupportedImageFormats.Contains(NormalizeExtension(extension));

    public static MediaPlaybackType GetMediaTypeForExtension(string extension)
    {
        if (IsSupportedVideo(extension)) return MediaPlaybackType.Video;
        if (IsSupportedAudio(extension)) return MediaPlaybackType.Music;
        if (IsSupportedPlaylist(extension)) return MediaPlaybackType.Playlist;
        return MediaPlaybackType.Unknown;
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension)) return string.Empty;
        return extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
    }

    public static MediaPlaybackType GetMediaTypeForFile(IStorageFile file)
    {
        if (file.IsSupportedVideo()) return MediaPlaybackType.Video;
        if (file.IsSupportedAudio()) return MediaPlaybackType.Music;
        if (file.ContentType.StartsWith("image")) return MediaPlaybackType.Image;
        if (file.IsSupportedPlaylist()) return MediaPlaybackType.Playlist;
        return MediaPlaybackType.Unknown;
    }
}
