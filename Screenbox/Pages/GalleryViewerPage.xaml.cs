using CommunityToolkit.Mvvm.DependencyInjection;
using Screenbox.Core.Models;
using Screenbox.Core.ViewModels;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace Screenbox.Pages;

/// <summary>
/// Immersive image viewer for the GeekBox Gallery module.
/// </summary>
public sealed partial class GalleryViewerPage : Page
{
    private GalleryViewerPageViewModel ViewModel => (GalleryViewerPageViewModel)DataContext;

    public GalleryViewerPage()
    {
        InitializeComponent();
        DataContext = Ioc.Default.GetRequiredService<GalleryViewerPageViewModel>();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is GalleryViewerNavigationParameter parameter)
        {
            ViewModel.Load(parameter);
        }

        Focus(FocusState.Programmatic);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Dispose();
        base.OnNavigatedFrom(e);
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                GoBack();
                break;
            case VirtualKey.Left:
                ViewModel.PreviousCommand.Execute(null);
                break;
            case VirtualKey.Right:
                ViewModel.NextCommand.Execute(null);
                break;
            case VirtualKey.Add:
                ViewModel.ZoomInCommand.Execute(null);
                break;
            case VirtualKey.Subtract:
                ViewModel.ZoomOutCommand.Execute(null);
                break;
            case VirtualKey.Number0:
            case VirtualKey.NumberPad0:
                ViewModel.ResetZoomCommand.Execute(null);
                break;
            case VirtualKey.R:
                ViewModel.RotateCommand.Execute(null);
                break;
            case VirtualKey.Space:
                ViewModel.ToggleSlideshowCommand.Execute(null);
                break;
            case VirtualKey.I:
                ViewModel.ToggleInfoPanelCommand.Execute(null);
                break;
            default:
                base.OnKeyDown(e);
                return;
        }

        e.Handled = true;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => GoBack();

    private void GoBack()
    {
        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
    }

    private void PhotoScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta > 0)
        {
            ViewModel.ZoomInCommand.Execute(null);
        }
        else if (delta < 0)
        {
            ViewModel.ZoomOutCommand.Execute(null);
        }

        e.Handled = true;
    }
}
