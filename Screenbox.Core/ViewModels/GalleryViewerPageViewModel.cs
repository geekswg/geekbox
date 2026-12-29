using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Screenbox.Core.Models;
using Screenbox.Core.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml.Media.Imaging;

namespace Screenbox.Core.ViewModels;

/// <summary>
/// Backing ViewModel for the immersive GeekBox Gallery image viewer.
/// </summary>
public sealed partial class GalleryViewerPageViewModel : ObservableObject, IDisposable
{
    private const double MinZoom = 0.5;
    private const double MaxZoom = 5.0;
    private const double ZoomStep = 0.25;
    private static readonly TimeSpan SlideshowInterval = TimeSpan.FromSeconds(3);

    [ObservableProperty] public partial int CurrentIndex { get; set; }
    [ObservableProperty] public partial BitmapImage? CurrentImage { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool IsSlideshowPlaying { get; set; }
    [ObservableProperty] public partial bool IsInfoPanelVisible { get; set; }
    [ObservableProperty] public partial double ZoomFactor { get; set; } = 1.0;
    [ObservableProperty] public partial int RotationAngle { get; set; }

    public GalleryImageViewModel? CurrentItem =>
        CurrentIndex >= 0 && CurrentIndex < _images.Length ? _images[CurrentIndex] : null;

    public int ImageCount => _images.Length;

    public string PositionText => _images.Length == 0
        ? string.Empty
        : $"{CurrentIndex + 1} / {_images.Length}";

    private readonly IGalleryThumbnailService _thumbnailService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _slideshowTimer;
    private readonly ILogger<GalleryViewerPageViewModel> _logger;

    private GalleryImageViewModel[] _images = [];
    private CancellationTokenSource? _loadCts;

    public GalleryViewerPageViewModel(
        IGalleryThumbnailService thumbnailService,
        ILogger<GalleryViewerPageViewModel> logger)
    {
        _thumbnailService = thumbnailService;
        _logger = logger;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _slideshowTimer = _dispatcherQueue.CreateTimer();
        _slideshowTimer.Interval = SlideshowInterval;
        _slideshowTimer.Tick += OnSlideshowTick;
    }

    /// <summary>
    /// Initializes the viewer with the navigation payload sent by <see cref="GalleryPageViewModel"/>.
    /// </summary>
    public void Load(GalleryViewerNavigationParameter parameter)
    {
        StopSlideshow();
        _images = parameter.Images is null ? [] : [.. parameter.Images];
        CurrentIndex = Math.Clamp(parameter.SelectedIndex, 0, Math.Max(0, _images.Length - 1));
        ResetViewTransform();
        _ = LoadCurrentImageAsync();
    }

    public async Task LoadCurrentImageAsync()
    {
        _loadCts?.Cancel();
        using CancellationTokenSource cts = new();
        _loadCts = cts;

        GalleryImageViewModel? item = CurrentItem;
        CurrentImage = null;
        if (item is null)
        {
            IsLoading = false;
            return;
        }

        IsLoading = true;
        try
        {
            if (await _thumbnailService.OpenImageAsync(item.Image.File, cts.Token) is { } stream)
            {
                using (stream)
                {
                    BitmapImage bitmap = new();
                    await bitmap.SetSourceAsync(stream);
                    if (!cts.IsCancellationRequested)
                    {
                        CurrentImage = bitmap;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A newer image selection superseded this load.
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to display image {FileName}.", item.Name);
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                IsLoading = false;
            }

            _loadCts = null;
        }
    }

    [RelayCommand]
    private void Next()
    {
        if (_images.Length == 0) return;
        CurrentIndex = (CurrentIndex + 1) % _images.Length;
        ResetViewTransform();
        _ = LoadCurrentImageAsync();
    }

    [RelayCommand]
    private void Previous()
    {
        if (_images.Length == 0) return;
        CurrentIndex = (CurrentIndex - 1 + _images.Length) % _images.Length;
        ResetViewTransform();
        _ = LoadCurrentImageAsync();
    }

    [RelayCommand]
    private void ZoomIn() => ZoomFactor = Math.Min(MaxZoom, ZoomFactor + ZoomStep);

    [RelayCommand]
    private void ZoomOut() => ZoomFactor = Math.Max(MinZoom, ZoomFactor - ZoomStep);

    [RelayCommand]
    private void ResetZoom() => ZoomFactor = 1.0;

    [RelayCommand]
    private void Rotate() => RotationAngle = (RotationAngle + 90) % 360;

    [RelayCommand]
    private void ToggleInfoPanel() => IsInfoPanelVisible = !IsInfoPanelVisible;

    [RelayCommand]
    private void ToggleSlideshow()
    {
        if (IsSlideshowPlaying)
        {
            StopSlideshow();
        }
        else if (_images.Length > 1)
        {
            IsSlideshowPlaying = true;
            _slideshowTimer.Start();
        }
    }

    [RelayCommand]
    private async Task OpenFileLocationAsync()
    {
        if (CurrentItem is null) return;
        try
        {
            StorageFolder? folder = await CurrentItem.Image.File.GetParentAsync();
            if (folder is not null)
            {
                FolderLauncherOptions options = new();
                options.ItemsToSelect.Add(CurrentItem.Image.File);
                await Launcher.LaunchFolderAsync(folder, options);
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to open image location.");
        }
    }

    [RelayCommand]
    private void CopyImage()
    {
        if (CurrentItem is null) return;
        try
        {
            DataPackage package = new();
            package.SetStorageItems((IStorageItem[])[CurrentItem.Image.File]);
            Clipboard.SetContent(package);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to copy image to clipboard.");
        }
    }

    public void Dispose()
    {
        StopSlideshow();
        _slideshowTimer.Tick -= OnSlideshowTick;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
    }

    private void ResetViewTransform()
    {
        ZoomFactor = 1.0;
        RotationAngle = 0;
    }

    private void StopSlideshow()
    {
        IsSlideshowPlaying = false;
        _slideshowTimer.Stop();
    }

    private void OnSlideshowTick(DispatcherQueueTimer sender, object args)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (IsSlideshowPlaying)
            {
                Next();
            }
        });
    }

    partial void OnCurrentIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentItem));
        OnPropertyChanged(nameof(PositionText));
    }
}
