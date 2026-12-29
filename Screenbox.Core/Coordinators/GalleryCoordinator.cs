using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Screenbox.Core.Contexts;
using Screenbox.Core.Helpers;
using Screenbox.Core.Models;
using Screenbox.Core.Services;
using Windows.Storage;
using Windows.Storage.Search;
using Windows.System;

namespace Screenbox.Core.Coordinators;

/// <summary>
/// Stateful coordinator managing Pictures Library watchers, debounced refresh and
/// <see cref="GalleryContext"/> updates for the GeekBox Gallery module.
/// </summary>
public sealed partial class GalleryCoordinator : IGalleryCoordinator
{
    private readonly GalleryContext _context;
    private readonly IGalleryService _galleryService;
    private readonly LibrarySettingsContext _librarySettings;
    private readonly ILogger<GalleryCoordinator> _logger;

    private readonly DispatcherQueueTimer _refreshTimer;
    private StorageFileQueryResult? _imagesQuery;
    private CancellationTokenSource? _fetchCts;

    private bool UseIndexer => _librarySettings.UseIndexer;

    public GalleryCoordinator(
        GalleryContext context,
        IGalleryService galleryService,
        LibrarySettingsContext librarySettings,
        ILogger<GalleryCoordinator> logger)
    {
        _context = context;
        _galleryService = galleryService;
        _librarySettings = librarySettings;
        _logger = logger;

        DispatcherQueue dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _refreshTimer = dispatcherQueue.CreateTimer();
    }

    public async Task EnsureWatchingAsync()
    {
        if (_context.PicturesStorageLibrary is null)
        {
            _context.PicturesStorageLibrary = await _galleryService.InitializePicturesLibraryAsync();
        }

        if (_imagesQuery is not null && ShouldUpdateQuery(_imagesQuery, UseIndexer))
        {
            _imagesQuery.ContentsChanged -= OnImagesQueryContentsChanged;
            _imagesQuery = null;
        }

        bool hasAccess = true;
        if (SystemInformation.IsKnownFolderRequestAccessSupported)
        {
            KnownFoldersAccessStatus status = await KnownFolders.RequestAccessAsync(KnownFolderId.PicturesLibrary);
            hasAccess = status == KnownFoldersAccessStatus.Allowed ||
                        (SystemInformation.IsKnownFolderAllowedPerAppFolderSupported &&
                         status == KnownFoldersAccessStatus.AllowedPerAppFolder);
        }

        if (_imagesQuery is null && hasAccess)
        {
            _imagesQuery = _galleryService.CreatePicturesQuery(UseIndexer);
            _imagesQuery.ContentsChanged += OnImagesQueryContentsChanged;
        }
    }

    public async Task RefreshWatchersAsync()
    {
        StopWatching();
        await EnsureWatchingAsync();
    }

    public async Task FetchImagesAsync()
    {
        if (_imagesQuery is null) return;

        _fetchCts?.Cancel();
        using CancellationTokenSource cts = new();
        _fetchCts = cts;
        _context.IsLoadingImages = true;

        try
        {
            var progress = new Progress<GalleryLibrary>(report => _context.Images = report);
            GalleryLibrary result = await _galleryService.FetchImagesAsync(_imagesQuery, cts.Token, progress);
            _context.Images = result;
        }
        catch (OperationCanceledException)
        {
            // A newer scan has superseded this one.
        }
        finally
        {
            if (!cts.Token.IsCancellationRequested)
            {
                _context.IsLoadingImages = false;
            }

            _fetchCts = null;
        }
    }

    public void Dispose()
    {
        StopWatching();
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
    }

    private void StopWatching()
    {
        if (_imagesQuery is not null)
        {
            _imagesQuery.ContentsChanged -= OnImagesQueryContentsChanged;
            _imagesQuery = null;
        }

        _refreshTimer.Stop();
    }

    private void OnImagesQueryContentsChanged(object sender, object args)
    {
        async void FetchAction()
        {
            try
            {
                await FetchImagesAsync();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to refresh the gallery library after a contents change notification.");
            }
        }

        _refreshTimer.Debounce(FetchAction, TimeSpan.FromMilliseconds(1000));
    }

    private static bool ShouldUpdateQuery(IStorageQueryResultBase query, bool useIndexer)
    {
        QueryOptions options = query.GetCurrentQueryOptions();
        bool agree = useIndexer
            ? options.IndexerOption != IndexerOption.DoNotUseIndexer
            : options.IndexerOption == IndexerOption.DoNotUseIndexer;
        return !agree;
    }
}
