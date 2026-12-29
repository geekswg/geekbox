using System;
using CommunityToolkit.Mvvm.DependencyInjection;
using Screenbox.Core.Enums;
using Screenbox.Core.Models;
using Screenbox.Core.Services;
using Screenbox.Core.ViewModels;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

using NavigationView = Microsoft.UI.Xaml.Controls.NavigationView;
using NavigationViewItem = Microsoft.UI.Xaml.Controls.NavigationViewItem;
using NavigationViewSelectionChangedEventArgs = Microsoft.UI.Xaml.Controls.NavigationViewSelectionChangedEventArgs;

namespace Screenbox.Pages;

/// <summary>
/// GeekBox Gallery photo browsing page.
/// </summary>
public sealed partial class GalleryPage : Page
{
    private GalleryPageViewModel ViewModel => (GalleryPageViewModel)DataContext;

    internal CommonViewModel Common { get; }

    private readonly IGalleryThumbnailService _thumbnailService;

    public GalleryPage()
    {
        InitializeComponent();
        DataContext = Ioc.Default.GetRequiredService<GalleryPageViewModel>();
        Common = Ioc.Default.GetRequiredService<CommonViewModel>();
        _thumbnailService = Ioc.Default.GetRequiredService<IGalleryThumbnailService>();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.UpdateGallery();
        SyncSortMenu();
    }

    private void LibraryNavView_OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            ViewModel.IsFolderView = tag == "folders";
        }
    }

    private void AllPhotosGridView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GalleryImageViewModel image)
        {
            ViewModel.OpenImageCommand.Execute(image);
        }
    }

    private void FoldersGridView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GalleryFolder folder)
        {
            ViewModel.SelectFolderCommand.Execute(folder);
            LibraryNavView.SelectedItem = AllPhotosMenuItem;
        }
    }

    private void AllPhotosGridView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Phase != 0) return;
        if (args.Item is GalleryImageViewModel image)
        {
            _ = image.LoadThumbnailAsync(_thumbnailService);
        }
    }

    private void SortMenu_Opening(object sender, object e) => SyncSortMenu();

    private void SortMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string tag } &&
            Enum.TryParse(tag, out GallerySortOrder order))
        {
            ViewModel.ChangeSortOrderCommand.Execute(order);
            SyncSortMenu();
        }
    }

    private void SyncSortMenu()
    {
        SortNewestItem.IsChecked = ViewModel.SortOrder == GallerySortOrder.DateCreatedDescending;
        SortOldestItem.IsChecked = ViewModel.SortOrder == GallerySortOrder.DateCreatedAscending;
        SortNameAscItem.IsChecked = ViewModel.SortOrder == GallerySortOrder.NameAscending;
        SortNameDescItem.IsChecked = ViewModel.SortOrder == GallerySortOrder.NameDescending;
        SortSizeDescItem.IsChecked = ViewModel.SortOrder == GallerySortOrder.SizeDescending;
        SortTypeItem.IsChecked = ViewModel.SortOrder == GallerySortOrder.TypeAscending;
    }
}
