using System;
using System.IO;
using Windows.Storage;

namespace Screenbox.Core.Helpers;

/// <summary>
/// Lightweight file logger for crash diagnostics. Writes to LocalState\diag.log.
/// Never throws.
/// </summary>
public static class DiagLog
{
    private static readonly object Sync = new();

    public static void Write(string message)
    {
        try
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "diag.log");
            lock (Sync)
            {
                File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must never throw.
        }
    }
}
