using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GeekBox.DesktopLyricsHost
{
    /// <summary>
    /// Stand-alone desktop lyrics overlay. GeekBox (a UWP process) cannot reliably show a
    /// Win32 overlay window on every Windows 11 build: the shell cloaks any top-level window
    /// created inside the UWP process (DWM_CLOAKED_SHELL), including plain non-layered popups.
    /// This host runs as a normal desktop process (full-trust process of the GeekBox package),
    /// reads the lyric frame written by the app from shared memory and paints the overlay with
    /// UpdateLayeredWindow. Direct manipulation (drag / resize / wheel) is handled here and the
    /// new position or font size is written back to the app, which persists it as a setting.
    /// </summary>
    internal sealed class Host
    {
        private const string WindowClass = "GeekBoxDesktopLyricsHost";
        private const string StateFileName = "desktop_lyrics_state.bin";
        private const string MutexName = "Local\\GeekBox.DesktopLyrics.Host.v1";
        private const int StateSize = 4608;
        private const int Magic = 0x4C444247; // 'GBDL'
        private const int Version = 1;

        // ---- shared memory layout (must match DesktopLyricsSharedState in the app) ----
        private const int OffMagic = 0;            // int
        private const int OffVersion = 4;          // int
        private const int OffSeq = 8;              // int, seqlock
        private const int OffCmd = 12;             // int, 1 = exit
        private const int OffVisible = 16;         // int 0/1
        private const int OffFontLogical = 20;     // int 20..56
        private const int OffLocked = 24;          // int 0/1
        private const int OffOpacity = 28;         // int 0..100 overall opacity
        private const int OffBgOpacity = 32;       // int 0..100 pill opacity
        private const int OffShowTranslation = 36; // int 0/1
        private const int OffPositionMode = 40;    // int 0 bottom, 1 top, 2 middle, 3 custom
        private const int OffCustomX = 44;         // int
        private const int OffCustomY = 48;         // int
        private const int OffMainLen = 52;         // int chars
        private const int OffTransLen = 56;        // int chars
        private const int OffProgressBits = 60;    // float bits 0..1
        private const int OffDrawAlphaBits = 64;   // float bits 0..1
        private const int OffSlideLogical = 68;    // int logical px (96 dpi)
        private const int OffSettled = 72;         // int 0/1
        private const int OffTextVersion = 76;     // int
        private const int OffFrameVersion = 80;    // int
        private const int OffAppHeartbeat = 84;    // int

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

        private const int OffMainText = 256;       // UTF-16, 1024 chars
        private const int MainTextCapacity = 1024;
        private const int OffTransText = 2304;     // UTF-16, 1024 chars
        private const int TransTextCapacity = 1024;

        private const int ModeUlw = 0;
        private const int ModeColorKey = 1;
        private const int ModeSolid = 2;

        // ---- window / state ----
        private IntPtr _hwnd;
        private IntPtr _hInstance;
        private Native.WndProcDelegate _wndProc;
        private string _logPath;
        private int _dpi = 96;
        private int _width;
        private int _height;
        private int _winX;
        private int _winY;
        private bool _shown;
        private bool _closing;

        // ---- shared memory ----
        private FileStream _fileStream;
        private MemoryMappedFile _mmf;
        private MemoryMappedViewAccessor _acc;

        // ---- frame state (written by the app) ----
        private int _cmd;
        private int _visible;
        private int _fontLogical = 34;
        private int _locked;
        private int _opacity = 100;
        private int _bgOpacity = 45;
        private int _showTranslation = 1;
        private int _positionMode;
        private int _customX = -1;
        private int _customY = -1;
        private string _mainText = string.Empty;
        private string _transText = string.Empty;
        private float _progress;
        private float _drawAlpha = 1f;
        private int _slideLogical;
        private int _settled = 1;
        private int _appHeartbeat;

        // ---- helper feedback ----
        private int _hbCounter;
        private int _fbFontSeq;
        private int _fbPosSeq;
        private long _lastFeedbackMs;
        private long _lastAppHbMs;
        private int _lastAppHbValue;

        // ---- layout / render cache ----
        private string _layoutKey = string.Empty;
        private bool _forceRender = true;
        private bool _chromeDirty = true;
        private bool _chromeVisible;
        private int _lastProgressBits = int.MinValue;
        private int _lastAlphaBits = int.MinValue;
        private int _lastSlide = int.MinValue;
        private int _lastSettled = -1;
        private string _lastMain = null;
        private string _lastTrans = null;
        private int _lastFontPx = -1;
        private int _lastShowTrans = -1;
        private int _lastBgOpacity = -1;
        private int _lastOpacity = -1;
        private int _lastLocked = -1;
        private int _lastMode = -1;
        private int _appliedExStyle;

        // ---- painting surfaces ----
        private IntPtr _paintDc;
        private IntPtr _paintBitmap;
        private IntPtr _paintBits;
        private IntPtr _paintOldBitmap;
        private IntPtr _maskDc;
        private IntPtr _maskBitmap;
        private IntPtr _maskBits;
        private IntPtr _maskOldBitmap;
        private IntPtr _font;
        private IntPtr _cursorSizeAll;
        private IntPtr _cursorSizeNwse;
        private byte[] _pixels = new byte[0];
        private byte[] _maskBuffer = new byte[0];
        private byte[] _chromePixels = new byte[0];
        private readonly Dictionary<string, LineRaster> _rasterCache = new Dictionary<string, LineRaster>();
        private int _mode = ModeUlw;
        private int _ulwFailures;
        private bool _renderErrorLogged;
        private double _drawAlphaActive = 1;

        // ---- transition feedback (optimistic local state until the app echoes it) ----
        private int? _liveFontLogical;
        private int? _pendingFontLogical;
        private long _pendingFontAtMs;
        private bool _stickyPosition;
        private int _stickyX;
        private int _stickyY;
        private long _stickyAtMs;
        private int _mouseMode;
        private int _grabDx;
        private int _grabDy;
        private int _resizeStartY;
        private int _resizeStartFontLogical;
        private bool _manualActive;
        private int _manualX;
        private int _manualY;
        private int _tickCount;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private const int MouseModeNone = 0;
        private const int MouseModeMove = 1;
        private const int MouseModeResize = 2;

        private long NowMs
        {
            get { return _clock.ElapsedMilliseconds; }
        }

        // ====================================================================================
        // Entry point
        // ====================================================================================

        public static int Main()
        {
            bool createdNew;
            using (Mutex mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    return 0;
                }

                Host host = new Host();
                return host.Run();
            }
        }

        private int Run()
        {
            try
            {
                _hInstance = Native.GetModuleHandleW(null);
                Log("host starting pid=" + Process.GetCurrentProcess().Id + " os=" + Environment.OSVersion.Version);

                if (!OpenSharedState())
                {
                    Log("failed to open shared state; exiting");
                    return 2;
                }

                if (!CreateOverlayWindow())
                {
                    Log("failed to create overlay window; exiting");
                    return 3;
                }

                _cursorSizeAll = Native.LoadCursorW(IntPtr.Zero, new IntPtr(Native.IdcSizeAll));
                _cursorSizeNwse = Native.LoadCursorW(IntPtr.Zero, new IntPtr(Native.IdcSizeNwse));
                _lastAppHbMs = NowMs;

                if (!EnsurePaintingResources())
                {
                    Log("failed to create painting resources; exiting");
                    return 4;
                }

                Native.SetTimer(_hwnd, new UIntPtr(1), 16, IntPtr.Zero);
                Log("host ready hwnd=0x" + _hwnd.ToInt64().ToString("X") + " dpi=" + _dpi);

                Native.MSG msg;
                while (Native.GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessageW(ref msg);
                }

                Cleanup();
                Log("host exited");
                return 0;
            }
            catch (Exception ex)
            {
                Log("fatal: " + ex);
                return 5;
            }
        }

        // ====================================================================================
        // Shared memory
        // ====================================================================================

        private bool OpenSharedState()
        {
            // The channel is a file-backed mapping on a small file in the package's LocalState
            // folder rather than a named section: GeekBox runs in an AppContainer, whose named
            // kernel objects live in a private namespace that a full-trust process cannot see,
            // while files in LocalState are shared by both processes.
            string path = ResolveStatePath();
            for (int attempt = 0; attempt < 60; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    FileStream fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length < StateSize)
                    {
                        fs.Dispose();
                        Thread.Sleep(25);
                        continue;
                    }

                    MemoryMappedFile mmf = MemoryMappedFile.CreateFromFile(fs, null, StateSize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, true);
                    MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, StateSize, MemoryMappedFileAccess.ReadWrite);
                    if (acc == null)
                    {
                        mmf.Dispose();
                        fs.Dispose();
                        Thread.Sleep(25);
                        continue;
                    }

                    _fileStream = fs;
                    _mmf = mmf;
                    _acc = acc;
                    Log("state file mapped: " + path);
                    return true;
                }
                catch (Exception ex)
                {
                    if (attempt == 0 || attempt == 40) Log("open state file error: " + ex.Message);
                    Thread.Sleep(25);
                }
            }

            Log("state file not available: " + path);
            return false;
        }

        private static string ResolveStatePath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            try
            {
                StringBuilder sb = new StringBuilder(256);
                int len = sb.Capacity;
                if (Native.GetCurrentPackageFamilyName(ref len, sb) == 0 && sb.Length > 0)
                {
                    string dir = Path.Combine(Path.Combine(Path.Combine(local, "Packages"), sb.ToString()), "LocalState");
                    return Path.Combine(dir, StateFileName);
                }
            }
            catch
            {
                // Fall through to the plain local app data folder.
            }

            return Path.Combine(Path.Combine(local, "GeekBox"), StateFileName);
        }

        private bool ReadState()
        {
            try
            {
                int s1 = _acc.ReadInt32(OffSeq);
                if ((s1 & 1) != 0) return false;
                Thread.MemoryBarrier();

                int magic = _acc.ReadInt32(OffMagic);
                int cmd = _acc.ReadInt32(OffCmd);
                int visible = _acc.ReadInt32(OffVisible);
                int fontLogical = _acc.ReadInt32(OffFontLogical);
                int locked = _acc.ReadInt32(OffLocked);
                int opacity = _acc.ReadInt32(OffOpacity);
                int bgOpacity = _acc.ReadInt32(OffBgOpacity);
                int showTranslation = _acc.ReadInt32(OffShowTranslation);
                int positionMode = _acc.ReadInt32(OffPositionMode);
                int customX = _acc.ReadInt32(OffCustomX);
                int customY = _acc.ReadInt32(OffCustomY);
                int mainLen = _acc.ReadInt32(OffMainLen);
                int transLen = _acc.ReadInt32(OffTransLen);
                int progressBits = _acc.ReadInt32(OffProgressBits);
                int alphaBits = _acc.ReadInt32(OffDrawAlphaBits);
                int slideLogical = _acc.ReadInt32(OffSlideLogical);
                int settled = _acc.ReadInt32(OffSettled);
                int appHeartbeat = _acc.ReadInt32(OffAppHeartbeat);
                int mainLenClamped = Math.Max(0, Math.Min(mainLen, MainTextCapacity));
                int transLenClamped = Math.Max(0, Math.Min(transLen, TransTextCapacity));
                string mainText = ReadString(OffMainText, mainLenClamped);
                string transText = ReadString(OffTransText, transLenClamped);
                Thread.MemoryBarrier();
                int s2 = _acc.ReadInt32(OffSeq);
                if (s1 != s2) return false;

                if (magic != Magic)
                {
                    _cmd = 0;
                    _visible = 0;
                    return true;
                }

                _cmd = cmd;
                _visible = visible;
                _fontLogical = fontLogical;
                _locked = locked;
                _opacity = opacity;
                _bgOpacity = bgOpacity;
                _showTranslation = showTranslation;
                _positionMode = positionMode;
                _customX = customX;
                _customY = customY;
                _mainText = mainText;
                _transText = transText;
                _progress = BitConverter.ToSingle(BitConverter.GetBytes(progressBits), 0);
                _drawAlpha = BitConverter.ToSingle(BitConverter.GetBytes(alphaBits), 0);
                _slideLogical = slideLogical;
                _settled = settled;
                _appHeartbeat = appHeartbeat;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private string ReadString(int offset, int length)
        {
            if (length <= 0) return string.Empty;
            char[] buffer = new char[length];
            _acc.ReadArray<char>(offset, buffer, 0, length);
            return new string(buffer);
        }

        private void WriteFeedbackInt(int offset, int value)
        {
            _acc.Write(offset, value);
        }

        private void WriteFeedbackFont(int logical)
        {
            _fbFontSeq++;
            _acc.Write(OffFbFontLogical, logical);
            Thread.MemoryBarrier();
            _acc.Write(OffFbFontSeq, _fbFontSeq);
            Log("feedback font logical=" + logical + " seq=" + _fbFontSeq);
        }

        private void WriteFeedbackPosition(int x, int y)
        {
            _fbPosSeq++;
            _acc.Write(OffFbCustomX, x);
            _acc.Write(OffFbCustomY, y);
            Thread.MemoryBarrier();
            _acc.Write(OffFbPosSeq, _fbPosSeq);
            Log("feedback position x=" + x + " y=" + y + " seq=" + _fbPosSeq);
        }

        private void WriteFeedbackHeartbeat(bool force)
        {
            long now = NowMs;
            if (!force && now - _lastFeedbackMs < 350) return;
            _lastFeedbackMs = now;
            _hbCounter++;
            WriteFeedbackInt(OffHelperPid, (int)Native.GetCurrentProcessId());
            long hw = _hwnd.ToInt64();
            WriteFeedbackInt(OffHelperHwndLo, (int)(hw & 0xFFFFFFFF));
            WriteFeedbackInt(OffHelperHwndHi, (int)((hw >> 32) & 0xFFFFFFFF));
            WriteFeedbackInt(OffHelperShown, _shown ? 1 : 0);
            WriteFeedbackInt(OffHelperMode, _mode);
            WriteFeedbackInt(OffHelperWidth, _width);
            WriteFeedbackInt(OffHelperHeight, _height);
            WriteFeedbackInt(OffHelperX, _winX);
            WriteFeedbackInt(OffHelperY, _winY);
            WriteFeedbackInt(OffHelperDpi, _dpi);
            int cloaked = 0;
            if (_hwnd != IntPtr.Zero)
            {
                if (Native.DwmGetWindowAttribute(_hwnd, Native.DwmwaCloaked, out cloaked, sizeof(int)) != 0) cloaked = -1;
            }

            WriteFeedbackInt(OffHelperCloaked, cloaked);
            Thread.MemoryBarrier();
            WriteFeedbackInt(OffHelperHeartbeat, _hbCounter);
        }

        private void WriteFeedbackError(int code)
        {
            WriteFeedbackInt(OffHelperError, code);
            Thread.MemoryBarrier();
        }

        // ====================================================================================
        // Window creation & message loop
        // ====================================================================================

        private bool CreateOverlayWindow()
        {
            if (_wndProc == null) _wndProc = WndProc;
            Native.WNDCLASSEXW wc = new Native.WNDCLASSEXW();
            wc.cbSize = (uint)Marshal.SizeOf(typeof(Native.WNDCLASSEXW));
            wc.lpfnWndProc = _wndProc;
            wc.hInstance = _hInstance;
            wc.lpszClassName = WindowClass;
            ushort atom = Native.RegisterClassExW(ref wc);
            if (atom == 0 && Native.GetLastError() != 1410)
            {
                Log("RegisterClassEx failed err=" + Native.GetLastError());
                return false;
            }

            int exStyle = Native.ExLayered | Native.ExToolWindow | Native.ExTopmost | Native.ExNoActivate;
            _hwnd = Native.CreateWindowExW(exStyle, WindowClass, null, Native.WsPopup, 0, 0, 64, 64,
                IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                Log("CreateWindowEx failed err=" + Native.GetLastError());
                return false;
            }

            _appliedExStyle = exStyle;
            int dpi = (int)Native.GetDpiForWindow(_hwnd);
            if (dpi < 96) dpi = (int)Native.GetDpiForSystem();
            if (dpi < 96) dpi = 96;
            _dpi = dpi;
            return true;
        }

        private bool EnsurePaintingResources()
        {
            _paintDc = Native.CreateCompatibleDC(IntPtr.Zero);
            _maskDc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (_paintDc == IntPtr.Zero || _maskDc == IntPtr.Zero) return false;

            CreateSurface(_paintDc, 64, 64, out _paintBitmap, out _paintBits, out _paintOldBitmap);
            CreateSurface(_maskDc, 64, 64, out _maskBitmap, out _maskBits, out _maskOldBitmap);
            if (_paintBitmap == IntPtr.Zero || _maskBitmap == IntPtr.Zero) return false;

            _font = CreateFont(32, 400);
            _width = 64;
            _height = 64;
            return true;
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Native.WmNcHitTest:
                    return new IntPtr(_locked != 0 ? Native.HtTransparent : Native.HtClient);
                case Native.WmEraseBkgnd:
                    return new IntPtr(1);
                case Native.WmSetCursor:
                    if (_locked == 0)
                    {
                        Native.POINT pt;
                        if (Native.GetCursorPos(out pt))
                        {
                            Native.ScreenToClient(hWnd, ref pt);
                            IntPtr cursor = IsResizeHit(pt.X, pt.Y) ? _cursorSizeNwse : _cursorSizeAll;
                            if (cursor != IntPtr.Zero) Native.SetCursor(cursor);
                        }

                        return new IntPtr(1);
                    }

                    return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
                case Native.WmLButtonDown:
                    BeginInteraction(lParam);
                    return IntPtr.Zero;
                case Native.WmMouseMove:
                    UpdateInteraction();
                    return IntPtr.Zero;
                case Native.WmLButtonUp:
                    EndInteraction(true);
                    return IntPtr.Zero;
                case Native.WmCaptureChanged:
                    EndInteraction(false);
                    return IntPtr.Zero;
                case Native.WmMouseWheel:
                    AdjustFontByWheel(wParam);
                    return IntPtr.Zero;
                case Native.WmPaint:
                    if (_mode != ModeUlw)
                    {
                        Native.PAINTSTRUCT ps = new Native.PAINTSTRUCT();
                        IntPtr paintDc = Native.BeginPaint(hWnd, ref ps);
                        if (paintDc != IntPtr.Zero && _paintDc != IntPtr.Zero)
                        {
                            Native.BitBlt(paintDc, 0, 0, _width, _height, _paintDc, 0, 0, Native.SrcCopy);
                        }

                        if (paintDc != IntPtr.Zero) Native.EndPaint(hWnd, ref ps);
                        return IntPtr.Zero;
                    }

                    return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
                case Native.WmDpiChanged:
                    {
                        int newDpi = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                        if (newDpi >= 96 && newDpi != _dpi)
                        {
                            _dpi = newDpi;
                            InvalidateLayout("dpi=" + newDpi);
                        }

                        return IntPtr.Zero;
                    }
                case Native.WmDisplayChange:
                    InvalidateLayout("display change");
                    return IntPtr.Zero;
                case Native.WmTimer:
                    OnTimer();
                    return IntPtr.Zero;
                case Native.WmDestroy:
                    Native.PostQuitMessage(0);
                    return IntPtr.Zero;
                default:
                    return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
            }
        }

        private void InvalidateLayout(string reason)
        {
            _layoutKey = string.Empty;
            _rasterCache.Clear();
            _chromeDirty = true;
            _forceRender = true;
            Log("layout invalidated: " + reason);
        }

        // ====================================================================================
        // Timer: pull state from the app, update layout and repaint
        // ====================================================================================

        private void OnTimer()
        {
            if (_closing) return;

            long now = NowMs;
            WriteFeedbackHeartbeat(false);

            if (!ReadState()) return;

            if (_cmd == 1)
            {
                Log("exit requested by app");
                Native.KillTimer(_hwnd, new UIntPtr(1));
                Native.DestroyWindow(_hwnd);
                return;
            }

            if (_appHeartbeat != _lastAppHbValue)
            {
                _lastAppHbValue = _appHeartbeat;
                _lastAppHbMs = now;
            }
            else if (now - _lastAppHbMs > 6000)
            {
                // The app writes a heartbeat while it runs; a silent channel means the player
                // is gone and the overlay would otherwise stay on screen forever.
                Log("app heartbeat lost; exiting");
                Native.KillTimer(_hwnd, new UIntPtr(1));
                Native.DestroyWindow(_hwnd);
                return;
            }

            // Clear optimistic local values once the app reflected them (or after a timeout).
            if (_pendingFontLogical.HasValue)
            {
                if (_fontLogical == _pendingFontLogical.Value || now - _pendingFontAtMs > 1600)
                {
                    _pendingFontLogical = null;
                }
            }

            if (_stickyPosition)
            {
                if ((_positionMode == 3 && _customX == _stickyX && _customY == _stickyY) || now - _stickyAtMs > 1600)
                {
                    _stickyPosition = false;
                }
            }

            if (_visible == 0)
            {
                if (_shown)
                {
                    Native.ShowWindow(_hwnd, Native.SwHide);
                    _shown = false;
                    _forceRender = true;
                }

                return;
            }

            ApplyLockedState();
            UpdateLayoutAndPosition();
            RenderIfNeeded();
            if (!_shown)
            {
                ShowOverlay();
            }
            else if ((_tickCount & 63) == 0)
            {
                Native.SetWindowPos(_hwnd, Native.HwndTopmost, 0, 0, 0, 0,
                    Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate);
            }

            _tickCount++;
        }

        private void ApplyLockedState()
        {
            int wantEx = (Native.ExLayered | Native.ExToolWindow | Native.ExTopmost | Native.ExNoActivate)
                         | (_locked != 0 ? Native.ExTransparent : 0);
            bool chromeVisible = _locked == 0;
            if (wantEx != _appliedExStyle)
            {
                Native.SetWindowLongPtrW(_hwnd, Native.GwlExStyle, new IntPtr(wantEx));
                _appliedExStyle = wantEx;
                Native.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoZOrder | Native.SwpNoActivate | Native.SwpFrameChanged);
                _forceRender = true;
            }

            if (chromeVisible != _chromeVisible || _chromeDirty)
            {
                _chromeVisible = chromeVisible;
                BuildChromeOverlay();
                _forceRender = true;
            }
        }

        private void UpdateLayoutAndPosition()
        {
            int fontLogical = EffectiveFontLogical();
            int fontPx = Scale(fontLogical);
            int transPx = TranslationPx(fontPx);
            int width = ComputeWidth();

            string key = width + "|" + fontPx + "|" + _showTranslation + "|" + (_showTranslation != 0 ? _transText : string.Empty) + "|" + _mainText;
            if (key != _layoutKey)
            {
                _layoutKey = key;
                int height = ComputeRequiredHeight(width, fontPx, transPx);
                if (height != _height || width != _width)
                {
                    ApplySize(width, height);
                }
            }
            else if (width != _width)
            {
                ApplySize(width, ComputeRequiredHeight(width, fontPx, transPx));
            }

            int x;
            int y;
            ComputePosition(_width, _height, out x, out y);
            if (x != _winX || y != _winY)
            {
                _winX = x;
                _winY = y;
                Native.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0,
                    Native.SwpNoSize | Native.SwpNoZOrder | Native.SwpNoActivate);
            }
        }

        private int EffectiveFontLogical()
        {
            int value = _liveFontLogical.HasValue
                ? _liveFontLogical.Value
                : (_pendingFontLogical.HasValue ? _pendingFontLogical.Value : _fontLogical);
            return ClampInt(value, 20, 56);
        }

        private void ApplySize(int width, int height)
        {
            _width = width;
            _height = height;
            _pixels = new byte[width * height * 4];
            _maskBuffer = new byte[width * height * 4];
            _chromePixels = new byte[width * height * 4];
            ResizeSurface(ref _paintBitmap, ref _paintBits, ref _paintOldBitmap, _paintDc, width, height);
            ResizeSurface(ref _maskBitmap, ref _maskBits, ref _maskOldBitmap, _maskDc, width, height);
            _rasterCache.Clear();
            BuildChromeOverlay();
            _forceRender = true;
        }

        private void ShowOverlay()
        {
            EnsureLayeredContent();
            Native.ShowWindow(_hwnd, Native.SwShowNoActivate);
            Native.SetWindowPos(_hwnd, Native.HwndTopmost, 0, 0, 0, 0,
                Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate);
            _shown = true;
            EnsureLayeredContent();
            if (!Native.IsWindowVisible(_hwnd))
            {
                Native.ShowWindow(_hwnd, Native.SwShow);
                Native.SetWindowPos(_hwnd, Native.HwndTopmost, 0, 0, 0, 0,
                    Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate);
            }

            Log("shown rect=(" + _winX + "," + _winY + " " + _width + "x" + _height + ") mode=" + ModeName() + " dpi=" + _dpi);
            WriteFeedbackHeartbeat(true);
        }

        private void EnsureLayeredContent()
        {
            Commit();
        }

        private string ModeName()
        {
            return _mode == ModeUlw ? "ulw" : (_mode == ModeColorKey ? "colorkey" : "solid");
        }

        // ====================================================================================
        // Layout math
        // ====================================================================================

        private int Scale(int px)
        {
            int value = px * _dpi / 96;
            return value < 1 ? 1 : value;
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static double ClampDouble(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static int RowHeight(int fontPx)
        {
            return (int)(fontPx * 1.35) + 6;
        }

        private int TranslationPx(int fontPx)
        {
            int a = (int)Math.Round(16.0 * _dpi / 96.0);
            int b = (int)Math.Round(fontPx * 0.62);
            return Math.Max(a, b);
        }

        private int TextWidth(int width)
        {
            return Math.Max(120, width - Scale(80));
        }

        private int ComputeWidth()
        {
            Native.RECT work = GetPrimaryWorkArea();
            int workWidth = work.Right - work.Left;
            int width = Math.Min(workWidth - 40, Scale(1200));
            if (width < 360) width = Math.Max(360, workWidth - 20);
            return Math.Max(120, width);
        }

        private int ComputeRequiredHeight(int width, int fontPx, int translationPx)
        {
            int textWidth = TextWidth(width);
            string mainText = _mainText ?? string.Empty;
            int mainRows = Math.Max(1, WrapText(mainText, textWidth, fontPx, 600, 4).Count);
            int height = mainRows * RowHeight(fontPx);
            if (_showTranslation != 0 && !string.IsNullOrWhiteSpace(_transText))
            {
                int translationRows = Math.Max(1, WrapText(_transText, textWidth, translationPx, 400, 6).Count);
                height += Scale(8) + translationRows * RowHeight(translationPx);
            }

            height += Scale(40);
            return Math.Max(Scale(64), height);
        }

        private Native.RECT GetPrimaryWorkArea()
        {
            Native.RECT work;
            if (Native.SystemParametersInfoW(Native.SpiGetWorkArea, 0, out work, 0) &&
                work.Right - work.Left >= 320 && work.Bottom - work.Top >= 200)
            {
                return work;
            }

            int screenWidth = Native.GetSystemMetrics(0);
            int screenHeight = Native.GetSystemMetrics(1);
            if (screenWidth <= 0) screenWidth = 1920;
            if (screenHeight <= 0) screenHeight = 1080;
            Native.RECT fallback = new Native.RECT();
            fallback.Left = 0;
            fallback.Top = 0;
            fallback.Right = screenWidth;
            fallback.Bottom = Math.Max(200, screenHeight - Scale(56));
            return fallback;
        }

        private void ComputePosition(int width, int height, out int x, out int y)
        {
            Native.RECT work = GetPrimaryWorkArea();
            int minX = work.Left;
            int maxX = Math.Max(work.Left, work.Right - width);
            int minY = work.Top;
            int maxY = Math.Max(work.Top, work.Bottom - height);

            if (_manualActive)
            {
                x = ClampInt(_manualX, minX, maxX);
                y = ClampInt(_manualY, minY, maxY);
                return;
            }

            if (_stickyPosition)
            {
                x = ClampInt(_stickyX, minX, maxX);
                y = ClampInt(_stickyY, minY, maxY);
                return;
            }

            int mode = _positionMode;
            if (mode == 3 && _customX >= 0 && _customY >= 0)
            {
                x = ClampInt(_customX, minX, maxX);
                y = ClampInt(_customY, minY, maxY);
                return;
            }

            x = work.Left + ((work.Right - work.Left) - width) / 2;
            int workHeight = work.Bottom - work.Top;
            if (mode == 1) y = work.Top + Scale(24);
            else if (mode == 2) y = work.Top + (workHeight - height) / 2;
            else y = work.Bottom - height - Scale(42);

            x = ClampInt(x, minX, maxX);
            y = ClampInt(y, minY, maxY);
        }

        // ====================================================================================
        // Painting
        // ====================================================================================

        private void CreateSurface(IntPtr dc, int width, int height, out IntPtr bitmap, out IntPtr bits, out IntPtr oldBitmap)
        {
            bits = IntPtr.Zero;
            byte[] bmi = new byte[40];
            WriteInt32(bmi, 0, 40);
            WriteInt32(bmi, 4, width);
            WriteInt32(bmi, 8, -height); // top-down
            bmi[12] = 1;
            bmi[13] = 0;
            bmi[14] = 32;
            bmi[15] = 0;
            bitmap = Native.CreateDIBSection(dc, bmi, Native.DibRgbColors, out bits, IntPtr.Zero, 0);
            oldBitmap = bitmap != IntPtr.Zero ? Native.SelectObject(dc, bitmap) : IntPtr.Zero;
        }

        private static void WriteInt32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private void ResizeSurface(ref IntPtr bitmap, ref IntPtr bits, ref IntPtr oldBitmap, IntPtr dc, int width, int height)
        {
            if (oldBitmap != IntPtr.Zero) Native.SelectObject(dc, oldBitmap);
            if (bitmap != IntPtr.Zero) Native.DeleteObject(bitmap);
            CreateSurface(dc, width, height, out bitmap, out bits, out oldBitmap);
            if (bits == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                Log("surface allocation failed " + width + "x" + height + " err=" + Native.GetLastError());
            }
        }

        private void RenderIfNeeded()
        {
            int progressBits = BitConverter.ToInt32(BitConverter.GetBytes(_progress), 0);
            int alphaBits = BitConverter.ToInt32(BitConverter.GetBytes(_drawAlpha), 0);
            int fontPx = Scale(EffectiveFontLogical());
            bool need = _forceRender
                        || progressBits != _lastProgressBits
                        || alphaBits != _lastAlphaBits
                        || _slideLogical != _lastSlide
                        || _settled != _lastSettled
                        || !string.Equals(_mainText, _lastMain, StringComparison.Ordinal)
                        || !string.Equals(_transText, _lastTrans, StringComparison.Ordinal)
                        || fontPx != _lastFontPx
                        || _showTranslation != _lastShowTrans
                        || _bgOpacity != _lastBgOpacity
                        || _opacity != _lastOpacity
                        || _locked != _lastLocked
                        || _mode != _lastMode;
            if (!need) return;

            _forceRender = false;
            _lastProgressBits = progressBits;
            _lastAlphaBits = alphaBits;
            _lastSlide = _slideLogical;
            _lastSettled = _settled;
            _lastMain = _mainText;
            _lastTrans = _transText;
            _lastFontPx = fontPx;
            _lastShowTrans = _showTranslation;
            _lastBgOpacity = _bgOpacity;
            _lastOpacity = _opacity;
            _lastLocked = _locked;
            _lastMode = _mode;

            RenderFrame();
        }

        private void RenderFrame()
        {
            try
            {
                RenderFrameCore();
            }
            catch (Exception ex)
            {
                _drawAlphaActive = 1;
                if (!_renderErrorLogged)
                {
                    _renderErrorLogged = true;
                    Log("render error: " + ex);
                }
            }
        }

        private void RenderFrameCore()
        {
            if (_pixels.Length != _width * _height * 4) return;

            int fontPx = Scale(EffectiveFontLogical());
            int transPx = TranslationPx(fontPx);
            Array.Clear(_pixels, 0, _pixels.Length);

            bool showTranslation = _showTranslation != 0;
            int maxTextWidth = TextWidth(_width);
            int radius = Scale(18);
            bool opaqueCanvas = _mode == ModeColorKey;

            DrawBackgroundPill(radius, _bgOpacity, opaqueCanvas);

            double alpha = ClampDouble(_drawAlpha, 0, 1);
            _drawAlphaActive = alpha;
            int slidePx = (int)((long)_slideLogical * _dpi / 96);

            LineRaster main = GetLineRaster(_mainText ?? string.Empty, fontPx, 600, maxTextWidth, 4);
            LineRaster translation = showTranslation && !string.IsNullOrWhiteSpace(_transText)
                ? GetLineRaster(_transText, transPx, 400, maxTextWidth, 6)
                : null;

            int mainHeight = TotalHeight(main);
            int translationHeight = translation == null ? 0 : TotalHeight(translation);
            int gap = translation == null ? 0 : Scale(8);
            int totalContentHeight = mainHeight + gap + translationHeight;
            int top = Math.Max(Scale(8), (_height - totalContentHeight) / 2) + slidePx;
            int contentWidth = Math.Max(main.MaxRowWidth, translation == null ? 0 : translation.MaxRowWidth);
            int left = (_width - contentWidth) / 2;
            bool settled = _settled != 0;

            DrawRaster(main, left + 1, top + 2, _progress, true, false, settled);
            DrawRaster(main, left, top, _progress, false, false, settled);
            if (translation != null)
            {
                int translationTop = top + mainHeight + gap;
                DrawRaster(translation, left, translationTop, 1, true, true, false);
                DrawRaster(translation, left, translationTop, 1, false, true, false);
            }

            _drawAlphaActive = 1;
            CompositeChrome();
            Commit();
        }

        private void DrawRaster(LineRaster raster, int originX, int originY, double progress, bool shadow, bool translation, bool settled)
        {
            double fillTarget = progress * raster.TotalWidth;
            double consumed = 0;
            double drawAlpha = _drawAlphaActive;
            bool opaquePaint = _mode == ModeColorKey;
            int y = originY;

            for (int r = 0; r < raster.Rows.Count; r++)
            {
                RowRaster row = raster.Rows[r];
                double rowFill = ClampDouble((fillTarget - consumed) / Math.Max(row.TotalWidth, 1), 0, 1) * row.TotalWidth;
                consumed += row.TotalWidth;

                int rowX = originX + (raster.MaxRowWidth - row.TotalWidth) / 2;
                for (int ry = 0; ry < row.Height; ry++)
                {
                    int dy = y + ry;
                    if (dy < 0 || dy >= _height) continue;
                    int dstRow = dy * _width;
                    int maskRow = ry * row.Width;
                    if (maskRow < 0 || maskRow + row.Width > row.Mask.Length) continue;

                    for (int rx = 0; rx < row.Width; rx++)
                    {
                        int dx = rowX + rx;
                        if (dx < 0 || dx >= _width) continue;
                        byte mask = row.Mask[maskRow + rx];
                        if (mask == 0) continue;

                        int idx = (dstRow + dx) * 4;
                        if (idx < 0 || idx + 3 >= _pixels.Length) continue;
                        if (shadow)
                        {
                            // A color-keyed window discards black, so the shadow would vanish anyway.
                            if (opaquePaint) continue;
                            int shadowAlpha = (int)(mask * 0.42 * drawAlpha);
                            if (shadowAlpha <= 0) continue;
                            Blend(_pixels, idx, 0, 0, 0, (byte)Math.Min(255, shadowAlpha));
                            continue;
                        }

                        int alpha;
                        byte cr, cg, cb;
                        if (translation)
                        {
                            alpha = (int)(mask * (opaquePaint ? 1.0 : 0.94) * drawAlpha);
                            cr = 0xFF; cg = 0xF0; cb = 0xD8;
                        }
                        else if (rx <= rowFill)
                        {
                            alpha = (int)(mask * drawAlpha);
                            double tt = row.TotalWidth > 0 ? rx / (double)row.TotalWidth : 0;
                            cr = (byte)(0x6F + (0xB1 - 0x6F) * tt);
                            cg = (byte)(0xE0 + (0x93 - 0xE0) * tt);
                            cb = 0xFF;
                            double edge = rowFill - rx;
                            if (!settled && edge >= 0 && edge < 16)
                            {
                                double glow = (1 - edge / 16) * 0.55;
                                cr = (byte)(cr + (0xFF - cr) * glow);
                                cg = (byte)(cg + (0xFF - cg) * glow);
                                cb = (byte)(cb + (0xFF - cb) * glow);
                            }
                        }
                        else
                        {
                            alpha = (int)(mask * (opaquePaint ? 1.0 : 0.90) * drawAlpha);
                            cr = 0xF4; cg = 0xF4; cb = 0xFA;
                        }

                        if (alpha <= 0) continue;
                        if (alpha > 255) alpha = 255;
                        Blend(_pixels, idx,
                            (byte)(cr * alpha / 255),
                            (byte)(cg * alpha / 255),
                            (byte)(cb * alpha / 255),
                            (byte)alpha);
                    }
                }

                y += row.Height;
            }
        }

        private void DrawBackgroundPill(int radius, int opacityPercent, bool opaqueCanvas)
        {
            if (opacityPercent <= 0) return;
            byte maxAlpha = (byte)ClampDouble(opacityPercent * 2.55 * 0.85, 0, 210);
            int left = Scale(20), right = _width - Scale(20), top = Scale(8), bottom = _height - Scale(8);
            if (right <= left || bottom <= top) return;

            for (int y = top; y < bottom; y++)
            {
                int dy = y < top + radius ? top + radius - y : (y >= bottom - radius ? y - (bottom - radius - 1) : 0);
                int row = y * _width;
                for (int x = left; x < right; x++)
                {
                    int dx = x < left + radius ? left + radius - x : (x >= right - radius ? x - (right - radius - 1) : 0);
                    if (dx * dx + dy * dy > radius * radius) continue;

                    int idx = (row + x) * 4;
                    bool border = x < left + 2 || x >= right - 2 || y < top + 2 || y >= bottom - 2;
                    if (opaqueCanvas)
                    {
                        // A color-keyed window has no per-pixel alpha: draw the pill as a plain
                        // opaque dark fill (never pure black, which is the transparency key).
                        if (border)
                        {
                            _pixels[idx] = 0x86;
                            _pixels[idx + 1] = 0x6A;
                            _pixels[idx + 2] = 0x46;
                        }
                        else
                        {
                            _pixels[idx] = 0x22;
                            _pixels[idx + 1] = 0x14;
                            _pixels[idx + 2] = 0x0E;
                        }

                        _pixels[idx + 3] = 255;
                        continue;
                    }

                    byte pillAlpha = (byte)(maxAlpha * (0.85 + 0.15 * (1 - (y - top) / (double)(bottom - top))));
                    if (border)
                    {
                        double t = (x - left) / (double)(right - left);
                        byte br = 0xFF;
                        byte bg = (byte)(0xD8 + (0x8B - 0xD8) * t);
                        byte bb = 0x5F;
                        byte ba = (byte)(pillAlpha * 0.45 + 24);
                        Blend(_pixels, idx, (byte)(br * ba / 255), (byte)(bg * ba / 255), (byte)(bb * ba / 255), ba);
                    }
                    else
                    {
                        Blend(_pixels, idx, 0, 0, 0, pillAlpha);
                    }
                }
            }
        }

        private void BuildChromeOverlay()
        {
            if (_width <= 0 || _height <= 0 || _chromePixels.Length != _width * _height * 4) return;
            Array.Clear(_chromePixels, 0, _chromePixels.Length);
            _chromeDirty = false;
            if (_locked != 0) return;

            int radius = Math.Min(Scale(14), Math.Min(_width, _height) / 2 - 2);
            double cx = (_width - 1) / 2.0;
            double cy = (_height - 1) / 2.0;
            double halfW = (_width - 1) / 2.0 - 2.0;
            double halfH = (_height - 1) / 2.0 - 2.0;
            if (halfW <= 0 || halfH <= 0) return;
            double innerW = Math.Max(0, halfW - radius);
            double innerH = Math.Max(0, halfH - radius);

            for (int y = 0; y < _height; y++)
            {
                double qy = Math.Abs(y - cy) - innerH;
                for (int x = 0; x < _width; x++)
                {
                    double qx = Math.Abs(x - cx) - innerW;
                    double ax = Math.Max(qx, 0);
                    double ay = Math.Max(qy, 0);
                    double dist = Math.Sqrt(ax * ax + ay * ay) + Math.Min(Math.Max(qx, qy), 0) - radius;
                    double ad = Math.Abs(dist);
                    if (ad > 1.3) continue;

                    double aa = 1.0 - ad / 1.3;
                    byte alpha = (byte)(ClampDouble(aa, 0, 1) * 150);
                    double t = x / (double)_width;
                    byte cr = (byte)(0x6F + (0xB1 - 0x6F) * t);
                    byte cg = (byte)(0xE0 + (0x93 - 0xE0) * t);
                    ChromePixel(x, y, cr, cg, 0xFF, alpha);
                }
            }

            int gripRight = _width - Scale(16);
            int gripBottom = _height - Scale(16);
            int gripSize = Scale(18);
            int step = Math.Max(4, Scale(6));
            for (int k = 0; k < 3; k++)
            {
                int len = gripSize - k * step;
                if (len <= 2) continue;
                for (int i = 0; i <= len; i++)
                {
                    int gx = gripRight - len + i;
                    int gy = gripBottom - i;
                    ChromePixel(gx, gy, 0xE6, 0xF6, 0xFF, 190);
                    ChromePixel(gx + 1, gy, 0xE6, 0xF6, 0xFF, 130);
                    ChromePixel(gx, gy + 1, 0xE6, 0xF6, 0xFF, 130);
                }
            }
        }

        private void ChromePixel(int x, int y, byte r, byte g, byte b, byte a)
        {
            if (x < 0 || y < 0 || x >= _width || y >= _height || a == 0) return;
            int idx = (y * _width + x) * 4;
            Blend(_chromePixels, idx, (byte)(r * a / 255), (byte)(g * a / 255), (byte)(b * a / 255), a);
        }

        private void CompositeChrome()
        {
            if (_chromePixels.Length != _pixels.Length) return;
            for (int i = 0; i < _pixels.Length; i += 4)
            {
                byte alpha = _chromePixels[i + 3];
                if (alpha == 0) continue;
                Blend(_pixels, i, _chromePixels[i + 2], _chromePixels[i + 1], _chromePixels[i], alpha);
            }
        }

        private static void Blend(byte[] dst, int i, byte premulR, byte premulG, byte premulB, byte alpha)
        {
            if (alpha <= 0) return;
            int inv = 255 - alpha;
            dst[i] = (byte)(premulB + (dst[i] * inv) / 255);
            dst[i + 1] = (byte)(premulG + (dst[i + 1] * inv) / 255);
            dst[i + 2] = (byte)(premulR + (dst[i + 2] * inv) / 255);
            dst[i + 3] = (byte)(alpha + (dst[i + 3] * inv) / 255);
        }

        private void Commit()
        {
            if (_hwnd == IntPtr.Zero || _paintBits == IntPtr.Zero || _width <= 0 || _height <= 0) return;
            if (_pixels.Length != _width * _height * 4) return;

            Marshal.Copy(_pixels, 0, _paintBits, _pixels.Length);

            if (_mode != ModeUlw)
            {
                PaintToWindow();
                return;
            }

            Native.POINT src = new Native.POINT();
            src.X = 0;
            src.Y = 0;
            Native.SIZE size = new Native.SIZE();
            size.cx = _width;
            size.cy = _height;
            byte overall = (byte)ClampDouble(_opacity * 2.55, 0, 255);
            Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
            blend.BlendOp = 0;
            blend.BlendFlags = 0;
            blend.SourceConstantAlpha = overall;
            blend.AlphaFormat = 1;

            bool updated = Native.UpdateLayeredWindow(_hwnd, IntPtr.Zero, IntPtr.Zero, ref size, _paintDc, ref src, 0, ref blend, Native.UlwAlpha);
            if (updated)
            {
                _ulwFailures = 0;
                return;
            }

            _ulwFailures++;
            int error = Marshal.GetLastWin32Error();
            if (_ulwFailures < 3)
            {
                _forceRender = true;
                return;
            }

            Log("UpdateLayeredWindow failed err=" + error + " -> colorkey fallback");
            _mode = ModeColorKey;
            _forceRender = true;
            _chromeDirty = true;
            PaintToWindow();
        }

        private void PaintToWindow()
        {
            if (_hwnd == IntPtr.Zero || _paintDc == IntPtr.Zero) return;
            if (_mode == ModeColorKey)
            {
                byte overall = (byte)ClampDouble(_opacity * 2.55, 0, 255);
                // Pure black is treated as transparent; the text keeps its own colour.
                Native.SetLayeredWindowAttributes(_hwnd, 0, overall, Native.LwaColorKey | Native.LwaAlpha);
            }

            Native.InvalidateRect(_hwnd, IntPtr.Zero, false);
            Native.UpdateWindow(_hwnd);
        }

        // ---- text rasterization ----

        private LineRaster GetLineRaster(string text, int fontPx, int weight, int maxWidth, int maxRows)
        {
            string key = fontPx + "|" + weight + "|" + maxRows + "|" + maxWidth + "|" + text;
            LineRaster cached;
            if (_rasterCache.TryGetValue(key, out cached)) return cached;

            if (_rasterCache.Count > 160) _rasterCache.Clear();

            int fontHeight = RowHeight(fontPx);
            IntPtr font = CreateFont(fontPx, weight);
            try
            {
                Native.SelectObject(_maskDc, font);
                Native.SetBkMode(_maskDc, Native.TransparentBkMode);
                Native.SetTextColor(_maskDc, 0x00FFFFFF);
                Native.SetTextAlign(_maskDc, Native.TaLeftTop);

                List<RowRaster> rows = new List<RowRaster>();
                List<string> lines = WrapTextCore(text, maxWidth, maxRows);
                for (int i = 0; i < lines.Count; i++)
                {
                    string lineText = lines[i];
                    int[] edges = MeasureTokenEdges(lineText);
                    int totalWidth = edges.Length > 0 ? edges[edges.Length - 1] : 0;
                    if (totalWidth <= 0) continue;

                    int maskWidth = Math.Min(totalWidth + 8, _width);
                    int maskHeight = Math.Min(fontHeight, _height);
                    if (maskWidth <= 0 || maskHeight <= 0) continue;

                    int clearLength = Math.Min(_maskBuffer.Length, _width * maskHeight * 4);
                    Array.Clear(_maskBuffer, 0, clearLength);
                    Marshal.Copy(_maskBuffer, 0, _maskBits, clearLength);
                    Native.TextOutW(_maskDc, 0, 0, lineText, lineText.Length);
                    Marshal.Copy(_maskBits, _maskBuffer, 0, clearLength);

                    byte[] mask = new byte[maskWidth * maskHeight];
                    for (int y = 0; y < maskHeight; y++)
                    {
                        int dstRow = y * maskWidth;
                        int srcRow = y * _width * 4;
                        for (int x = 0; x < maskWidth; x++)
                        {
                            mask[dstRow + x] = _maskBuffer[srcRow + x * 4 + 2];
                        }
                    }

                    RowRaster row = new RowRaster();
                    row.Mask = mask;
                    row.Width = maskWidth;
                    row.Height = maskHeight;
                    row.TokenEdges = edges;
                    row.TotalWidth = totalWidth;
                    rows.Add(row);
                }

                if (rows.Count == 0)
                {
                    RowRaster empty = new RowRaster();
                    empty.Mask = new byte[1];
                    empty.Width = 1;
                    empty.Height = fontHeight;
                    empty.TokenEdges = new int[] { 0 };
                    empty.TotalWidth = 0;
                    rows.Add(empty);
                }

                int sum = 0;
                int maxRowWidth = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    sum += rows[i].TotalWidth;
                    if (rows[i].TotalWidth > maxRowWidth) maxRowWidth = rows[i].TotalWidth;
                }

                LineRaster raster = new LineRaster();
                raster.Rows = rows;
                raster.TotalWidth = sum;
                raster.MaxRowWidth = maxRowWidth;
                _rasterCache[key] = raster;
                return raster;
            }
            finally
            {
                Native.SelectObject(_maskDc, _font);
                Native.DeleteObject(font);
            }
        }

        private static int TotalHeight(LineRaster raster)
        {
            int h = 0;
            for (int i = 0; i < raster.Rows.Count; i++) h += raster.Rows[i].Height;
            return h;
        }

        private List<string> WrapText(string text, int maxWidth, int fontPx, int weight, int maxRows)
        {
            if (string.IsNullOrWhiteSpace(text)) return new List<string>();
            IntPtr font = CreateFont(fontPx, weight);
            try
            {
                Native.SelectObject(_maskDc, font);
                return WrapTextCore(text, maxWidth, maxRows);
            }
            finally
            {
                Native.SelectObject(_maskDc, _font);
                Native.DeleteObject(font);
            }
        }

        private List<string> WrapTextCore(string text, int maxWidth, int maxRows)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            List<string> tokens = Tokenize(text);
            string current = string.Empty;
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i];
                string candidate = current + token;
                if (MeasureWidth(candidate) <= maxWidth || current.Length == 0)
                {
                    if (MeasureWidth(candidate) <= maxWidth)
                    {
                        current = candidate;
                        continue;
                    }

                    // Single token wider than the line: split by character.
                    string chunk = string.Empty;
                    for (int c = 0; c < token.Length; c++)
                    {
                        string next = chunk + token[c];
                        if (chunk.Length > 0 && MeasureWidth(next) > maxWidth)
                        {
                            if (current.Length > 0)
                            {
                                result.Add(current);
                                current = string.Empty;
                            }

                            result.Add(chunk);
                            chunk = token[c].ToString();
                        }
                        else
                        {
                            chunk = next;
                        }
                    }

                    current = chunk;
                    continue;
                }

                result.Add(current);
                current = token.TrimStart();
            }

            if (current.Length > 0) result.Add(current);

            if (result.Count > maxRows)
            {
                string last = result[maxRows - 1];
                while (last.Length > 1 && MeasureWidth(last + "\u2026") > maxWidth)
                {
                    last = last.Substring(0, last.Length - 1);
                }

                result.RemoveRange(maxRows, result.Count - maxRows);
                result[maxRows - 1] = last + "\u2026";
            }

            return result;
        }

        private int[] MeasureTokenEdges(string line)
        {
            List<string> tokens = Tokenize(line);
            int[] edges = new int[tokens.Count + 1];
            int chars = 0;
            for (int i = 0; i < tokens.Count; i++)
            {
                chars += tokens[i].Length;
                edges[i + 1] = MeasureWidth(line.Substring(0, chars));
            }

            return edges;
        }

        private int MeasureWidth(string text)
        {
            if (text.Length == 0) return 0;
            Native.SIZE size;
            return Native.GetTextExtentPoint32W(_maskDc, text, text.Length, out size) ? size.cx : 0;
        }

        private static List<string> Tokenize(string text)
        {
            List<string> tokens = new List<string>();
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    int start = i;
                    while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                    tokens.Add(text.Substring(start, i - start));
                }
                else if (c >= 0x2E80)
                {
                    tokens.Add(text[i].ToString());
                    i++;
                }
                else
                {
                    int start = i;
                    while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] < 0x2E80) i++;
                    while (i < text.Length && text[i] == ' ') i++;
                    tokens.Add(text.Substring(start, i - start));
                }
            }

            return tokens;
        }

        private IntPtr CreateFont(int fontPx, int weight)
        {
            Native.LOGFONTW lf = new Native.LOGFONTW();
            lf.lfHeight = -fontPx;
            lf.lfWeight = weight;
            lf.lfCharSet = Native.DefaultCharset;
            lf.lfOutPrecision = Native.OutTtPrecision;
            lf.lfClipPrecision = Native.ClipDefaultPrecision;
            lf.lfQuality = Native.AntiAliasedQuality;
            lf.lfFaceName = "Microsoft YaHei UI";
            return Native.CreateFontIndirectW(ref lf);
        }

        // ====================================================================================
        // Direct manipulation
        // ====================================================================================

        private bool IsResizeHit(int x, int y)
        {
            int grip = Scale(34);
            return x >= _width - grip && y >= _height - grip;
        }

        private void BeginInteraction(IntPtr lParam)
        {
            if (_locked != 0 || _hwnd == IntPtr.Zero) return;

            long lp = lParam.ToInt64();
            int clientX = (short)(lp & 0xFFFF);
            int clientY = (short)((lp >> 16) & 0xFFFF);
            Native.POINT pt;
            if (!Native.GetCursorPos(out pt)) return;

            if (IsResizeHit(clientX, clientY))
            {
                _mouseMode = MouseModeResize;
                _resizeStartFontLogical = EffectiveFontLogical();
                _resizeStartY = pt.Y;
                _liveFontLogical = _resizeStartFontLogical;
            }
            else
            {
                _mouseMode = MouseModeMove;
                _grabDx = pt.X - _winX;
                _grabDy = pt.Y - _winY;
            }

            _manualActive = true;
            _manualX = _winX;
            _manualY = _winY;
            Native.SetCapture(_hwnd);
        }

        private void UpdateInteraction()
        {
            if (_mouseMode == MouseModeNone || _hwnd == IntPtr.Zero) return;
            Native.POINT pt;
            if (!Native.GetCursorPos(out pt)) return;

            if (_mouseMode == MouseModeMove)
            {
                Native.RECT work = GetPrimaryWorkArea();
                int nx = ClampInt(pt.X - _grabDx, work.Left, Math.Max(work.Left, work.Right - _width));
                int ny = ClampInt(pt.Y - _grabDy, work.Top, Math.Max(work.Top, work.Bottom - _height));
                if (nx != _winX || ny != _winY)
                {
                    _manualX = nx;
                    _manualY = ny;
                    _winX = nx;
                    _winY = ny;
                    Native.SetWindowPos(_hwnd, IntPtr.Zero, nx, ny, 0, 0,
                        Native.SwpNoSize | Native.SwpNoZOrder | Native.SwpNoActivate);
                }
            }
            else if (_mouseMode == MouseModeResize)
            {
                int dy = pt.Y - _resizeStartY;
                int newFont = ClampInt(_resizeStartFontLogical + (int)Math.Round(dy / 4.0), 20, 56);
                if (!_liveFontLogical.HasValue || newFont != _liveFontLogical.Value)
                {
                    _liveFontLogical = newFont;
                    _rasterCache.Clear();
                    _layoutKey = string.Empty;
                    _forceRender = true;
                }
            }
        }

        private void EndInteraction(bool releaseCapture)
        {
            if (_mouseMode == MouseModeNone) return;

            _mouseMode = MouseModeNone;
            if (releaseCapture && _hwnd != IntPtr.Zero)
            {
                Native.ReleaseCapture();
            }

            if (_liveFontLogical.HasValue)
            {
                int newFont = _liveFontLogical.Value;
                _liveFontLogical = null;
                if (newFont != _fontLogical)
                {
                    _pendingFontLogical = newFont;
                    _pendingFontAtMs = NowMs;
                    WriteFeedbackFont(newFont);
                }
            }

            if (_manualActive)
            {
                _manualActive = false;
                _stickyPosition = true;
                _stickyX = _winX;
                _stickyY = _winY;
                _stickyAtMs = NowMs;
                WriteFeedbackPosition(_winX, _winY);
            }
        }

        private void AdjustFontByWheel(IntPtr wParam)
        {
            if (_locked != 0) return;
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta == 0) return;

            int current = EffectiveFontLogical();
            int font = ClampInt(current + (delta > 0 ? 1 : -1), 20, 56);
            if (font == current) return;
            _liveFontLogical = null;
            _pendingFontLogical = font;
            _pendingFontAtMs = NowMs;
            WriteFeedbackFont(font);
        }

        // ====================================================================================
        // Cleanup & logging
        // ====================================================================================

        private void Cleanup()
        {
            if (_closing) return;
            _closing = true;
            try
            {
                if (_paintDc != IntPtr.Zero)
                {
                    if (_paintOldBitmap != IntPtr.Zero) Native.SelectObject(_paintDc, _paintOldBitmap);
                    if (_paintBitmap != IntPtr.Zero) Native.DeleteObject(_paintBitmap);
                    Native.DeleteDC(_paintDc);
                }

                if (_maskDc != IntPtr.Zero)
                {
                    if (_maskOldBitmap != IntPtr.Zero) Native.SelectObject(_maskDc, _maskOldBitmap);
                    if (_maskBitmap != IntPtr.Zero) Native.DeleteObject(_maskBitmap);
                    Native.DeleteDC(_maskDc);
                }

                if (_font != IntPtr.Zero) Native.DeleteObject(_font);
                _paintDc = _paintBitmap = _paintBits = _paintOldBitmap = IntPtr.Zero;
                _maskDc = _maskBitmap = _maskBits = _maskOldBitmap = _font = IntPtr.Zero;
                if (_hwnd != IntPtr.Zero)
                {
                    Native.DestroyWindow(_hwnd);
                    _hwnd = IntPtr.Zero;
                }

                if (_acc != null)
                {
                    _acc.Dispose();
                    _acc = null;
                }

                if (_mmf != null)
                {
                    _mmf.Dispose();
                    _mmf = null;
                }

                if (_fileStream != null)
                {
                    _fileStream.Dispose();
                    _fileStream = null;
                }
            }
            catch
            {
                // Shutdown must never throw.
            }
        }

        private void Log(string message)
        {
            try
            {
                if (_logPath == null) _logPath = ResolveLogPath();
                FileInfo info = new FileInfo(_logPath);
                if (info.Exists && info.Length > 96 * 1024) info.Delete();
                string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message + Environment.NewLine;
                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
            catch
            {
                // Logging must never break the overlay.
            }
        }

        private static string ResolveLogPath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            try
            {
                StringBuilder sb = new StringBuilder(256);
                int len = sb.Capacity;
                int hr = Native.GetCurrentPackageFamilyName(ref len, sb);
                if (hr == 0 && sb.Length > 0)
                {
                    string dir = Path.Combine(Path.Combine(Path.Combine(local, "Packages"), sb.ToString()), "LocalState");
                    if (Directory.Exists(dir)) return Path.Combine(dir, "desktop_lyrics_host.log");
                }
            }
            catch
            {
                // Fall through to the plain local app data folder.
            }

            string fallback = Path.Combine(local, "GeekBox");
            try { Directory.CreateDirectory(fallback); } catch { }
            return Path.Combine(fallback, "desktop_lyrics_host.log");
        }
    }
}
