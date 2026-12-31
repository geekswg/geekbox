using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Screenbox.Core.Helpers;

namespace Screenbox.Services;

/// <summary>
/// Shared-memory channel between GeekBox and the out-of-process desktop lyrics host
/// (DesktopLyrics\GeekBox.DesktopLyrics.exe). On some Windows 11 builds the shell cloaks any
/// top-level window created inside a UWP process (DWM_CLOAKED_SHELL), which made the
/// in-process overlay permanently invisible there. The host is a plain full-trust desktop
/// process that paints the overlay itself; the app writes the lyric frame into this block
/// every tick and applies the position / font size changes the host reports back.
/// </summary>
public sealed unsafe class DesktopLyricsBridge : IDisposable
{
    // The channel is a file-backed mapping on a small file in the package's LocalState
    // folder. GeekBox runs in an AppContainer, whose named kernel objects live in a private
    // namespace that a full-trust host process cannot open; a mapped file in LocalState is
    // shared by both processes.
    private const string StateFileName = "desktop_lyrics_state.bin";
    private const string HelperExeName = "GeekBox.DesktopLyrics.exe";

    // Layout must match DesktopLyricsHost\Host.cs.
    private const int OffMagic = 0;
    private const int OffVersion = 4;
    private const int OffSeq = 8;
    private const int OffCmd = 12;
    private const int OffVisible = 16;
    private const int OffFontLogical = 20;
    private const int OffLocked = 24;
    private const int OffOpacity = 28;
    private const int OffBgOpacity = 32;
    private const int OffShowTranslation = 36;
    private const int OffPositionMode = 40;
    private const int OffCustomX = 44;
    private const int OffCustomY = 48;
    private const int OffMainLen = 52;
    private const int OffTransLen = 56;
    private const int OffProgressBits = 60;
    private const int OffDrawAlphaBits = 64;
    private const int OffSlideLogical = 68;
    private const int OffSettled = 72;
    private const int OffTextVersion = 76;
    private const int OffFrameVersion = 80;
    private const int OffAppHeartbeat = 84;

    private const int OffHelperHeartbeat = 128;
    private const int OffHelperPid = 132;
    private const int OffHelperHwndLo = 136;
    private const int OffHelperHwndHi = 140;
    private const int OffHelperShown = 144;
    private const int OffHelperMode = 148;
    private const int OffHelperError = 152;
    private const int OffFbFontSeq = 156;
    private const int OffFbFontLogical = 160;
    private const int OffFbPosSeq = 164;
    private const int OffFbCustomX = 168;
    private const int OffFbCustomY = 172;
    private const int OffHelperWidth = 176;
    private const int OffHelperHeight = 180;
    private const int OffHelperX = 184;
    private const int OffHelperY = 188;
    private const int OffHelperCloaked = 192;
    private const int OffHelperDpi = 196;

    private const int OffMainText = 256;
    private const int MaxTextChars = 1024;
    private const int OffTransText = 2304;
    private const int StateSize = 4608;

    private const int Magic = 0x4C444247; // 'GBDL'
    private const int Version = 1;
    private const uint PageReadWrite = 0x04;
    private const uint FileMapWrite = 0x0002;
    private const uint FileMapRead = 0x0004;
    private const uint CreateNoWindow = 0x08000000;

    private FileStream? _stateStream;
    private IntPtr _hMap;
    private byte* _view;
    private bool _disposed;

    private int _appHeartbeat;
    private long _lastHeartbeatMs;
    private int _frameVersion;
    private int _textVersion;
    private string _lastMainText = string.Empty;
    private string _lastTransText = string.Empty;

    private int _lastHelperHeartbeat = int.MinValue;
    private long _lastHelperHeartbeatMs;
    private bool _helperSeen;

    public bool IsReady => _view != null && !_disposed;

    // ---- helper feedback (refreshed by Poll) ----
    public int HelperHeartbeat { get; private set; }
    public int HelperPid { get; private set; }
    public long HelperHwnd { get; private set; }
    public int HelperShown { get; private set; }
    public int HelperMode { get; private set; }
    public int HelperError { get; private set; }
    public int HelperCloaked { get; private set; }
    public int HelperDpi { get; private set; }
    public int HelperWidth { get; private set; }
    public int HelperHeight { get; private set; }
    public int HelperX { get; private set; }
    public int HelperY { get; private set; }
    public int FbFontSeq { get; private set; }
    public int FbFontLogical { get; private set; }
    public int FbPosSeq { get; private set; }
    public int FbCustomX { get; private set; }
    public int FbCustomY { get; private set; }

    public bool HelperAlive => _view != null && _helperSeen && Environment.TickCount64 - _lastHelperHeartbeatMs < 1500;

    /// <summary>Creates (or opens) the shared state file and maps it into memory.</summary>
    public bool Open()
    {
        if (_view != null) return true;
        try
        {
            string path = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, StateFileName);
            FileStream stream = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < StateSize)
            {
                stream.SetLength(StateSize);
                stream.Flush();
            }

            IntPtr handle = stream.SafeFileHandle.DangerousGetHandle();
            _hMap = CreateFileMappingW(handle, IntPtr.Zero, PageReadWrite, 0, StateSize, null);
            if (_hMap == IntPtr.Zero)
            {
                DiagLog.Write($"DesktopLyricsBridge: CreateFileMapping failed err={GetLastError()}");
                stream.Dispose();
                return false;
            }

            void* p = MapViewOfFile(_hMap, FileMapWrite | FileMapRead, 0, 0, (UIntPtr)StateSize);
            if (p == null)
            {
                DiagLog.Write($"DesktopLyricsBridge: MapViewOfFile failed err={GetLastError()}");
                CloseHandle(_hMap);
                _hMap = IntPtr.Zero;
                stream.Dispose();
                return false;
            }

            _stateStream = stream;
            _view = (byte*)p;

            // Fresh session: start from a clean header so a new host is detected by heartbeat.
            WriteInt(OffMagic, Magic);
            WriteInt(OffVersion, Version);
            WriteInt(OffSeq, 0);
            WriteInt(OffCmd, 0);
            WriteInt(OffVisible, 0);
            WriteInt(OffHelperHeartbeat, 0);
            WriteInt(OffHelperPid, 0);
            WriteInt(OffFbFontSeq, 0);
            WriteInt(OffFbPosSeq, 0);
            WriteInt(OffAppHeartbeat, 0);
            _lastHelperHeartbeat = 0;
            _appHeartbeat = 0;
            _frameVersion = 0;
            _textVersion = 0;
            _lastMainText = string.Empty;
            _lastTransText = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("DesktopLyricsBridge: open failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>Asks Windows to start the host through the manifest's fullTrustProcess extension.</summary>
    public void LaunchHost()
    {
        DesktopLyricsHostLauncher.Launch(TryLaunchDirect);
    }

    /// <summary>
    /// Fallback launcher: starts the host executable next to the app package with CreateProcess.
    /// Only possible because GeekBox declares the runFullTrust capability.
    /// </summary>
    private void TryLaunchDirect()
    {
        try
        {
            string helperPath = ResolveHelperPath();
            if (helperPath.Length == 0 || !File.Exists(helperPath))
            {
                DiagLog.Write($"DesktopLyricsBridge: helper not found ({helperPath})");
                return;
            }

            string cmdLine = "\"" + helperPath + "\"";
            char* cmd = stackalloc char[cmdLine.Length + 2];
            for (int i = 0; i < cmdLine.Length; i++) cmd[i] = cmdLine[i];
            cmd[cmdLine.Length] = '\0';

            fixed (char* exe = helperPath)
            {
                STARTUPINFOW si = default;
                si.cb = sizeof(STARTUPINFOW);
                PROCESS_INFORMATION pi = default;
                bool ok = CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow,
                    IntPtr.Zero, null, &si, &pi);
                if (ok)
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                    DiagLog.Write($"DesktopLyricsBridge: CreateProcess host ok pid={pi.dwProcessId}");
                }
                else
                {
                    DiagLog.Write($"DesktopLyricsBridge: CreateProcess host failed err={GetLastError()}");
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("DesktopLyricsBridge: direct launch failed: " + ex.Message);
        }
    }

    private static string ResolveHelperPath()
    {
        try
        {
            string install = Windows.ApplicationModel.Package.Current.InstalledLocation.Path;
            return Path.Combine(install, "DesktopLyrics", HelperExeName);
        }
        catch
        {
            // Fall back to the directory of the running executable.
        }

        try
        {
            char* buf = stackalloc char[1024];
            uint len = GetModuleFileNameW(IntPtr.Zero, buf, 1024);
            if (len > 0 && len < 1024)
            {
                string exe = new(buf, 0, (int)len);
                string? dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir)) return Path.Combine(dir, "DesktopLyrics", HelperExeName);
            }
        }
        catch
        {
            // Ignore, caller reports missing helper.
        }

        return string.Empty;
    }

    /// <summary>Writes the whole lyric frame. Called every tick while desktop lyrics are on.</summary>
    public void WriteFrame(bool visible, int fontLogical, bool locked, int opacity, int bgOpacity, bool showTranslation,
        int positionMode, int customX, int customY, string mainText, string translation,
        double progress, double drawAlpha, int slideLogical, bool settled)
    {
        if (_view == null || _disposed) return;

        long now = Environment.TickCount64;
        if (now - _lastHeartbeatMs >= 250)
        {
            _lastHeartbeatMs = now;
            _appHeartbeat++;
        }

        if (!string.Equals(mainText, _lastMainText, StringComparison.Ordinal) ||
            !string.Equals(translation, _lastTransText, StringComparison.Ordinal))
        {
            _textVersion++;
            _lastMainText = mainText;
            _lastTransText = translation;
        }

        _frameVersion++;

        int seq = ReadInt(OffSeq);
        WriteInt(OffSeq, seq + 1);
        Thread.MemoryBarrier();
        WriteInt(OffCmd, 0);
        WriteInt(OffVisible, visible ? 1 : 0);
        WriteInt(OffFontLogical, fontLogical);
        WriteInt(OffLocked, locked ? 1 : 0);
        WriteInt(OffOpacity, opacity);
        WriteInt(OffBgOpacity, bgOpacity);
        WriteInt(OffShowTranslation, showTranslation ? 1 : 0);
        WriteInt(OffPositionMode, positionMode);
        WriteInt(OffCustomX, customX);
        WriteInt(OffCustomY, customY);
        WriteString(OffMainText, mainText);
        WriteString(OffTransText, translation);
        WriteInt(OffMainLen, Math.Min(mainText.Length, MaxTextChars));
        WriteInt(OffTransLen, Math.Min(translation.Length, MaxTextChars));
        WriteInt(OffProgressBits, BitConverter.SingleToInt32Bits((float)progress));
        WriteInt(OffDrawAlphaBits, BitConverter.SingleToInt32Bits((float)drawAlpha));
        WriteInt(OffSlideLogical, slideLogical);
        WriteInt(OffSettled, settled ? 1 : 0);
        WriteInt(OffTextVersion, _textVersion);
        WriteInt(OffFrameVersion, _frameVersion);
        WriteInt(OffAppHeartbeat, _appHeartbeat);
        Thread.MemoryBarrier();
        WriteInt(OffSeq, seq + 2);
    }

    /// <summary>Reads the helper's heartbeat, window status and pending interaction feedback.</summary>
    public void Poll()
    {
        if (_view == null || _disposed) return;

        int hb = ReadInt(OffHelperHeartbeat);
        if (hb != _lastHelperHeartbeat)
        {
            _lastHelperHeartbeat = hb;
            _lastHelperHeartbeatMs = Environment.TickCount64;
            _helperSeen = true;
        }

        Thread.MemoryBarrier();
        HelperHeartbeat = hb;
        HelperPid = ReadInt(OffHelperPid);
        long lo = (uint)ReadInt(OffHelperHwndLo);
        long hi = (uint)ReadInt(OffHelperHwndHi);
        HelperHwnd = (hi << 32) | lo;
        HelperShown = ReadInt(OffHelperShown);
        HelperMode = ReadInt(OffHelperMode);
        HelperError = ReadInt(OffHelperError);
        HelperCloaked = ReadInt(OffHelperCloaked);
        HelperDpi = ReadInt(OffHelperDpi);
        HelperWidth = ReadInt(OffHelperWidth);
        HelperHeight = ReadInt(OffHelperHeight);
        HelperX = ReadInt(OffHelperX);
        HelperY = ReadInt(OffHelperY);
        FbFontSeq = ReadInt(OffFbFontSeq);
        FbFontLogical = ReadInt(OffFbFontLogical);
        FbPosSeq = ReadInt(OffFbPosSeq);
        FbCustomX = ReadInt(OffFbCustomX);
        FbCustomY = ReadInt(OffFbCustomY);
    }

    /// <summary>Forgets the last heartbeat so a relaunched host is detected as fresh.</summary>
    public void ResetLiveness()
    {
        _lastHelperHeartbeat = _view != null ? ReadInt(OffHelperHeartbeat) : int.MinValue;
        _helperSeen = false;
        _lastHelperHeartbeatMs = 0;
    }

    /// <summary>Asks the running host to exit (it also exits by itself once the app stops writing).</summary>
    public void RequestExit()
    {
        if (_view == null || _disposed) return;
        int seq = ReadInt(OffSeq);
        WriteInt(OffSeq, seq + 1);
        Thread.MemoryBarrier();
        WriteInt(OffCmd, 1);
        Thread.MemoryBarrier();
        WriteInt(OffSeq, seq + 2);
    }

    /// <summary>Reads the last lines of the host's own log, for the diagnostics card. Never throws.</summary>
    public static string ReadHostLogTail(int maxLines)
    {
        try
        {
            string?[] candidates =
            [
                SafeLocalStatePath("desktop_lyrics_host.log"),
                SafeLocalAppDataPath("desktop_lyrics_host.log")
            ];
            foreach (string? path in candidates)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                string[] lines = File.ReadAllLines(path);
                return lines.Length <= maxLines ? string.Join(Environment.NewLine, lines) : string.Join(Environment.NewLine, lines[^maxLines..]);
            }
        }
        catch
        {
            // Diagnostics must never throw.
        }

        return string.Empty;
    }

    private static string? SafeLocalStatePath(string fileName)
    {
        try
        {
            return Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, fileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeLocalAppDataPath(string fileName)
    {
        try
        {
            string? local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) return null;
            return Path.Combine(local, "GeekBox", fileName);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_view != null)
            {
                UnmapViewOfFile((IntPtr)_view);
                _view = null;
            }

            if (_hMap != IntPtr.Zero)
            {
                CloseHandle(_hMap);
                _hMap = IntPtr.Zero;
            }

            if (_stateStream != null)
            {
                _stateStream.Dispose();
                _stateStream = null;
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    // ---- raw access ----

    private int ReadInt(int offset) => *(int*)(_view + offset);

    private void WriteInt(int offset, int value) => *(int*)(_view + offset) = value;

    private void WriteString(int offset, string text)
    {
        int len = Math.Min(text.Length, MaxTextChars);
        if (len <= 0) return;
        fixed (char* src = text)
        {
            Buffer.MemoryCopy(src, _view + offset, MaxTextChars * 2, len * 2);
        }
    }

    // ---- native ----

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int cb;
        public char* lpReserved;
        public char* lpDesktop;
        public char* lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public byte* lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileMappingW")]
    private static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr lpAttributes, uint flProtect, uint maxHigh, uint maxLow, char* lpName);

    [DllImport("kernel32.dll")]
    private static extern void* MapViewOfFile(IntPtr hMap, uint desiredAccess, uint offHigh, uint offLow, UIntPtr numBytes);

    [DllImport("kernel32.dll")]
    private static extern bool UnmapViewOfFile(IntPtr ptr);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW")]
    private static extern bool CreateProcessW(char* appName, char* cmdLine, IntPtr procAttr, IntPtr threadAttr, bool inheritHandles,
        uint creationFlags, IntPtr env, char* currentDir, STARTUPINFOW* startup, PROCESS_INFORMATION* info);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW")]
    private static extern uint GetModuleFileNameW(IntPtr hModule, char* fileName, uint size);

    [DllImport("kernel32.dll")]
    private static extern uint GetLastError();
}
