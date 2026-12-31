using System;
using System.Linq;
using CommunityToolkit.Mvvm.DependencyInjection;
using Screenbox.Core.Helpers;
using Screenbox.Core.ViewModels;
using Screenbox.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.Xaml;
using Windows.Globalization;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Navigation;

// The Blank Page item template is documented at https://go.microsoft.com/fwlink/?LinkId=234238

namespace Screenbox.Pages;

/// <summary>
/// An empty page that can be used on its own or navigated to within a Frame.
/// </summary>
public sealed partial class SettingsPage : Page
{
    private const string SystemDefaultLanguage = "LanguageSystemDefault";

    internal SettingsPageViewModel ViewModel => (SettingsPageViewModel)DataContext;

    internal CommonViewModel Common { get; }

    // The view model uses an empty string for "system default". Using that value directly in the
    // ComboBox would result in a blank selected item on first launch.
    private string SelectedLanguage
    {
        get => string.IsNullOrEmpty(ViewModel.Language) ? SystemDefaultLanguage : ViewModel.Language;
        set => ViewModel.Language = value.Equals(SystemDefaultLanguage) ? string.Empty : value;
    }

    private string[] VlcCommandLineHelpTextParts { get; }

    private string[] LanguageOptions => _languageOptions;

    private static readonly string[] _languageOptions = [SystemDefaultLanguage, .. ApplicationLanguages.ManifestLanguages];

    public SettingsPage()
    {
        this.InitializeComponent();
        DataContext = Ioc.Default.GetRequiredService<SettingsPageViewModel>();
        Common = Ioc.Default.GetRequiredService<CommonViewModel>();

        var helpText = Strings.Resources.VlcCommandLineHelpText;
        VlcCommandLineHelpTextParts = helpText.Contains("{0}")
            ? helpText.Split("{0}").Select(s => s.Trim()).Take(2).ToArray()
            : new[] { helpText, string.Empty };
    }

    private string GetLyricsOffsetLabel(int offsetMs)
    {
        double seconds = offsetMs / 1000.0;
        return seconds > 0 ? $"+{seconds:0.0}s" : $"{seconds:0.0}s";
    }

    private void ResetLyricsOffsetButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.PlayerSettings.LyricsOffsetMs = 0;
    }

    private void ResetDesktopLyricsRenderModeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DesktopLyricsService? service = Ioc.Default.GetService<DesktopLyricsService>();
            service?.ResetRenderMode();
        }
        catch (Exception ex)
        {
            DiagLog.Write("ResetRenderMode failed: " + ex);
        }
    }

    private void CopyDesktopLyricsDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        string status;
        try
        {
            DesktopLyricsService? service = Ioc.Default.GetService<DesktopLyricsService>();
            status = service?.GetDiagnostics() ?? "DesktopLyricsService 未初始化";
        }
        catch (Exception ex)
        {
            status = "DesktopLyricsService 获取失败: " + ex.Message;
        }

        string log = DiagLog.ReadTail(80);
        string hostLog = DesktopLyricsBridge.ReadHostLogTail(60);
        string hostSection = string.IsNullOrEmpty(hostLog)
            ? string.Empty
            : $"{Environment.NewLine}--- desktop_lyrics_host.log tail ---{Environment.NewLine}{hostLog}";
        DataPackage package = new();
        package.SetText($"{status}{Environment.NewLine}--- diag.log tail ---{Environment.NewLine}{log}{hostSection}");
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    private string GetOpacityLabel(int opacity)
    {
        return $"{opacity}%";
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadLibraryLocations();
        await ViewModel.LoadFrameCaptureFolderAsync();
        await AudioVisualSelector.ViewModel.InitializeVisualizers();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.OnNavigatedFrom();
    }

    private async void ManageSystemIndexingCard_Click(object sender, Windows.UI.Xaml.RoutedEventArgs e)
    {
        await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:search"));
    }

    [DynamicWindowsRuntimeCast(typeof(Frame))]
    private void ThemeComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Window.Current.Content is Frame rootFrame)
        {
            rootFrame.RequestedTheme = ViewModel.GeneralSettings.Theme;
        }
    }

    private void LanguageComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplicationLanguages.PrimaryLanguageOverride = ViewModel.Language;
    }

    private void ChangeFrameCaptureLocationHyperlink_OnClick(Hyperlink sender, HyperlinkClickEventArgs args)
    {
        ViewModel.ChangeFrameCaptureLocationCommand.Execute(null);
    }
}
