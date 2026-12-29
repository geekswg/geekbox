using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace Screenbox.Core.Services;

/// <summary>
/// Uses Windows Storage thumbnails and file streams to supply Gallery image data.
/// </summary>
public sealed class GalleryThumbnailService : IGalleryThumbnailService
{
    private readonly ILogger<GalleryThumbnailService> _logger;

    public GalleryThumbnailService(ILogger<GalleryThumbnailService> logger)
    {
        _logger = logger;
    }

    public async Task<IRandomAccessStream?> GetThumbnailAsync(
        StorageFile file,
        uint requestedSize = 400,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await file.GetThumbnailAsync(ThumbnailMode.PicturesView, requestedSize, ThumbnailOptions.ResizeThumbnail);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogDebug(e, "Failed to load thumbnail for {FileName}.", file.Name);
            return null;
        }
    }

    public async Task<IRandomAccessStream?> OpenImageAsync(StorageFile file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await file.OpenAsync(FileAccessMode.Read);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Failed to open image {FileName}.", file.Name);
            return null;
        }
    }
}
