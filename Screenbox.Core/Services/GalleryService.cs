using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Screenbox.Core.Contexts;
using Screenbox.Core.Helpers;
using Screenbox.Core.Models;
using Windows.Storage;
using Windows.Storage.Search;

namespace Screenbox.Core.Services;

/// <summary>
/// Stateless picture library scanner for the GeekBox Gallery module.
/// </summary>
public sealed class GalleryService : IGalleryService
{
    private const int BatchSize = 100;

    private readonly LibrarySettingsContext _librarySettings;
    private readonly ILogger<GalleryService> _logger;

    public GalleryService(LibrarySettingsContext librarySettings, ILogger<GalleryService> logger)
    {
        _librarySettings = librarySettings;
        _logger = logger;
    }

    public async Task<StorageLibrary> InitializePicturesLibraryAsync()
    {
        StorageLibrary library = await StorageLibrary.GetLibraryAsync(KnownLibraryId.Pictures);
        try
        {
            library.ChangeTracker.Enable();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Could not enable Pictures library change tracking.");
        }

        return library;
    }

    public StorageFileQueryResult CreatePicturesQuery(bool useIndexer)
    {
        QueryOptions queryOptions = new(CommonFileQuery.DefaultQuery, FilesHelpers.SupportedImageFormats)
        {
            IndexerOption = useIndexer ? IndexerOption.UseIndexerWhenAvailable : IndexerOption.DoNotUseIndexer,
            FolderDepth = FolderDepth.Deep
        };

        return KnownFolders.PicturesLibrary.CreateFileQueryWithOptions(queryOptions);
    }

    public async Task<GalleryLibrary> FetchImagesAsync(
        StorageFileQueryResult queryResult,
        CancellationToken cancellationToken,
        IProgress<GalleryLibrary>? progress = null)
    {
        uint itemCount = await queryResult.GetItemCountAsync();
        List<GalleryImage> images = new((int)Math.Min(itemCount, int.MaxValue));

        for (uint offset = 0; offset < itemCount; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint batchCount = Math.Min(BatchSize, itemCount - offset);
            IReadOnlyList<StorageFile> batch = await queryResult.GetFilesAsync(offset, batchCount);

            GalleryImage?[] resolved = await Task.WhenAll(batch.Select(file => TryCreateImageAsync(file, cancellationToken)));
            foreach (GalleryImage? image in resolved)
            {
                if (image is not null)
                {
                    images.Add(image);
                }
            }

            progress?.Report(BuildLibrary(images));
        }

        return BuildLibrary(images);
    }

    private static async Task<GalleryImage?> TryCreateImageAsync(StorageFile file, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var basic = await file.GetBasicPropertiesAsync();
            var imageProps = await file.Properties.GetImagePropertiesAsync();
            return new GalleryImage(file, basic, imageProps);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Skip inaccessible or unsupported files without aborting the whole scan.
            return null;
        }
    }

    private static GalleryLibrary BuildLibrary(IReadOnlyList<GalleryImage> images)
    {
        var groups = images
            .GroupBy(static image => image.FolderPath, StringComparer.OrdinalIgnoreCase)
            .Select(static group =>
            {
                string folderName = string.IsNullOrEmpty(group.First().FolderName)
                    ? System.IO.Path.GetFileName(group.Key)
                    : group.First().FolderName;
                return new GalleryFolder(group.Key, folderName, group.Count(), group.FirstOrDefault());
            })
            .OrderByDescending(static folder => folder.Count)
            .ThenBy(static folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        return new GalleryLibrary(images.ToArray(), groups);
    }
}
