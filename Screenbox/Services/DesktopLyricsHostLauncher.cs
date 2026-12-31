using System;
using System.Threading.Tasks;
using Screenbox.Core.Helpers;

namespace Screenbox.Services;

/// <summary>
/// Starts the out-of-process desktop lyrics host through the package's fullTrustProcess
/// extension. Kept in its own plain class: awaiting WinRT operations inside the unsafe
/// shared-memory bridge class trips the compiler's memory-safety diagnostics.
/// </summary>
internal static class DesktopLyricsHostLauncher
{
    public static void Launch(Action onLauncherFailed)
    {
        _ = LaunchAsync(onLauncherFailed);
    }

    private static async Task LaunchAsync(Action onLauncherFailed)
    {
        try
        {
            await Windows.ApplicationModel.FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync();
            DiagLog.Write("DesktopLyricsBridge: full-trust host launch requested");
        }
        catch (Exception ex)
        {
            DiagLog.Write("DesktopLyricsBridge: FullTrustProcessLauncher failed: " + ex.Message);
            try
            {
                onLauncherFailed();
            }
            catch
            {
                // Ignore secondary failures; the caller falls back to the in-process overlay.
            }
        }
    }
}
