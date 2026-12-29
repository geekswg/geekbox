using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Screenbox.Core.Contexts;
using Screenbox.Core.Coordinators;
using Screenbox.Core.Enums;
using Screenbox.Core.Helpers;
using Screenbox.Core.Messages;
using Screenbox.Core.Models;
using Screenbox.Core.Services;
using Windows.System;

namespace Screenbox.Core.ViewModels;

/// <summary>
/// Backing ViewModel for the GeekBox Gallery photo browsing page.
/// </summary>
public sealed partial class GalleryPageViewModel : ObservableRecipient,
    IRecipient<PropertyChangedMessage<GalleryLibrary>>
{
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool HasImages { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = string.Empty;
    [ObservableProperty] public partial GallerySortOrder SortOrder { get; set; }
    [ObservableProperty] public partial string ActiveFolderName { get; set; } = string.Empty;
    [ObservableProperty] public partial string ActiveFolderPath { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsFolderView { get; set; }

    public bool HasActiveFolder => !string.IsNullOrEmpty(ActiveFolderPath);

    public bool HasLibrary => _galleryContext.PicturesStorageLibrary is not null;

    public bool IsAllPhotos => string.IsNullOrEmpty(ActiveFolderPath);

    private readonly BulkObservableCollection<GalleryImageViewModel> _images = new();
    public ObservableCollection<GalleryImageViewModel> Images => _images;

    private readonly BulkObservableCollection<GalleryFolder> _folders = new();
    public ObservableCollection<GalleryFolder> Folders => _folders;

    private readonly Dictionary<string, GalleryImageViewModel> _viewModelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly GalleryContext _galleryContext;
    private readonly LibrarySettingsContext _librarySettings;
    private readonly IGalleryCoordinator _galleryCoordinator;
    private readonly INavigationService _navigationService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly ILogger<GalleryPageViewModel> _logger;

    public GalleryPageViewModel(
        GalleryContext galleryContext,
        LibrarySettingsContext librarySettings,
        IGalleryCoordinator galleryCoordinator,
        INavigationService navigationService,
        ILogger<GalleryPageViewModel> logger)
    {
        _galleryContext = galleryContext;
        _librarySettings = librarySettings;
        _galleryCoordinator = galleryCoordinator;
        _navigationService = navigationService;
        _logger = logger;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        SortOrder = _librarySettings.GallerySortOrder;

        Messenger.Register<PropertyChangedMessage<GalleryLibrary>>(this);
    }

    public void Receive(PropertyChangedMessage<GalleryLibrary> message)
    {
        _dispatcherQueue.TryEnqueue(UpdateGallery);
    }

    /// <summary>
    /// Synchronizes the visible lists with the latest <see cref="GalleryContext.Images"/> snapshot.
    /// </summary>
    public void UpdateGallery()
    {
        IsLoading = _galleryContext.IsLoadingImages;
        GalleryLibrary library = _galleryContext.Images;

        _folders.ReplaceAll(library.Folders);

        HashSet<string> currentLocations = new(library.Images.Count, StringComparer.OrdinalIgnoreCase);
        foreach (GalleryImage image in library.Images)
        {
            currentLocations.Add(image.Location);
            if (!_viewModelCache.ContainsKey(image.Location))
            {
                _viewModelCache[image.Location] = new GalleryImageViewModel(image);
            }
        }

        foreach (string location in _viewModelCache.Keys.ToArray())
        {
            if (!currentLocations.Contains(location))
            {
                _viewModelCache.Remove(location);
            }
        }

        if (!string.IsNullOrEmpty(ActiveFolderPath) &&
            !library.Folders.Any(f => string.Equals(f.Path, ActiveFolderPath, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveFolderPath = string.Empty;
            ActiveFolderName = string.Empty;
        }

        ApplyFilter();
        AddFolderCommand.NotifyCanExecuteChanged();
    }

    partial void OnActiveFolderPathChanged(string value) => OnPropertyChanged(nameof(HasActiveFolder));

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        IEnumerable<GalleryImageViewModel> query = _viewModelCache.Values;

        if (!string.IsNullOrEmpty(ActiveFolderPath))
        {
            query = query.Where(item => string.Equals(item.FolderPath, ActiveFolderPath, StringComparison.OrdinalIgnoreCase));
        }

        string filter = SearchQuery.Trim();
        if (filter.Length > 0)
        {
            query = query.Where(item =>
                item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                item.FolderName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                item.FileType.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        List<GalleryImageViewModel> sorted = SortOrder switch
        {
            GallerySortOrder.DateCreatedAscending => query.OrderBy(static item => item.DateCreated).ToList(),
            GallerySortOrder.NameAscending => query.OrderBy(static item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            GallerySortOrder.NameDescending => query.OrderByDescending(static item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            GallerySortOrder.SizeDescending => query.OrderByDescending(static item => item.Size).ToList(),
            GallerySortOrder.TypeAscending => query.OrderBy(static item => item.FileType, StringComparer.OrdinalIgnoreCase).ThenBy(static item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => query.OrderByDescending(static item => item.DateCreated).ToList()
        };

        if (sorted.Count < 5000)
        {
            _images.SyncItems(sorted);
        }
        else
        {
            _images.ReplaceAll(sorted);
        }

        HasImages = _images.Count > 0;
    }

    [RelayCommand]
    private void OpenImage(GalleryImageViewModel? image)
    {
        if (image is null) return;
        int index = _images.IndexOf(image);
        if (index < 0) return;

        var parameter = new GalleryViewerNavigationParameter(_images.ToArray(), index);
        _navigationService.Navigate(typeof(GalleryViewerPageViewModel), parameter);
    }

    [RelayCommand]
    private void SelectFolder(GalleryFolder? folder)
    {
        if (folder is null)
        {
            ShowAllPhotos();
            return;
        }

        ActiveFolderPath = folder.Path;
        ActiveFolderName = folder.Name;
        IsFolderView = false;
        ApplyFilter();
    }

    [RelayCommand]
    private void ShowAllPhotos()
    {
        ActiveFolderPath = string.Empty;
        ActiveFolderName = string.Empty;
        IsFolderView = false;
        ApplyFilter();
    }

    [RelayCommand]
    private void ChangeSortOrder(GallerySortOrder order)
    {
        SortOrder = order;
        _librarySettings.GallerySortOrder = order;
        ApplyFilter();
    }

    [RelayCommand(CanExecute = nameof(HasLibrary))]
    private async Task AddFolderAsync()
    {
        if (_galleryContext.PicturesStorageLibrary is null) return;
        try
        {
            await _galleryContext.PicturesStorageLibrary.RequestAddFolderAsync();
            await RefreshAsync();
        }
        catch (Exception e)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.FolderAddFailed, message: e.Message));
            _logger.LogError(e, "Failed to add a folder to the Pictures library.");
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            await _galleryCoordinator.RefreshWatchersAsync();
            await _galleryCoordinator.FetchImagesAsync();
        }
        catch (UnauthorizedAccessException)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.PicturesLibraryAccessDenied));
        }
        catch (Exception e)
        {
            Messenger.Send(new NotificationMessage(NotificationLevel.Error, NotificationKind.None, message: e.Message));
            _logger.LogError(e, "Failed to refresh the gallery library.");
        }
    }
}
