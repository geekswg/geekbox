using System.Collections.Generic;

namespace Screenbox.Core.Models;

/// <summary>
/// Immutable snapshot of the user's picture library.
/// Replace the entire instance when the library is updated rather than mutating collections in place.
/// </summary>
public sealed class GalleryLibrary
{
    public static readonly GalleryLibrary Empty = new GalleryLibrary([], []);

    public GalleryLibrary(IReadOnlyList<GalleryImage> images, IReadOnlyList<GalleryFolder> folders)
    {
        Images = images;
        Folders = folders;
    }

    public IReadOnlyList<GalleryImage> Images { get; }

    public IReadOnlyList<GalleryFolder> Folders { get; }
}
