using System.Collections.Generic;
using Screenbox.Core.ViewModels;

namespace Screenbox.Core.Models;

/// <summary>
/// Navigation payload for <see cref="GalleryViewerPageViewModel"/>.
/// </summary>
public sealed class GalleryViewerNavigationParameter
{
    public GalleryViewerNavigationParameter(IReadOnlyList<GalleryImageViewModel> images, int selectedIndex)
    {
        Images = images;
        SelectedIndex = selectedIndex;
    }

    public IReadOnlyList<GalleryImageViewModel> Images { get; }

    public int SelectedIndex { get; }
}
