using CommunityToolkit.Mvvm.ComponentModel;
using Screenbox.Core.Models;
using Windows.Storage;

namespace Screenbox.Core.Contexts;

/// <summary>
/// Holds the observable state for the GeekBox Gallery picture library.
/// Written by <see cref="Coordinators.GalleryCoordinator"/> and observed by Gallery ViewModels.
/// </summary>
public sealed partial class GalleryContext : ObservableRecipient
{
    [ObservableProperty]
    public partial StorageLibrary? PicturesStorageLibrary { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingImages { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedRecipients]
    public partial GalleryLibrary Images { get; set; } = GalleryLibrary.Empty;
}
