using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Screenbox.Core.Services;

/// <summary>
/// Loads thumbnails and full-resolution streams for Gallery images.
/// </summary>
public interface IGalleryThumbnailService
{
    /// <summary>
    /// Gets a resized thumbnail stream for <paramref name="file"/>.
    /// </summary>
    Task<IRandomAccessStream?> GetThumbnailAsync(
        StorageFile file,
        uint requestedSize = 400,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the full-resolution image stream for <paramref name="file"/>.
    /// </summary>
    Task<IRandomAccessStream?> OpenImageAsync(StorageFile file, CancellationToken cancellationToken = default);
}
