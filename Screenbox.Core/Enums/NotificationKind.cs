namespace Screenbox.Core.Enums;

public enum NotificationKind
{
    None,

    MusicLibraryAccessDenied,
    PicturesLibraryAccessDenied,
    VideosLibraryAccessDenied,

    InitializationFailed,
    FileOpenFailed,
    FolderAddFailed,
    MediaLoadFailed,
    SubtitleLoadFailed,
    LyricsLoadFailed,
    FrameSaveFailed,

    FrameSaved,
    SubtitleAdded,
    LyricsLoaded,
    PlaylistCreated,
    PlaylistDeleted,
    PlaylistRenamed,
    PlaylistItemsAdded,

    ResumePosition,
}
