using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Screenbox.Core.Models;
using Screenbox.Core.Services;
using Windows.UI.Xaml.Media.Imaging;

namespace Screenbox.Core.ViewModels;

/// <summary>
/// Observable wrapper around <see cref="GalleryImage"/> with lazy thumbnail loading.
/// Follows the observable domain entity pattern used by <see cref="MediaViewModel"/>.
/// </summary>
public sealed partial class GalleryImageViewModel : ObservableObject
{
    private WeakReference<BitmapImage>? _thumbnailRef;

    public GalleryImage Image { get; }

    public string Location => Image.Location;
    public string Name => Image.Name;
    public string DisplayName => Image.DisplayName;
    public string FileType => Image.FileType;
    public string FolderName => Image.FolderName;
    public string FolderPath => Image.FolderPath;
    public string Dimensions => Image.Dimensions;
    public DateTimeOffset DateCreated => Image.DateCreated;
    public ulong Size => Image.Size;
    public string SizeText => FormatFileSize(Image.Size);

    public BitmapImage? Thumbnail
    {
        get => _thumbnailRef is not null && _thumbnailRef.TryGetTarget(out BitmapImage? image) ? image : null;
        private set
        {
            if ((_thumbnailRef?.TryGetTarget(out BitmapImage? existing) ?? false) && existing == value) return;
            SetProperty(ref _thumbnailRef, value is null ? null : new WeakReference<BitmapImage>(value));
        }
    }

    public GalleryImageViewModel(GalleryImage image)
    {
        Image = image;
    }

    /// <summary>
    /// Loads a resized thumbnail on demand. Safe to call multiple times; subsequent calls are no-ops
    /// while the weak reference is alive.
    /// </summary>
    public async Task LoadThumbnailAsync(IGalleryThumbnailService thumbnailService, CancellationToken cancellationToken = default)
    {
        if (Thumbnail is not null) return;

        if (await thumbnailService.GetThumbnailAsync(Image.File, cancellationToken: cancellationToken) is { } stream)
        {
            using (stream)
            {
                BitmapImage image = new()
                {
                    DecodePixelType = DecodePixelType.Logical,
                    DecodePixelHeight = 320
                };

                try
                {
                    await image.SetSourceAsync(stream);
                }
                catch (Exception)
                {
                    // Unsupported or corrupt image; keep the placeholder glyph.
                    return;
                }

                Thumbnail = image;
            }
        }
    }

    private static string FormatFileSize(ulong bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        int index = -1;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", value, units[index]);
    }
}
