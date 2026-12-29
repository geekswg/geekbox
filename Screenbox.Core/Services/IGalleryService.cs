using System;
using System.Threading;
using System.Threading.Tasks;
using Screenbox.Core.Contexts;
using Screenbox.Core.Helpers;
using Screenbox.Core.Models;
using Windows.Storage;
using Windows.Storage.Search;

namespace Screenbox.Core.Services;

/// <summary>
/// Stateless service for picture library discovery and snapshot building.
/// Does not access or modify <see cref="GalleryContext"/>; all context mutations are
/// performed by <see cref="Coordinators.GalleryCoordinator"/>.
/// </summary>
public interface IGalleryService
{
    /// <summary>
    /// Initializes (and enables change tracking on) the user's Pictures library.
    /// </summary>
    Task<StorageLibrary> InitializePicturesLibraryAsync();

    /// <summary>
    /// Creates a deep recursive query for supported image files in the Pictures library.
    /// </summary>
    StorageFileQueryResult CreatePicturesQuery(bool useIndexer);

    /// <summary>
    /// Builds a <see cref="GalleryLibrary"/> snapshot, reporting intermediate batches via <paramref name="progress"/>.
    /// </summary>
    Task<GalleryLibrary> FetchImagesAsync(
        StorageFileQueryResult queryResult,
        CancellationToken cancellationToken,
        IProgress<GalleryLibrary>? progress = null);
}
