using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Screenbox.Core.Contexts;
using Screenbox.Core.Helpers;
using Screenbox.Core.Messages;
using Screenbox.Core.Models;
using Screenbox.Core.Playback;
using Windows.System;

namespace Screenbox.Services;

/// <summary>
/// Always-on-top, transparent desktop lyrics overlay.
/// Uses a Win32 layered window rendered from a GDI DIB section so it can float above any
/// application without a window border or background, and paints the active line with the same
/// left-to-right cyan/purple color sweep as the in-app lyrics view. When unlocked the window
/// accepts mouse input: drag anywhere to move, drag the bottom-right grip or use the wheel to
/// resize the text. When locked it becomes click-through again.
/// </summary>
public sealed unsafe class DesktopLyricsService : IDisposable
{
    private const string WindowClass = "GeekBoxDesktopLyrics";
    private const int ExLayered = 0x00080000;
    private const int ExTransparent = 0x00000020;
    private const int ExToolWindow = 0x00000080;
    private const int ExTopmost = 0x00000008;
    private const int ExNoActivate = 0x08000000;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int GwlExStyle = -20;
    private const int GwlStyle = -16;
    private const int SwpHide = 0;
    private const int SwpShow = 5;
    private const int SwpShowNoActivate = 4;
    private const int HwndTopmost = -1;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int UlwAlpha = 0x00000002;
    private const uint WmPaint = 0x000F;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmDpiChanged = 0x02E0;
    private const uint LwaColorKey = 0x00000001;
    private const uint LwaAlpha = 0x00000002;
    private const int SrcCopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const int GwHwndNext = 2;
    private const uint DwmwaCloaked = 14;
    private const uint DwmwaCloak = 13;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SmCMonitors = 80;
    private const int ProbeDelayMs = 450;
    private const int TransparentBkMode = 1;
    private const int TaLeftTop = 0;
    private const int FwNormal = 400;
    private const int FwSemiBold = 600;
    private const int DefaultCharset = 1;
    private const int OutTtPrecision = 4;
    private const int ClipDefaultPrecision = 0;
    private const int AntiAliasedQuality = 4;
    private const int DibRgbColors = 0;
    private const int IdcSizeAll = 32646;
    private const int IdcSizeNwse = 32642;
    private const int HtClient = 1;
    private const int HtTransparent = -1;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmSetCursor = 0x0020;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmMouseWheel = 0x020A;
    private const uint WmCaptureChanged = 0x0215;
    private const double SmoothTauMs = 55;
    private const double SmoothSnapMs = 500;
    private const double GapSettleDelayMs = 140;
    private const double LineTransitionMs = 280;
    private const int MouseModeNone = 0;
    private const int MouseModeMove = 1;
    private const int MouseModeResize = 2;
    private const uint SpiGetWorkArea = 0x0030;

    private static DesktopLyricsService? s_instance;

    private readonly PlayerSettingsContext _settings;
    private readonly PlayerContext _playerContext;
    private readonly DispatcherQueueTimer _timer;
    private readonly Dictionary<string, LineRaster> _rasterCache = new(StringComparer.Ordinal);

    private LyricsDocument? _document;
    private IntPtr _hwnd;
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
    private byte[] _pixels = [];
    private byte[] _maskBuffer = [];
    private byte[] _chromePixels = [];
    private int _width;
    private int _height;
    private int _windowX;
    private int _windowY;
    private int _dpi = 96;
    private bool _visible;
    private bool _dirty = true;
    private int _lastIndex = -2;
    private double _lastProgress = -1;
    private bool _lastSettled;
    private double _smoothMs;
    private bool _hasSmooth;
    private long _lastTickMs;
    private bool _disposed;
    private bool _windowFailed;
    private bool _updateFailedLogged;
    private bool _firstCommitLogged;
    private bool _colorKeyFallback;
    private int _ulwFailures;

    // Screen-visibility probe: after the overlay is shown, capture the desktop region it
    // occupies and compare with a baseline taken before showing. If the window never makes
    // it into the composited desktop (e.g. a system where ULW succeeds but the window is not
    // composited), automatically fall back to other rendering strategies.
    private static readonly System.Text.StringBuilder s_monitorInfo = new();
    private byte[]? _probeBase;
    private RECT _probeRect;
    private int _probeStage; // 0 idle, 2 verify scheduled
    private long _probeDueMs;
    private int _probeCount;
    private int _probeIn;
    private int _probeContent;
    private int _probeOut;
    private bool _probeHit;
    private string _probeDetail = string.Empty;
    private bool _probedOk;
    private bool _renderErrorLogged;
    private int _probeStableRetries;
    private bool _recreateTried;
    private int _autofixLevel; // 0 ulw, 1 colorkey, 2 opaque solid
    private bool _solidMode;
    private int _contentAlphas;
    private int _contentMaxAlpha;

    // Out-of-process overlay host (a full-trust Win32 process of this package). UWP windows
    // are cloaked by the shell on some Windows 11 builds; the host's window is not. When the
    // host is available all painting and mouse interaction happens there and this service
    // only streams the lyric frame through shared memory. When it cannot be started the
    // original in-process rendering path below is used as a fallback.
    private enum HelperState
    {
        Off,
        Starting,
        Active,
        Failed
    }

    private const int HelperStartupWaitMs = 2600;
    private DesktopLyricsBridge? _bridge;
    private HelperState _helperState = HelperState.Off;
    private long _helperLaunchMs;
    private bool _helperFailed;
    private int _lastFbFontSeq;
    private int _lastFbPosSeq;

    // Line-switch fade/slide transition.
    private long _lineSwitchMs;
    private bool _transitionActive;
    private double _drawAlpha = 1;
    private double _previewOpacity = 1;
    private int _tickCount;

    private static readonly LyricLine PlaceholderLine = new(TimeSpan.Zero, "桌面歌词已开启 · 等待歌词");

    // Direct manipulation state (when unlocked).
    private int _mouseMode;
    private int _grabDx;
    private int _grabDy;
    private int _resizeStartY;
    private int _resizeStartFont;
    private int? _liveFontSize;
    private bool _manualActive;
    private int _manualX;
    private int _manualY;

    public DesktopLyricsService(PlayerSettingsContext settings, PlayerContext playerContext)
    {
        _settings = settings;
        _playerContext = playerContext;
        s_instance = this;
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += OnTick;

        WeakReferenceMessenger.Default.Register<LyricsDocumentChangedMessage>(this, (_, message) =>
        {
            _document = message.Document;
            _lastIndex = -2;
            _lineSwitchMs = 0;
            _dirty = true;
            SyncVisibility();
        });

        WeakReferenceMessenger.Default.Register<SettingChangedMessage<PlayerSettingsContext, bool>>(this, (_, message) =>
        {
            if (message.PropertyName == nameof(PlayerSettingsContext.DesktopLyricsEnabled))
            {
                DiagLog.Write($"DesktopLyrics: enabled={message.NewValue} lines={_document?.Lines.Count ?? 0}");
                SyncVisibility();
            }
            else if (message.PropertyName == nameof(PlayerSettingsContext.ShowLyricsTranslation))
            {
                _dirty = true;
                Reposition();
            }
            else if (message.PropertyName == nameof(PlayerSettingsContext.DesktopLyricsLocked))
            {
                ApplyLockStyle();
            }
        });

        WeakReferenceMessenger.Default.Register<SettingChangedMessage<PlayerSettingsContext, int>>(this, (_, message) =>
        {
            switch (message.PropertyName)
            {
                case nameof(PlayerSettingsContext.DesktopLyricsFontSize):
                    _rasterCache.Clear();
                    _dirty = true;
                    Reposition();
                    break;
                case nameof(PlayerSettingsContext.DesktopLyricsPosition):
                    _dirty = true;
                    Reposition();
                    break;
                case nameof(PlayerSettingsContext.DesktopLyricsCustomX):
                case nameof(PlayerSettingsContext.DesktopLyricsCustomY):
                    if (_settings.DesktopLyricsPosition == 3 && !_manualActive)
                    {
                        Reposition();
                    }
                    break;
                case nameof(PlayerSettingsContext.DesktopLyricsBackgroundOpacity):
                    _dirty = true;
                    break;
                case nameof(PlayerSettingsContext.DesktopLyricsOpacity):
                    Commit();
                    break;
                case nameof(PlayerSettingsContext.LyricsOffsetMs):
                    _dirty = true;
                    break;
            }
        });

        // Reuse the rendering mode that actually showed up on screen during a previous run,
        // so a machine that needs the fallback path does not wait through the probes again.
        int savedMode = _settings.DesktopLyricsRenderMode;
        if (savedMode >= 2)
        {
            _solidMode = true;
            _autofixLevel = 2;
        }
        else if (savedMode == 1)
        {
            _colorKeyFallback = true;
            _autofixLevel = 1;
        }

        SyncVisibility();
    }

    /// <summary>
    /// Forgets the auto-detected rendering mode and re-runs the visibility probe, used by the
    /// "re-detect" button in the settings page.
    /// </summary>
    public void ResetRenderMode()
    {
        if (_helperState == HelperState.Active)
        {
            // The out-of-process host always paints with UpdateLayeredWindow from a normal
            // desktop process; there is no rendering-mode probe to repeat there.
            DiagLog.Write("DesktopLyrics: reset render mode requested (overlay host active)");
            return;
        }

        _helperFailed = false;
        if (_helperState == HelperState.Failed)
        {
            _helperState = HelperState.Off;
        }

        _settings.DesktopLyricsRenderMode = 0;
        _solidMode = false;
        _colorKeyFallback = false;
        _autofixLevel = 0;
        _probedOk = false;
        _recreateTried = false;
        _probeCount = 0;
        _probeHit = false;
        _probeBase = null;
        _probeStage = 0;
        _probeStableRetries = 0;
        _windowFailed = false;
        if (_hwnd != IntPtr.Zero)
        {
            CleanupNative();
        }

        _width = 0;
        _height = 0;
        _pixels = [];
        _maskBuffer = [];
        _chromePixels = [];
        _rasterCache.Clear();
        _lastIndex = -2;
        _hasSmooth = false;
        _lastTickMs = 0;
        if (_settings.DesktopLyricsEnabled)
        {
            SyncVisibility();
        }
    }

    private void SyncVisibility()
    {
        if (_disposed) return;
        if (!_settings.DesktopLyricsEnabled)
        {
            if (_helperState == HelperState.Active)
            {
                WriteHelperHidden();
            }

            Hide();
            _probeStage = 0;
            _probeBase = null;
            _timer.Stop();
            return;
        }

        if (_helperState == HelperState.Off && !_helperFailed)
        {
            RequestHelperLaunch();
        }

        if (_helperState == HelperState.Starting || _helperState == HelperState.Active)
        {
            // The overlay host owns the window: just stream frames to it. Reset the timeline
            // state so the first line fades in cleanly when lyrics are (re)enabled.
            _lastIndex = -2;
            _lineSwitchMs = 0;
            _hasSmooth = false;
            _lastTickMs = 0;
            _transitionActive = false;
            _dirty = true;
            RenderCurrent(force: true);
            _timer.Start();
            return;
        }

        // The overlay must be visible as soon as it is switched on: even when no lyrics
        // document has been loaded yet it shows a hint line, so there is immediate feedback.
        if (!EnsureWindow())
        {
            Hide();
            _timer.Stop();
            return;
        }

        Reposition();
        _dirty = true;
        _lastIndex = -2;
        RenderCurrent(force: true);
        Show();
        _timer.Start();
    }

    private void RequestHelperLaunch()
    {
        if (_bridge is null)
        {
            DesktopLyricsBridge bridge = new();
            if (!bridge.Open())
            {
                bridge.Dispose();
                _helperFailed = true;
                DiagLog.Write("DesktopLyrics: shared state unavailable, using in-process overlay");
                return;
            }

            _bridge = bridge;
        }

        _helperFailed = false;
        _helperState = HelperState.Starting;
        _helperLaunchMs = Environment.TickCount64;
        _bridge.ResetLiveness();
        DiagLog.Write("DesktopLyrics: requesting full-trust overlay host");
        _bridge.LaunchHost();
    }

    private void PollHelper()
    {
        DesktopLyricsBridge bridge = _bridge!;
        bridge.Poll();
        bool alive = bridge.HelperAlive;
        long now = Environment.TickCount64;

        if (alive)
        {
            if (_helperState != HelperState.Active)
            {
                _helperState = HelperState.Active;
                _helperFailed = false;
                OnHelperActivated();
            }

            ApplyHelperFeedback();
            return;
        }

        if (_helperState == HelperState.Active)
        {
            // The host exited (for example after the app stopped writing while lyrics were
            // disabled). Fall back to the start sequence on the next tick if still needed.
            _helperState = HelperState.Off;
            DiagLog.Write("DesktopLyrics: overlay host heartbeat lost");
            return;
        }

        if (_helperState == HelperState.Starting && now - _helperLaunchMs > HelperStartupWaitMs)
        {
            _helperState = HelperState.Failed;
            _helperFailed = true;
            DiagLog.Write($"DesktopLyrics: overlay host did not start in {HelperStartupWaitMs}ms, using in-process overlay");
            SyncVisibility();
        }
    }

    private void OnHelperActivated()
    {
        DiagLog.Write($"DesktopLyrics: overlay host active pid={_bridge!.HelperPid} hwnd=0x{_bridge.HelperHwnd:X} mode={HelperModeName()} dpi={_bridge.HelperDpi}");

        // A host may have been slow to start while the in-process overlay was already shown:
        // hand the job over completely so the overlay never appears twice.
        if (_hwnd != IntPtr.Zero)
        {
            CleanupNative();
            _width = 0;
            _height = 0;
            _pixels = [];
            _maskBuffer = [];
            _chromePixels = [];
            _rasterCache.Clear();
        }

        _visible = false;
        _probeStage = 0;
        _probeBase = null;
        _lastIndex = -2;
        _lineSwitchMs = 0;
        _hasSmooth = false;
        _lastTickMs = 0;
        _transitionActive = false;
        _dirty = true;

        // Feedback counters restart with the new host process; sync without applying stale values.
        _lastFbFontSeq = _bridge.FbFontSeq;
        _lastFbPosSeq = _bridge.FbPosSeq;
    }

    private string HelperModeName()
    {
        return _bridge is null ? "n/a" : (_bridge.HelperMode == 0 ? "ulw" : (_bridge.HelperMode == 1 ? "colorkey" : "solid"));
    }

    private void ApplyHelperFeedback()
    {
        DesktopLyricsBridge bridge = _bridge!;

        if (bridge.FbFontSeq != _lastFbFontSeq)
        {
            _lastFbFontSeq = bridge.FbFontSeq;
            int font = Math.Clamp(bridge.FbFontLogical, 20, 56);
            if (font >= 20 && font <= 56 && font != _settings.DesktopLyricsFontSize)
            {
                DiagLog.Write($"DesktopLyrics: host changed font size to {font}");
                _settings.DesktopLyricsFontSize = font;
            }
        }

        if (bridge.FbPosSeq != _lastFbPosSeq)
        {
            _lastFbPosSeq = bridge.FbPosSeq;
            int x = bridge.FbCustomX;
            int y = bridge.FbCustomY;
            if (x > -32000 && x < 32000 && y > -32000 && y < 32000 &&
                (_settings.DesktopLyricsPosition != 3 || _settings.DesktopLyricsCustomX != x || _settings.DesktopLyricsCustomY != y))
            {
                DiagLog.Write($"DesktopLyrics: host moved overlay to ({x},{y})");
                _settings.DesktopLyricsCustomX = x;
                _settings.DesktopLyricsCustomY = y;
                _settings.DesktopLyricsPosition = 3;
            }
        }
    }

    private void WriteHelperHidden()
    {
        _bridge?.WriteFrame(false, CurrentFontSize(), _settings.DesktopLyricsLocked,
            _settings.DesktopLyricsOpacity, _settings.DesktopLyricsBackgroundOpacity, _settings.ShowLyricsTranslation,
            _settings.DesktopLyricsPosition, _settings.DesktopLyricsCustomX, _settings.DesktopLyricsCustomY,
            string.Empty, string.Empty, 0, 0, 0, true);
    }

    private void WriteHelperFrame(LyricLine line, double progress, bool settled, double drawAlpha, int slideLogical)
    {
        DesktopLyricsBridge? bridge = _bridge;
        if (bridge is null) return;

        string main = line.Text ?? string.Empty;
        string trans = line.HasTranslation ? (line.Translation ?? string.Empty) : string.Empty;
        bridge.WriteFrame(true, CurrentFontSize(), _settings.DesktopLyricsLocked,
            _settings.DesktopLyricsOpacity, _settings.DesktopLyricsBackgroundOpacity, _settings.ShowLyricsTranslation,
            _settings.DesktopLyricsPosition, _settings.DesktopLyricsCustomX, _settings.DesktopLyricsCustomY,
            main, trans, progress, drawAlpha, slideLogical, settled);
    }

    /// <summary>
    /// Timeline evaluation for the out-of-process host: computes the same current line,
    /// sweep progress, instrumental-gap settle state and line-switch fade/slide as the
    /// in-process renderer, then streams the frame to the host.
    /// </summary>
    private void RenderForHelper()
    {
        if (_document is null || _document.Lines.Count == 0)
        {
            _lastIndex = -3;
            _lastProgress = -1;
            _lastSettled = true;
            _transitionActive = false;
            _lineSwitchMs = 0;
            WriteHelperFrame(PlaceholderLine, 0, true, 0.72, 0);
            return;
        }

        IMediaPlayer? player = _playerContext.MediaPlayer;
        TimeSpan raw = player?.Position ?? TimeSpan.Zero;
        int offsetMs = _settings.LyricsOffsetMs;
        if (offsetMs != 0)
        {
            raw += TimeSpan.FromMilliseconds(offsetMs);
            if (raw < TimeSpan.Zero) raw = TimeSpan.Zero;
        }

        long now = Environment.TickCount64;
        double dt = _lastTickMs == 0 ? 16 : Math.Min(now - _lastTickMs, 100);
        _lastTickMs = now;

        if (!_hasSmooth || Math.Abs(raw.TotalMilliseconds - _smoothMs) > SmoothSnapMs)
        {
            _smoothMs = raw.TotalMilliseconds;
            _hasSmooth = true;
        }
        else
        {
            double alpha = 1 - Math.Exp(-dt / SmoothTauMs);
            _smoothMs += (raw.TotalMilliseconds - _smoothMs) * alpha;
        }

        int index = _document.FindLineIndex(TimeSpan.FromMilliseconds(_smoothMs));
        if (index < 0)
        {
            _lastIndex = -1;
            _lastProgress = 0;
            _lastSettled = true;
            _transitionActive = false;
            _lineSwitchMs = 0;
            WriteHelperFrame(_document.Lines[0], 0, true, 0.58, 0);
            return;
        }

        LyricLine line = _document.Lines[index];
        double progress = ComputeProgress(index, line, _smoothMs);
        long sungEnd = _document.GetSungEndMs(index);
        long nextLineStart = index + 1 < _document.Lines.Count
            ? _document.Lines[index + 1].TimestampMs
            : long.MaxValue;
        bool settled = nextLineStart - sungEnd >= LyricsDocument.InstrumentalGapThresholdMs
                       && _smoothMs >= sungEnd + GapSettleDelayMs;

        if (index != _lastIndex)
        {
            _lineSwitchMs = now;
        }

        _lastIndex = index;
        _lastProgress = progress;
        _lastSettled = settled;

        long elapsed = _lineSwitchMs > 0 ? now - _lineSwitchMs : (long)LineTransitionMs;
        double t = Math.Clamp(elapsed / LineTransitionMs, 0, 1);
        double ease = 1 - Math.Pow(1 - t, 3);
        _transitionActive = elapsed < LineTransitionMs;
        double drawAlpha = 0.12 + 0.88 * ease;
        int slideLogical = (int)((1 - ease) * 10);
        WriteHelperFrame(line, progress, settled, drawAlpha, slideLogical);
    }

    private bool EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return true;
        if (_windowFailed) return false;

        try
        {
            IntPtr hInstance = GetModuleHandleW(null);
            fixed (char* cls = WindowClass)
            {
                WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&OnWndProc,
                    hInstance = hInstance,
                    lpszClassName = cls
                };
                if (RegisterClassExW(&wc) == 0 && GetLastError() != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    DiagLog.Write($"DesktopLyrics: RegisterClassEx failed err={GetLastError()}");
                    _windowFailed = true;
                    return false;
                }

                int baseEx = _solidMode
                    ? ExToolWindow | ExTopmost | ExNoActivate
                    : ExLayered | ExToolWindow | ExTopmost | ExNoActivate;
                _hwnd = CreateWindowExW(
                    baseEx,
                    cls, null, WsPopup,
                    0, 0, 64, 64,
                    IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            }

            if (_hwnd == IntPtr.Zero)
            {
                DiagLog.Write($"DesktopLyrics: CreateWindowEx failed err={GetLastError()}");
                _windowFailed = true;
                return false;
            }

            _dpi = (int)GetDpiForWindow(_hwnd);
            if (_dpi < 96) _dpi = (int)GetDpiForSystem();
            if (_dpi < 96) _dpi = 96;
            _cursorSizeAll = LoadCursorW(IntPtr.Zero, new IntPtr(IdcSizeAll));
            _cursorSizeNwse = LoadCursorW(IntPtr.Zero, new IntPtr(IdcSizeNwse));

            _paintDc = CreateCompatibleDC(IntPtr.Zero);
            _maskDc = CreateCompatibleDC(IntPtr.Zero);
            if (_paintDc == IntPtr.Zero || _maskDc == IntPtr.Zero)
            {
                CleanupNative();
                _windowFailed = true;
                return false;
            }

            CreateSurface(_paintDc, 64, 64, out _paintBitmap, out _paintBits, out _paintOldBitmap);
            CreateSurface(_maskDc, 64, 64, out _maskBitmap, out _maskBits, out _maskOldBitmap);
            if (_paintBitmap == IntPtr.Zero || _maskBitmap == IntPtr.Zero)
            {
                CleanupNative();
                _windowFailed = true;
                return false;
            }
            _font = CreateFont(32, FwSemiBold);
            ApplyLockStyle();
            DiagLog.Write($"DesktopLyrics: window created hwnd=0x{_hwnd.ToInt64():X} dpi={_dpi} os={Environment.OSVersion.Version}");
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("DesktopLyrics: EnsureWindow exception: " + ex);
            CleanupNative();
            _windowFailed = true;
            _hwnd = IntPtr.Zero;
            return false;
        }
    }

    private void ApplyLockStyle()
    {
        if (_hwnd == IntPtr.Zero) return;

        int exStyle = (int)GetWindowLongPtrW(_hwnd, GwlExStyle).ToInt64();
        exStyle &= ~ExTransparent;
        if (_settings.DesktopLyricsLocked && !_solidMode)
        {
            exStyle |= ExTransparent;
        }

        SetWindowLongPtrW(_hwnd, GwlExStyle, new IntPtr(exStyle));
        BuildChromeOverlay();
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        _dirty = true;
    }

    private void CreateSurface(IntPtr dc, int width, int height, out IntPtr bitmap, out IntPtr bits, out IntPtr oldBitmap)
    {
        bits = IntPtr.Zero;
        byte[] bmi = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(bmi.AsSpan(0), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmi.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmi.AsSpan(8), -height); // top-down
        BinaryPrimitives.WriteUInt16LittleEndian(bmi.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmi.AsSpan(14), 32);
        IntPtr localBits = IntPtr.Zero;
        fixed (byte* p = bmi)
        {
            bitmap = CreateDIBSection(dc, p, DibRgbColors, &localBits, IntPtr.Zero, 0);
        }

        bits = localBits;

        oldBitmap = bitmap != IntPtr.Zero ? SelectObject(dc, bitmap) : IntPtr.Zero;
    }

    private void ResizeSurface(ref IntPtr bitmap, ref IntPtr bits, ref IntPtr oldBitmap, IntPtr dc, int width, int height)
    {
        if (oldBitmap != IntPtr.Zero) SelectObject(dc, oldBitmap);
        if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        CreateSurface(dc, width, height, out bitmap, out bits, out oldBitmap);
    }

    private int CurrentFontSize()
    {
        return Math.Clamp(_liveFontSize ?? _settings.DesktopLyricsFontSize, 20, 56);
    }

    private int ComputeWidth()
    {
        RECT work = GetPrimaryWorkArea();
        int workWidth = work.Right - work.Left;
        int width = Math.Min(workWidth - 40, Scale(1200));
        if (width < 360) width = Math.Max(360, workWidth - 20);
        return Math.Max(120, width);
    }

    private LyricLine? GetLayoutLine()
    {
        if (_document is null || _document.Lines.Count == 0) return null;
        int index = _lastIndex >= 0 && _lastIndex < _document.Lines.Count ? _lastIndex : 0;
        return _document.Lines[index];
    }

    private static int RowHeight(int fontPx) => (int)(fontPx * 1.35) + 6;

    private int TranslationPx(int fontPx)
    {
        return Math.Max((int)Math.Round(16.0 * _dpi / 96.0), (int)Math.Round(fontPx * 0.62));
    }

    private int TextWidth(int width) => Math.Max(120, width - Scale(80));

    /// <summary>
    /// Computes the window height needed to show the full main line and its translation,
    /// including every wrapped row, so the translation is never clipped at the bottom.
    /// </summary>
    private int ComputeRequiredHeight(int width, int fontPx, LyricLine? line)
    {
        int textWidth = TextWidth(width);
        string mainText = line?.Text ?? string.Empty;
        int mainRows = Math.Max(1, WrapText(mainText, textWidth, fontPx, FwSemiBold, 4).Count);
        int height = mainRows * RowHeight(fontPx);

        if (_settings.ShowLyricsTranslation && line is { HasTranslation: true })
        {
            int translationPx = TranslationPx(fontPx);
            int translationRows = Math.Max(1, WrapText(line.Translation!, textWidth, translationPx, FwNormal, 6).Count);
            height += Scale(8) + translationRows * RowHeight(translationPx);
        }

        height += Scale(40);
        return Math.Max(Scale(64), height);
    }

    private void Reposition()
    {
        if (_hwnd == IntPtr.Zero) return;

        int width = ComputeWidth();
        int fontPx = Scale(CurrentFontSize());
        int height = ComputeRequiredHeight(width, fontPx, GetLayoutLine());
        ApplyBounds(width, height);
    }

    private void ApplyBounds(int width, int height)
    {
        if (_hwnd == IntPtr.Zero) return;

        if (width != _width || height != _height)
        {
            _width = width;
            _height = height;
            _pixels = new byte[width * height * 4];
            _maskBuffer = new byte[width * height * 4];
            ResizeSurface(ref _paintBitmap, ref _paintBits, ref _paintOldBitmap, _paintDc, width, height);
            ResizeSurface(ref _maskBitmap, ref _maskBits, ref _maskOldBitmap, _maskDc, width, height);
            _rasterCache.Clear();
            _chromePixels = new byte[width * height * 4];
            BuildChromeOverlay();
        }

        ComputePosition(width, height, out int x, out int y);
        _windowX = x;
        _windowY = y;
        SetWindowPos(_hwnd, new IntPtr(HwndTopmost), x, y, width, height,
            SwpNoActivate | (_visible ? SwpShowWindow : 0));
        if (_solidMode)
        {
            ApplySolidRegion();
        }

        _dirty = true;
    }

    private void ComputePosition(int width, int height, out int x, out int y)
    {
        RECT work = GetPrimaryWorkArea();
        int minX = work.Left;
        int maxX = Math.Max(work.Left, work.Right - width);
        int minY = work.Top;
        int maxY = Math.Max(work.Top, work.Bottom - height);

        if (_manualActive)
        {
            x = Math.Clamp(_manualX, minX, maxX);
            y = Math.Clamp(_manualY, minY, maxY);
            return;
        }

        int mode = _settings.DesktopLyricsPosition;
        if (mode == 3 && _settings.DesktopLyricsCustomX >= 0 && _settings.DesktopLyricsCustomY >= 0)
        {
            x = Math.Clamp(_settings.DesktopLyricsCustomX, minX, maxX);
            y = Math.Clamp(_settings.DesktopLyricsCustomY, minY, maxY);
            return;
        }

        x = work.Left + ((work.Right - work.Left) - width) / 2;
        int workHeight = work.Bottom - work.Top;
        y = mode switch
        {
            1 => work.Top + Scale(24),
            2 => work.Top + (workHeight - height) / 2,
            _ => work.Bottom - height - Scale(42)
        };
        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);
    }

    private RECT GetPrimaryWorkArea()
    {
        RECT work;
        if (SystemParametersInfoW(SpiGetWorkArea, 0, &work, 0) &&
            work.Right - work.Left >= 320 && work.Bottom - work.Top >= 200)
        {
            return work;
        }

        int screenWidth = GetSystemMetrics(0);
        int screenHeight = GetSystemMetrics(1);
        if (screenWidth <= 0) screenWidth = 1920;
        if (screenHeight <= 0) screenHeight = 1080;
        return new RECT { Left = 0, Top = 0, Right = screenWidth, Bottom = Math.Max(200, screenHeight - Scale(56)) };
    }

    private void Show()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (!_visible)
        {
            // A layered window does not become visible until it has layered content or
            // attributes. Make sure the surface exists before showing the window, and
            // re-check after showing: on some systems the first ShowWindow before the first
            // UpdateLayeredWindow leaves the window permanent invisible.
            CaptureProbeBaselineIfNeeded();
            EnsureLayeredContent();
            ShowWindow(_hwnd, SwpShowNoActivate);
            SetWindowPos(_hwnd, new IntPtr(HwndTopmost), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            _visible = true;
            EnsureLayeredContent();
            if (!IsWindowVisible(_hwnd))
            {
                ShowWindow(_hwnd, SwpShow);
                SetWindowPos(_hwnd, new IntPtr(HwndTopmost), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            }

            if (_solidMode)
            {
                ApplySolidRegion();
            }

            // A window that got cloaked once (e.g. by the shell while minimized or on another
            // desktop) can stay invisible after being shown again; ask DWM to lift the cloak.
            if (QueryCloaked() > 0)
            {
                TryUncloak();
            }

            DiagLog.Write($"DesktopLyrics: shown visible={IsWindowVisible(_hwnd)} size={_width}x{_height} pos=({_windowX},{_windowY}) mode={ModeName()} cloaked={QueryCloaked()}");
            ScheduleProbe(ProbeDelayMs);
        }
        else
        {
            SetWindowPos(_hwnd, new IntPtr(HwndTopmost), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    private string ModeName() => _solidMode ? "solid" : _colorKeyFallback ? "colorkey" : "ulw";

    /// <summary>
    /// Makes sure the layered window has presentable content: per-pixel alpha via
    /// UpdateLayeredWindow, or the color-key + BitBlt fallback when that call is rejected.
    /// </summary>
    private void EnsureLayeredContent()
    {
        if (_hwnd == IntPtr.Zero) return;
        Commit();
    }

    private void Hide()
    {
        if (_hwnd != IntPtr.Zero && _visible)
        {
            ShowWindow(_hwnd, SwpHide);
            _visible = false;
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed) return;
        if (!_settings.DesktopLyricsEnabled)
        {
            if (_helperState == HelperState.Active)
            {
                WriteHelperHidden();
            }

            Hide();
            _timer.Stop();
            return;
        }

        if (_bridge is not null)
        {
            PollHelper();
        }

        if (_helperState == HelperState.Off && !_helperFailed)
        {
            RequestHelperLaunch();
        }

        if (_helperState == HelperState.Starting || _helperState == HelperState.Active)
        {
            RenderCurrent(force: false);
            return;
        }

        if (_hwnd == IntPtr.Zero && !EnsureWindow())
        {
            _timer.Stop();
            return;
        }

        if (_probeStage == 2 && Environment.TickCount64 >= _probeDueMs)
        {
            VerifyProbe();
        }

        _tickCount++;
        // Watchdog: re-assert visibility and topmost z-order about once per second. This
        // recovers the overlay if DWM/Explorer restarted, the session was locked, or another
        // topmost window covered it.
        if ((_tickCount & 63) == 0)
        {
            if (!_visible || !IsWindowVisible(_hwnd))
            {
                _visible = false;
                _dirty = true;
                Show();
            }
            else
            {
                SetWindowPos(_hwnd, new IntPtr(HwndTopmost), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                // Re-push the layered bitmap so the overlay recovers if DWM dropped it.
                Commit();
            }
        }

        if (!_visible)
        {
            _dirty = true;
            Show();
        }

        RenderCurrent(force: false);
    }

    /// <summary>
    /// Renders the overlay for the current playback position. When no lyrics document is
    /// available yet, or playback is before the first line, a dimmed placeholder/opening line
    /// is drawn so the overlay is never a fully transparent (invisible) window.
    /// </summary>
    private void RenderCurrent(bool force)
    {
        if (_helperState == HelperState.Active)
        {
            RenderForHelper();
            return;
        }

        if (_hwnd == IntPtr.Zero) return;

        if (_document is null || _document.Lines.Count == 0)
        {
            if (force || _lastIndex != -3)
            {
                _lastIndex = -3;
                _lastProgress = -1;
                _lastSettled = true;
                _transitionActive = false;
                _lineSwitchMs = 0;
                _previewOpacity = 0.72;
                RenderLine(PlaceholderLine, 0, true);
                _previewOpacity = 1;
                _dirty = false;
            }

            return;
        }

        IMediaPlayer? player = _playerContext.MediaPlayer;
        TimeSpan raw = player?.Position ?? TimeSpan.Zero;
        int offsetMs = _settings.LyricsOffsetMs;
        if (offsetMs != 0)
        {
            raw += TimeSpan.FromMilliseconds(offsetMs);
            if (raw < TimeSpan.Zero) raw = TimeSpan.Zero;
        }

        long now = Environment.TickCount64;
        double dt = _lastTickMs == 0 ? 16 : Math.Min(now - _lastTickMs, 100);
        _lastTickMs = now;

        if (!_hasSmooth || Math.Abs(raw.TotalMilliseconds - _smoothMs) > SmoothSnapMs)
        {
            _smoothMs = raw.TotalMilliseconds;
            _hasSmooth = true;
        }
        else
        {
            double alpha = 1 - Math.Exp(-dt / SmoothTauMs);
            _smoothMs += (raw.TotalMilliseconds - _smoothMs) * alpha;
        }

        int index = _document.FindLineIndex(TimeSpan.FromMilliseconds(_smoothMs));
        if (index < 0)
        {
            // Before the first line: show the opening line dimmed instead of a blank window.
            if (force || _lastIndex != -1)
            {
                _lastIndex = -1;
                _lastProgress = 0;
                _lastSettled = true;
                _transitionActive = false;
                _lineSwitchMs = 0;
                _hasSmooth = false;
                _lastTickMs = 0;
                _previewOpacity = 0.58;
                RenderLine(_document.Lines[0], 0, true);
                _previewOpacity = 1;
                _dirty = false;
            }

            return;
        }

        LyricLine line = _document.Lines[index];
        double progress = ComputeProgress(index, line, _smoothMs);
        long sungEnd = _document.GetSungEndMs(index);
        long nextLineStart = index + 1 < _document.Lines.Count
            ? _document.Lines[index + 1].TimestampMs
            : long.MaxValue;
        bool settled = nextLineStart - sungEnd >= LyricsDocument.InstrumentalGapThresholdMs
                       && _smoothMs >= sungEnd + GapSettleDelayMs;

        bool lineChanged = index != _lastIndex;
        if (lineChanged)
        {
            _lineSwitchMs = now;
        }

        long sinceSwitch = _lineSwitchMs == 0 ? long.MaxValue : now - _lineSwitchMs;
        bool transitioning = sinceSwitch < LineTransitionMs;
        bool finishTransition = !transitioning && _transitionActive;
        bool changed = force
                       || lineChanged
                       || Math.Abs(progress - _lastProgress) > 0.0015
                       || settled != _lastSettled
                       || transitioning
                       || finishTransition
                       || _dirty;
        if (!changed) return;

        _lastIndex = index;
        _lastProgress = progress;
        _lastSettled = settled;
        _transitionActive = transitioning;
        _dirty = false;
        _previewOpacity = 1;
        RenderLine(line, progress, settled);
    }

    private double ComputeProgress(int index, LyricLine line, double positionMs)
    {
        long start = line.TimestampMs;
        long end = GetLineEndMs(index, line);
        if (end <= start) return 0;
        return Math.Clamp((positionMs - start) / (end - start), 0, 1);
    }

    private long GetLineEndMs(int index, LyricLine line)
    {
        long sungEnd = _document?.GetSungEndMs(index) ?? 0;
        if (sungEnd > line.TimestampMs) return sungEnd;
        return line.TimestampMs + 4000;
    }

    private void RenderLine(LyricLine line, double progress, bool settled)
    {
        try
        {
            RenderLineCore(line, progress, settled);
        }
        catch (Exception ex)
        {
            // Rendering runs on the UI thread from a timer: an exception here used to crash
            // the whole app (e.g. an out-of-range row raster). Never let that happen.
            _drawAlpha = 1;
            _previewOpacity = 1;
            if (!_renderErrorLogged)
            {
                _renderErrorLogged = true;
                DiagLog.Write("DesktopLyrics: render error: " + ex);
            }
        }
    }

    private void RenderLineCore(LyricLine line, double progress, bool settled)
    {
        int fontPx = Scale(CurrentFontSize());
        int translationPx = TranslationPx(fontPx);
        int width = _width > 0 ? _width : ComputeWidth();
        int requiredHeight = ComputeRequiredHeight(width, fontPx, line);
        if (width != _width || requiredHeight != _height)
        {
            ApplyBounds(width, requiredHeight);
        }

        Array.Clear(_pixels);

        bool showTranslation = _settings.ShowLyricsTranslation;
        int maxTextWidth = TextWidth(_width);
        int radius = Scale(18);

        // The color-key fallback cannot blend a translucent pill, so it gets a solid dark
        // one; the ULW path keeps the user's translucent pill.
        bool opaquePill = _colorKeyFallback && !_solidMode;
        DrawBackgroundPill(radius, _settings.DesktopLyricsBackgroundOpacity, opaquePill);

        // Line-switch fade + upward slide. Cheap to render because the raster masks are cached.
        long elapsed = _lineSwitchMs > 0 ? Environment.TickCount64 - _lineSwitchMs : (long)LineTransitionMs;
        double t = Math.Clamp(elapsed / LineTransitionMs, 0, 1);
        double ease = 1 - Math.Pow(1 - t, 3);
        int slideOffset = (int)((1 - ease) * Scale(10));
        _drawAlpha = 0.12 + 0.88 * ease;

        LineRaster main = GetLineRaster(line.Text, fontPx, FwSemiBold, maxTextWidth, 4);
        LineRaster? translation = showTranslation && line.HasTranslation
            ? GetLineRaster(line.Translation!, translationPx, FwNormal, maxTextWidth, 6)
            : null;

        int mainHeight = TotalHeight(main);
        int translationHeight = translation is null ? 0 : TotalHeight(translation);
        int gap = translation is null ? 0 : Scale(8);
        int totalContentHeight = mainHeight + gap + translationHeight;
        int top = Math.Max(Scale(8), (_height - totalContentHeight) / 2) + slideOffset;
        int contentWidth = Math.Max(main.MaxRowWidth, translation?.MaxRowWidth ?? 0);
        int left = (_width - contentWidth) / 2;

        // Soft shadow under the main line so the lyrics stay legible on any wallpaper.
        DrawRaster(main, left + 1, top + 2, progress, shadow: true, translation: false, settled);
        DrawRaster(main, left, top, progress, shadow: false, translation: false, settled);
        if (translation is not null)
        {
            int translationTop = top + mainHeight + gap;
            DrawRaster(translation, left, translationTop, 1, shadow: true, translation: true, settled: false);
            DrawRaster(translation, left, translationTop, 1, shadow: false, translation: true, settled: false);
        }

        _drawAlpha = 1;
        CompositeChrome();
        Commit();
    }

    private static int TotalHeight(LineRaster raster)
    {
        int h = 0;
        for (int i = 0; i < raster.Rows.Count; i++)
        {
            h += raster.Rows[i].Height;
        }

        return h;
    }

    private void DrawRaster(LineRaster raster, int originX, int originY, double progress, bool shadow, bool translation, bool settled)
    {
        double fillTarget = progress * raster.TotalWidth;
        double consumed = 0;
        double drawAlpha = _drawAlpha * _previewOpacity;
        bool opaquePaint = _colorKeyFallback && !_solidMode;
        int y = originY;

        for (int r = 0; r < raster.Rows.Count; r++)
        {
            RowRaster row = raster.Rows[r];
            double rowFill = Math.Clamp((fillTarget - consumed) / Math.Max(row.TotalWidth, 1), 0, 1) * row.TotalWidth;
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
                            float glow = (float)(1 - edge / 16) * 0.55f;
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
        byte maxAlpha = (byte)Math.Clamp(opacityPercent * 2.55 * 0.85, 0, 210);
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

                byte alpha = (byte)(maxAlpha * (0.85 + 0.15 * (1 - (y - top) / (double)(bottom - top))));
                if (border)
                {
                    // Subtle cyan-to-purple highlight along the pill edge.
                    double t = (x - left) / (double)(right - left);
                    byte br = 0xFF, bg = (byte)(0xD8 + (0x8B - 0xD8) * t), bb = 0x5F;
                    byte ba = (byte)(alpha * 0.45 + 24);
                    Blend(_pixels, idx, (byte)(br * ba / 255), (byte)(bg * ba / 255), (byte)(bb * ba / 255), ba);
                }
                else
                {
                    Blend(_pixels, idx, 0, 0, 0, alpha);
                }
            }
        }
    }

    /// <summary>
    /// Builds a cached overlay with a thin gradient outline and a bottom-right resize grip.
    /// It is only visible while the overlay is unlocked, hinting that it can be dragged.
    /// </summary>
    private void BuildChromeOverlay()
    {
        if (_width <= 0 || _height <= 0 || _chromePixels.Length != _width * _height * 4) return;
        Array.Clear(_chromePixels);
        if (_settings.DesktopLyricsLocked) return;

        int radius = Math.Min(Scale(14), Math.Min(_width, _height) / 2 - 2);
        float cx = (_width - 1) / 2f;
        float cy = (_height - 1) / 2f;
        float halfW = (_width - 1) / 2f - 2f;
        float halfH = (_height - 1) / 2f - 2f;
        if (halfW <= 0 || halfH <= 0) return;
        float innerW = Math.Max(0, halfW - radius);
        float innerH = Math.Max(0, halfH - radius);

        for (int y = 0; y < _height; y++)
        {
            float qy = Math.Abs(y - cy) - innerH;
            for (int x = 0; x < _width; x++)
            {
                float qx = Math.Abs(x - cx) - innerW;
                float ax = Math.Max(qx, 0);
                float ay = Math.Max(qy, 0);
                float dist = MathF.Sqrt(ax * ax + ay * ay) + Math.Min(Math.Max(qx, qy), 0) - radius;
                float ad = Math.Abs(dist);
                if (ad > 1.3f) continue;

                float aa = 1f - ad / 1.3f;
                byte alpha = (byte)(Math.Clamp(aa, 0, 1) * 150);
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

        UpdateContentStats();

        // Solid mode flattens the premultiplied surface onto an opaque dark fill.
        if (_solidMode) ComposeOpaque();

        Marshal.Copy(_pixels, 0, _paintBits, _pixels.Length);

        if (_colorKeyFallback || _solidMode)
        {
            PaintToWindow();
            return;
        }

        POINT src = new() { X = 0, Y = 0 };
        SIZE size = new() { cx = _width, cy = _height };
        byte overall = (byte)Math.Clamp(_settings.DesktopLyricsOpacity * 2.55, 0, 255);
        BLENDFUNCTION blend = new() { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = overall, AlphaFormat = 1 };
        // Keep the current window position: passing a non-null pptDst would move the window
        // (0,0) on every repaint, detaching the overlay from the computed bottom/top position.
        bool updated = UpdateLayeredWindow(_hwnd, IntPtr.Zero, null, &size, _paintDc, &src, 0, &blend, UlwAlpha);
        if (updated)
        {
            _ulwFailures = 0;
            if (!_firstCommitLogged)
            {
                _firstCommitLogged = true;
                DiagLog.Write($"DesktopLyrics: first ULW ok size={_width}x{_height} pos=({_windowX},{_windowY}) visible={IsWindowVisible(_hwnd)} contentPx={_contentAlphas} maxA={_contentMaxAlpha}");
            }

            return;
        }

        _ulwFailures++;
        int error = (int)GetLastError();
        if (!_updateFailedLogged)
        {
            _updateFailedLogged = true;
            DiagLog.Write($"DesktopLyrics: UpdateLayeredWindow failed err={error} size={_width}x{_height} attempt={_ulwFailures}");
        }

        if (_ulwFailures < 3)
        {
            // Retry on the next paint before giving up on per-pixel alpha.
            return;
        }

        // UpdateLayeredWindow keeps failing on this system/session: fall back to a
        // color-keyed layered window painted with BitBlt so the lyrics still show up.
        DiagLog.Write("DesktopLyrics: switching to color-key fallback");
        _autofixLevel = Math.Max(_autofixLevel, 1);
        _colorKeyFallback = true;
        PaintToWindow();
    }

    private void UpdateContentStats()
    {
        int nonzero = 0;
        int max = 0;
        byte[] px = _pixels;
        for (int i = 3; i < px.Length; i += 4)
        {
            int a = px[i];
            if (a > 0)
            {
                nonzero++;
                if (a > max) max = a;
            }
        }

        _contentAlphas = nonzero;
        _contentMaxAlpha = max;
    }

    /// <summary>
    /// Flattens the premultiplied BGRA surface onto an opaque dark fill so the window can be
    /// painted as a plain (non-layered) topmost window.
    /// </summary>
    private void ComposeOpaque()
    {
        const int bgB = 26;
        const int bgG = 16;
        const int bgR = 14;
        byte[] px = _pixels;
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            int a = px[i + 3];
            int inv = 255 - a;
            int b = px[i] + (bgB * inv / 255);
            int g = px[i + 1] + (bgG * inv / 255);
            int r = px[i + 2] + (bgR * inv / 255);
            px[i] = (byte)(b > 255 ? 255 : b);
            px[i + 1] = (byte)(g > 255 ? 255 : g);
            px[i + 2] = (byte)(r > 255 ? 255 : r);
            px[i + 3] = 255;
        }
    }

    private void PaintToWindow()
    {
        if (_hwnd == IntPtr.Zero || _paintDc == IntPtr.Zero) return;
        if (!_solidMode)
        {
            byte overall = (byte)Math.Clamp(_settings.DesktopLyricsOpacity * 2.55, 0, 255);
            // Pure black is treated as transparent; the text keeps its own colour.
            SetLayeredWindowAttributes(_hwnd, 0, overall, LwaColorKey | LwaAlpha);
        }

        InvalidateRect(_hwnd, null, false);
        UpdateWindow(_hwnd);
    }

    // ------------------------------------------------------------------------------------
    // Screen-visibility probe and automatic rendering-mode fallback.
    // ------------------------------------------------------------------------------------

    private void CaptureProbeBaselineIfNeeded()
    {
        if (_probedOk || _probeBase is not null || _hwnd == IntPtr.Zero) return;
        _probeRect = GetPrimaryWorkArea();
        int w = _probeRect.Right - _probeRect.Left;
        int h = _probeRect.Bottom - _probeRect.Top;
        if (w <= 0 || h <= 0) return;
        if (!CaptureScreen(_probeRect.Left, _probeRect.Top, w, h, out byte[] px))
        {
            DiagLog.Write("DesktopLyrics: probe baseline capture failed");
            _probeBase = null;
            return;
        }

        _probeBase = px;
    }

    private void ScheduleProbe(int delayMs)
    {
        if (_probedOk || _probeBase is null || _hwnd == IntPtr.Zero) return;
        _probeStableRetries = 0;
        _probeStage = 2;
        _probeDueMs = Environment.TickCount64 + delayMs;
    }

    private void VerifyProbe()
    {
        _probeStage = 0;
        if (_probeBase is null || _hwnd == IntPtr.Zero) return;
        int w = _width;
        int h = _height;
        if (w <= 0 || h <= 0 || _pixels.Length < w * h * 4) return;

        int workW = _probeRect.Right - _probeRect.Left;
        int workH = _probeRect.Bottom - _probeRect.Top;
        if (!CaptureScreen(_probeRect.Left, _probeRect.Top, workW, workH, out byte[] now) ||
            now.Length != _probeBase.Length)
        {
            DiagLog.Write("DesktopLyrics: probe capture failed (verify)");
            return;
        }

        RECT wr = default;
        if (!GetWindowRect(_hwnd, &wr)) return;

        // Opaque pixels (color-key / solid modes, and the sung part of ULW text) carry an
        // exact expected colour: compare directly against the capture so the check works on
        // any background. Semi-transparent pixels (ULW text and pill) are checked by
        // difference against the pre-show baseline.
        int opaqueTotal = 0;
        int opaqueMatch = 0;
        int brightTotal = 0;
        int brightMatch = 0;
        int semiTotal = 0;
        int semiChanged = 0;
        int outChanged = 0;
        byte[] expected = _pixels;
        byte[] baseline = _probeBase;

        // A line-switch transition briefly fades the text in; wait for a frame that actually
        // carries text before judging visibility, otherwise a fully visible window would be
        // probed while its text is still nearly transparent.
        if (_colorKeyFallback || _solidMode)
        {
            int expectedBright = 0;
            for (int i = 0; i + 3 < expected.Length; i += 4)
            {
                if (expected[i] + expected[i + 1] + expected[i + 2] >= 330) expectedBright++;
            }

            if (expectedBright < 24 && _probeStableRetries < 16)
            {
                _probeStableRetries++;
                _probeStage = 2;
                _probeDueMs = Environment.TickCount64 + 150;
                return;
            }
        }
        for (int wy = 0; wy < h; wy++)
        {
            int sy = wr.Top + wy;
            if (sy < _probeRect.Top || sy >= _probeRect.Bottom) continue;
            for (int wx = 0; wx < w; wx++)
            {
                int sx = wr.Left + wx;
                if (sx < _probeRect.Left || sx >= _probeRect.Right) continue;
                int si = ((sy - _probeRect.Top) * workW + (sx - _probeRect.Left)) * 4;
                int pi = (wy * w + wx) * 4;
                int alpha = expected[pi + 3];
                if (alpha >= 240)
                {
                    opaqueTotal++;
                    int expDiff = Math.Abs(now[si] - expected[pi]) +
                                  Math.Abs(now[si + 1] - expected[pi + 1]) +
                                  Math.Abs(now[si + 2] - expected[pi + 2]);
                    if (expDiff <= 18) opaqueMatch++;
                    // Text pixels are near-white; checking them separately stops a dark
                    // wallpaper behind an invisible window from passing as a "hit".
                    if (expected[pi] + expected[pi + 1] + expected[pi + 2] >= 330)
                    {
                        brightTotal++;
                        if (expDiff <= 30) brightMatch++;
                    }
                }
                else
                {
                    int d = Math.Abs(now[si] - baseline[si]) +
                            Math.Abs(now[si + 1] - baseline[si + 1]) +
                            Math.Abs(now[si + 2] - baseline[si + 2]);
                    if (alpha >= 96)
                    {
                        semiTotal++;
                        if (d > 24) semiChanged++;
                    }
                    else if (alpha < 16 && d > 24)
                    {
                        outChanged++;
                    }
                }
            }
        }

        _probeCount++;
        bool hit;
        if (_colorKeyFallback || _solidMode)
        {
            // Opaque modes (colorkey / solid): almost every painted pixel must match the
            // expected colour exactly, and the text pixels must be there too.
            bool opaqueOk = opaqueTotal >= 64 && opaqueMatch * 4 >= opaqueTotal * 3;
            bool brightOk = brightTotal < 16 || brightMatch * 5 >= brightTotal * 2;
            hit = opaqueOk && brightOk;
            _probeIn = opaqueMatch;
            _probeContent = opaqueTotal;
        }
        else
        {
            // Per-pixel alpha mode: compare against the pre-show baseline.
            hit = semiTotal >= 32 && semiChanged * 5 >= semiTotal * 3;
            _probeIn = semiChanged;
            _probeContent = semiTotal;
        }

        _probeOut = outChanged;
        _probeDetail = $"op={opaqueMatch}/{opaqueTotal} bright={brightMatch}/{brightTotal} semi={semiChanged}/{semiTotal}";

        _probeHit = hit;

        int cloaked = QueryCloaked();
        if (hit)
        {
            DiagLog.Write($"DesktopLyrics: probe #{_probeCount} hit {_probeDetail} out={outChanged} level={_autofixLevel} mode={ModeName()}");
            _probedOk = true;
            _probeBase = null;
            if (_autofixLevel > 0 && _settings.DesktopLyricsRenderMode != _autofixLevel)
            {
                _settings.DesktopLyricsRenderMode = _autofixLevel;
            }

            return;
        }

        string above = DescribeWindowsAbove();
        DiagLog.Write($"DesktopLyrics: probe #{_probeCount} MISS {_probeDetail} out={outChanged} level={_autofixLevel} mode={ModeName()} cloaked={cloaked} above={above}");
        AutoRepair(cloaked, above);
    }

    private void AutoRepair(int cloaked, string above)
    {
        if (_autofixLevel == 0)
        {
            if (cloaked > 0 && !_recreateTried)
            {
                _recreateTried = true;
                DiagLog.Write($"DesktopLyrics: autofix -> recreate window (cloaked={cloaked})");
                if (RecreateOverlay()) ScheduleProbe(450);
                return;
            }

            _autofixLevel = 1;
            _colorKeyFallback = true;
            DiagLog.Write("DesktopLyrics: autofix -> colorkey paint mode");
            RenderCurrent(force: true);
            ScheduleProbe(400);
        }
        else if (_autofixLevel == 1)
        {
            // The layered window may have been cloaked by the shell itself. A layered window
            // never recovers from that on its own, so switch to a brand-new non-layered window
            // instead of reusing the old (still cloaked) one.
            _autofixLevel = 2;
            _solidMode = true;
            DiagLog.Write("DesktopLyrics: autofix -> opaque solid window (fresh window, no WS_EX_LAYERED)");
            if (!RecreateOverlay())
            {
                RenderCurrent(force: true);
                ScheduleProbe(450);
            }
        }
        else
        {
            DiagLog.Write($"DesktopLyrics: autofix exhausted; still not on screen (above={above})");
        }
    }

    private bool RecreateOverlay()
    {
        CleanupNative();
        _windowFailed = false;
        _width = 0;
        _height = 0;
        _pixels = [];
        _maskBuffer = [];
        _chromePixels = [];
        _rasterCache.Clear();
        _lastIndex = -2;
        _hasSmooth = false;
        _lastTickMs = 0;
        _visible = false;
        if (!EnsureWindow()) return false;
        Reposition();
        RenderCurrent(force: true);
        Show();
        return _visible;
    }

    /// <summary>
    /// Clips the opaque fallback window to a rounded pill so it looks close to the per-pixel
    /// alpha version instead of a hard rectangle.
    /// </summary>
    private void ApplySolidRegion()
    {
        if (_hwnd == IntPtr.Zero || !_solidMode || _width <= 0 || _height <= 0) return;
        int radius = Scale(22);
        IntPtr region = CreateRoundRectRgn(0, 0, _width + 1, _height + 1, radius, radius);
        if (region == IntPtr.Zero) return;
        if (SetWindowRgn(_hwnd, region, true) == 0)
        {
            DeleteObject(region);
        }
    }

    private void TryUncloak()
    {
        if (_hwnd == IntPtr.Zero) return;
        int noCloak = 0;
        int hr = DwmSetWindowAttribute(_hwnd, DwmwaCloak, &noCloak, sizeof(int));
        DiagLog.Write($"DesktopLyrics: uncloak request hr=0x{hr:X8} cloaked={QueryCloaked()}");
    }

    private int QueryCloaked()
    {
        if (_hwnd == IntPtr.Zero) return -1;
        int cloaked = 0;
        int hr = DwmGetWindowAttribute(_hwnd, DwmwaCloaked, &cloaked, sizeof(int));
        return hr == 0 ? cloaked : -1;
    }

    private string DescribeWindowsAbove()
    {
        if (_hwnd == IntPtr.Zero) return string.Empty;
        RECT mine = default;
        if (!GetWindowRect(_hwnd, &mine)) return string.Empty;

        System.Text.StringBuilder sb = new();
        IntPtr h = GetTopWindow(IntPtr.Zero);
        int guard = 0;
        while (h != IntPtr.Zero && h != _hwnd && guard++ < 64)
        {
            if (IsWindowVisible(h))
            {
                RECT r = default;
                if (GetWindowRect(h, &r) &&
                    r.Left < mine.Right && r.Right > mine.Left && r.Top < mine.Bottom && r.Bottom > mine.Top)
                {
                    int ex = (int)GetWindowLongPtrW(h, GwlExStyle).ToInt64();
                    bool topmost = (ex & ExTopmost) != 0;
                    bool important = topmost || ((r.Right - r.Left) >= 400 && (r.Bottom - r.Top) >= 200);
                    if (important && sb.Length < 220)
                    {
                        char* name = stackalloc char[64];
                        name[0] = '\0';
                        GetClassNameW(h, name, 63);
                        uint pid = 0;
                        GetWindowThreadProcessId(h, &pid);
                        sb.Append(topmost ? "T:" : "N:");
                        sb.Append(new string(name));
                        sb.Append("(p").Append(pid).Append(')');
                        sb.Append(' ');
                    }
                }
            }

            h = GetWindow(h, GwHwndNext);
        }

        return sb.ToString().Trim();
    }

    private bool CaptureScreen(int x, int y, int w, int h, out byte[] pixels)
    {
        pixels = [];
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return false;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        IntPtr memDc = CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
            return false;
        }

        IntPtr bitmap = IntPtr.Zero;
        IntPtr bits = IntPtr.Zero;
        IntPtr old = IntPtr.Zero;
        bool ok = false;
        try
        {
            CreateSurface(memDc, w, h, out bitmap, out bits, out old);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) return false;
            ok = BitBlt(memDc, 0, 0, w, h, screenDc, x, y, SrcCopy | CaptureBlt);
            if (ok)
            {
                pixels = new byte[w * h * 4];
                Marshal.Copy(bits, pixels, 0, pixels.Length);
            }
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memDc, old);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        return ok;
    }

    private static string GetMonitorsString()
    {
        lock (s_monitorInfo) s_monitorInfo.Clear();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, &OnEnumMonitor, IntPtr.Zero);
        lock (s_monitorInfo) return s_monitorInfo.ToString();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnEnumMonitor(IntPtr hMonitor, IntPtr hdc, RECT* rect, IntPtr data)
    {
        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (GetMonitorInfoW(hMonitor, &mi))
        {
            lock (s_monitorInfo)
            {
                if (s_monitorInfo.Length < 360)
                {
                    bool primary = (mi.dwFlags & 1) != 0;
                    s_monitorInfo.Append($"[{mi.rcMonitor.Left},{mi.rcMonitor.Top},{mi.rcMonitor.Right},{mi.rcMonitor.Bottom} w=({mi.rcWork.Left},{mi.rcWork.Top},{mi.rcWork.Right},{mi.rcWork.Bottom}){(primary ? " pri" : "")}]");
                }
            }
        }

        return 1;
    }

    private LineRaster GetLineRaster(string text, int fontPx, int weight, int maxWidth, int maxRows)
    {
        string key = $"{fontPx}|{weight}|{maxRows}|{maxWidth}|{text}";
        if (_rasterCache.TryGetValue(key, out LineRaster? cached)) return cached;

        if (_rasterCache.Count > 160) _rasterCache.Clear();

        int fontHeight = RowHeight(fontPx);
        IntPtr font = CreateFont(fontPx, weight);
        try
        {
            // Select the requested font once for wrapping, measurement and rasterization.
            // Previously TextOutW fell back to the fixed 32px default font, which made the
            // translation row render far larger than its computed slot and clip at the bottom.
            SelectObject(_maskDc, font);
            SetBkMode(_maskDc, TransparentBkMode);
            SetTextColor(_maskDc, 0x00FFFFFF);
            SetTextAlign(_maskDc, TaLeftTop);

            List<RowRaster> rows = [];
            List<string> lines = WrapTextCore(text, maxWidth, maxRows);
            for (int i = 0; i < lines.Count; i++)
            {
                string lineText = lines[i];
                int[] edges = MeasureTokenEdges(lineText);
                int totalWidth = edges.Length > 0 ? edges[^1] : 0;
                if (totalWidth <= 0) continue;

                int maskWidth = Math.Min(totalWidth + 8, _width);
                int maskHeight = Math.Min(fontHeight, _height);
                if (maskWidth <= 0 || maskHeight <= 0) continue;

                int clearLength = Math.Min(_maskBuffer.Length, _width * maskHeight * 4);
                Array.Clear(_maskBuffer, 0, clearLength);
                Marshal.Copy(_maskBuffer, 0, _maskBits, clearLength);
                fixed (char* txt = lineText)
                {
                    TextOutW(_maskDc, 0, 0, txt, lineText.Length);
                }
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

                rows.Add(new RowRaster { Mask = mask, Width = maskWidth, Height = maskHeight, TokenEdges = edges, TotalWidth = totalWidth });
            }

            if (rows.Count == 0)
            {
                rows.Add(new RowRaster { Mask = new byte[1], Width = 1, Height = fontHeight, TokenEdges = [0], TotalWidth = 0 });
            }

            int sum = 0;
            int maxRowWidth = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                sum += rows[i].TotalWidth;
                if (rows[i].TotalWidth > maxRowWidth) maxRowWidth = rows[i].TotalWidth;
            }

            LineRaster raster = new() { Rows = rows, TotalWidth = sum, MaxRowWidth = maxRowWidth };
            _rasterCache[key] = raster;
            return raster;
        }
        finally
        {
            SelectObject(_maskDc, _font);
            DeleteObject(font);
        }
    }

    private List<string> WrapText(string text, int maxWidth, int fontPx, int weight, int maxRows)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        IntPtr font = CreateFont(fontPx, weight);
        try
        {
            SelectObject(_maskDc, font);
            return WrapTextCore(text, maxWidth, maxRows);
        }
        finally
        {
            SelectObject(_maskDc, _font);
            DeleteObject(font);
        }
    }

    private List<string> WrapTextCore(string text, int maxWidth, int maxRows)
    {
        List<string> result = [];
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
                        if (current.Length > 0) { result.Add(current); current = string.Empty; }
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
            while (last.Length > 1 && MeasureWidth(last + "…") > maxWidth)
            {
                last = last[..^1];
            }

            result.RemoveRange(maxRows, result.Count - maxRows);
            result[maxRows - 1] = last + "…";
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
            edges[i + 1] = MeasureWidth(line[..chars]);
        }

        return edges;
    }

    private int MeasureWidth(string text)
    {
        if (text.Length == 0) return 0;
        fixed (char* txt = text)
        {
            SIZE size = default;
            return GetTextExtentPoint32W(_maskDc, txt, text.Length, &size) ? size.cx : 0;
        }
    }

    private static List<string> Tokenize(string text)
    {
        List<string> tokens = [];
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                int start = i;
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                tokens.Add(text[start..i]);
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
                tokens.Add(text[start..i]);
            }
        }

        return tokens;
    }

    private int Scale(int px) => Math.Max(1, px * _dpi / 96);

    private IntPtr CreateFont(int fontPx, int weight)
    {
        LOGFONTW lf = new()
        {
            lfHeight = -fontPx,
            lfWeight = weight,
            lfCharSet = DefaultCharset,
            lfOutPrecision = OutTtPrecision,
            lfClipPrecision = ClipDefaultPrecision,
            lfQuality = AntiAliasedQuality
        };
        fixed (char* face = "Microsoft YaHei UI")
        {
            char* dst = lf.lfFaceName;
            int len = 0;
            while (len < 31 && face[len] != '\0') { dst[len] = face[len]; len++; }
            return CreateFontIndirectW(&lf);
        }
    }

    private void CleanupNative()
    {
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_paintDc != IntPtr.Zero)
        {
            if (_paintOldBitmap != IntPtr.Zero) SelectObject(_paintDc, _paintOldBitmap);
            if (_paintBitmap != IntPtr.Zero) DeleteObject(_paintBitmap);
            DeleteDC(_paintDc);
        }

        if (_maskDc != IntPtr.Zero)
        {
            if (_maskOldBitmap != IntPtr.Zero) SelectObject(_maskDc, _maskOldBitmap);
            if (_maskBitmap != IntPtr.Zero) DeleteObject(_maskBitmap);
            DeleteDC(_maskDc);
        }

        if (_font != IntPtr.Zero) DeleteObject(_font);
        _paintDc = _paintBitmap = _paintBits = _paintOldBitmap = IntPtr.Zero;
        _maskDc = _maskBitmap = _maskBits = _maskOldBitmap = _font = IntPtr.Zero;
        _visible = false;
    }

    /// <summary>
    /// Returns a one-line snapshot of the overlay state, used by the settings page to help
    /// diagnose machines where the desktop lyrics do not show up.
    /// </summary>
    public string GetDiagnostics()
    {
        RECT work = GetPrimaryWorkArea();
        RECT wr = default;
        bool hasRect = _hwnd != IntPtr.Zero && GetWindowRect(_hwnd, &wr);
        bool windowVisible = _hwnd != IntPtr.Zero && IsWindowVisible(_hwnd);
        string rect = hasRect ? $"({wr.Left},{wr.Top},{wr.Right},{wr.Bottom})" : "n/a";
        long style = _hwnd != IntPtr.Zero ? GetWindowLongPtrW(_hwnd, -16).ToInt64() : 0;
        long exStyle = _hwnd != IntPtr.Zero ? GetWindowLongPtrW(_hwnd, GwlExStyle).ToInt64() : 0;
        string probe = _probeCount == 0
            ? "n/a"
            : $"#{_probeCount}:{(_probeHit ? "hit" : "miss")}:in={_probeIn}/{_probeContent},out={_probeOut}";
        int vx = GetSystemMetrics(SmXVirtualScreen);
        int vy = GetSystemMetrics(SmYVirtualScreen);
        int vw = GetSystemMetrics(SmCxVirtualScreen);
        int vh = GetSystemMetrics(SmCyVirtualScreen);
        int monitors = GetSystemMetrics(SmCMonitors);
        string mon = GetMonitorsString();
        string helperInfo = "helper=off";
        if (_bridge is not null)
        {
            string helperState = _helperState switch
            {
                HelperState.Active => "active",
                HelperState.Starting => "starting",
                HelperState.Failed => "failed",
                _ => "off"
            };
            helperInfo = $"helper={helperState}:pid={_bridge.HelperPid}:hb={_bridge.HelperHeartbeat}:shown={_bridge.HelperShown != 0} " +
                         $"hmode={HelperModeName()}:err={_bridge.HelperError}:hcloaked={_bridge.HelperCloaked}:hdpi={_bridge.HelperDpi} " +
                         $"hsize={_bridge.HelperWidth}x{_bridge.HelperHeight}:hpos=({_bridge.HelperX},{_bridge.HelperY}) " +
                         $"fbFont={_bridge.FbFontSeq}/{_bridge.FbFontLogical}:fbPos={_bridge.FbPosSeq}/({_bridge.FbCustomX},{_bridge.FbCustomY})";
        }

        return $"enabled={_settings.DesktopLyricsEnabled} locked={_settings.DesktopLyricsLocked} " +
               $"lines={_document?.Lines.Count ?? 0} hwnd=0x{_hwnd.ToInt64():X} shown={_visible} " +
               $"isVisible={windowVisible} mode={ModeName()} probe={probe} autofix={_autofixLevel} cloaked={QueryCloaked()} " +
               $"style=0x{style:X8} ex=0x{exStyle:X8} px={_contentAlphas}/{_contentMaxAlpha} " +
               $"dpi={_dpi} size={_width}x{_height} pos=({_windowX},{_windowY}) rect={rect} " +
               $"work=({work.Left},{work.Top},{work.Right},{work.Bottom}) " +
               $"screen={GetSystemMetrics(SmCxScreen)}x{GetSystemMetrics(SmCyScreen)} " +
               $"virtual=({vx},{vy},{vw},{vh}) monitors={monitors} mon={mon} " +
               $"opacity={_settings.DesktopLyricsOpacity} bg={_settings.DesktopLyricsBackgroundOpacity} " +
               $"position={_settings.DesktopLyricsPosition} {helperInfo} os={Environment.OSVersion.Version}";
    }

    public void Dispose()
    {        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        WeakReferenceMessenger.Default.UnregisterAll(this);
        if (_bridge is not null)
        {
            try
            {
                _bridge.RequestExit();
            }
            catch
            {
                // Best effort: the host exits by itself once the heartbeat stops.
            }

            _bridge.Dispose();
            _bridge = null;
        }

        _helperState = HelperState.Off;
        CleanupNative();
        if (ReferenceEquals(s_instance, this)) s_instance = null;
        _rasterCache.Clear();
    }

    private IntPtr HandleMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmNcHitTest:
                return new IntPtr(_settings.DesktopLyricsLocked ? HtTransparent : HtClient);
            case WmEraseBkgnd:
                return new IntPtr(1);
            case WmSetCursor:
                if (!_settings.DesktopLyricsLocked)
                {
                    POINT pt = default;
                    if (GetCursorPos(&pt))
                    {
                        ScreenToClient(hWnd, &pt);
                        bool resize = IsResizeHit(pt.X, pt.Y);
                        IntPtr cursor = resize ? _cursorSizeNwse : _cursorSizeAll;
                        if (cursor != IntPtr.Zero) SetCursor(cursor);
                    }

                    return new IntPtr(1);
                }

                return DefWindowProcW(hWnd, msg, wParam, lParam);
            case WmLButtonDown:
                BeginInteraction(lParam);
                return IntPtr.Zero;
            case WmMouseMove:
                UpdateInteraction();
                return IntPtr.Zero;
            case WmLButtonUp:
                EndInteraction(releaseCapture: true);
                return IntPtr.Zero;
            case WmCaptureChanged:
                EndInteraction(releaseCapture: false);
                return IntPtr.Zero;
            case WmMouseWheel:
                AdjustFontByWheel(wParam);
                return IntPtr.Zero;
            case WmPaint:
                if (_colorKeyFallback || _solidMode)
                {
                    PAINTSTRUCT ps = default;
                    IntPtr paintDc = BeginPaint(hWnd, &ps);
                    if (paintDc != IntPtr.Zero && _paintDc != IntPtr.Zero)
                    {
                        BitBlt(paintDc, 0, 0, _width, _height, _paintDc, 0, 0, SrcCopy);
                    }

                    if (paintDc != IntPtr.Zero) EndPaint(hWnd, &ps);
                    return IntPtr.Zero;
                }

                return DefWindowProcW(hWnd, msg, wParam, lParam);
            case WmDpiChanged:
                {
                    int newDpi = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                    if (newDpi >= 96 && newDpi != _dpi)
                    {
                        _dpi = newDpi;
                        _rasterCache.Clear();
                        Reposition();
                        RenderCurrent(force: true);
                        DiagLog.Write($"DesktopLyrics: dpi changed dpi={_dpi} size={_width}x{_height}");
                    }

                    return IntPtr.Zero;
                }
            case WmDisplayChange:
                _rasterCache.Clear();
                Reposition();
                RenderCurrent(force: true);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private bool IsResizeHit(int x, int y)
    {
        int grip = Scale(34);
        return x >= _width - grip && y >= _height - grip;
    }

    private void BeginInteraction(IntPtr lParam)
    {
        if (_settings.DesktopLyricsLocked || _hwnd == IntPtr.Zero) return;

        long lp = lParam.ToInt64();
        int clientX = (short)(lp & 0xFFFF);
        int clientY = (short)((lp >> 16) & 0xFFFF);
        POINT pt = default;
        if (!GetCursorPos(&pt)) return;

        if (IsResizeHit(clientX, clientY))
        {
            _mouseMode = MouseModeResize;
            _resizeStartFont = CurrentFontSize();
            _resizeStartY = pt.Y;
            _liveFontSize = _resizeStartFont;
        }
        else
        {
            _mouseMode = MouseModeMove;
            _grabDx = pt.X - _windowX;
            _grabDy = pt.Y - _windowY;
        }

        _manualActive = true;
        _manualX = _windowX;
        _manualY = _windowY;
        SetCapture(_hwnd);
    }

    private void UpdateInteraction()
    {
        if (_mouseMode == MouseModeNone || _hwnd == IntPtr.Zero) return;
        POINT pt = default;
        if (!GetCursorPos(&pt)) return;

        if (_mouseMode == MouseModeMove)
        {
            RECT work = GetPrimaryWorkArea();
            int nx = Math.Clamp(pt.X - _grabDx, work.Left, Math.Max(work.Left, work.Right - _width));
            int ny = Math.Clamp(pt.Y - _grabDy, work.Top, Math.Max(work.Top, work.Bottom - _height));
            if (nx != _windowX || ny != _windowY)
            {
                _manualX = nx;
                _manualY = ny;
                _windowX = nx;
                _windowY = ny;
                SetWindowPos(_hwnd, IntPtr.Zero, nx, ny, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
        }
        else if (_mouseMode == MouseModeResize)
        {
            int dy = pt.Y - _resizeStartY;
            int newFont = Math.Clamp(_resizeStartFont + (int)Math.Round(dy / 4.0), 20, 56);
            if (newFont != _liveFontSize)
            {
                _liveFontSize = newFont;
                _rasterCache.Clear();
                Reposition();
            }
        }
    }

    private void EndInteraction(bool releaseCapture)
    {
        if (_mouseMode == MouseModeNone)
        {
            return;
        }

        _mouseMode = MouseModeNone;
        if (releaseCapture && _hwnd != IntPtr.Zero)
        {
            ReleaseCapture();
        }

        int? newFont = _liveFontSize;
        _liveFontSize = null;
        if (newFont.HasValue && newFont.Value != _settings.DesktopLyricsFontSize)
        {
            _settings.DesktopLyricsFontSize = newFont.Value;
        }

        if (_manualActive)
        {
            _settings.DesktopLyricsCustomX = _windowX;
            _settings.DesktopLyricsCustomY = _windowY;
            if (_settings.DesktopLyricsPosition != 3)
            {
                _settings.DesktopLyricsPosition = 3;
            }

            _manualActive = false;
            Reposition();
        }
    }

    private void AdjustFontByWheel(IntPtr wParam)
    {
        if (_settings.DesktopLyricsLocked) return;
        int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
        if (delta == 0) return;

        int font = Math.Clamp(CurrentFontSize() + (delta > 0 ? 1 : -1), 20, 56);
        if (font == _settings.DesktopLyricsFontSize) return;
        _liveFontSize = null;
        _settings.DesktopLyricsFontSize = font;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        DesktopLyricsService? instance = s_instance;
        if (instance is not null && !instance._disposed)
        {
            return instance.HandleMessage(hWnd, msg, wParam, lParam);
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize; public uint style; public IntPtr lpfnWndProc;
        public int cbClsExtra; public int cbWndExtra; public IntPtr hInstance;
        public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
        public char* lpszMenuName; public char* lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight; public int lfWidth; public int lfEscapement; public int lfOrientation;
        public int lfWeight; public byte lfItalic; public byte lfUnderline; public byte lfStrikeOut;
        public byte lfCharSet; public byte lfOutPrecision; public byte lfClipPrecision;
        public byte lfQuality; public byte lfPitchAndFamily;
        public fixed char lfFaceName[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc; public int fErase;
        public int rcPaintLeft; public int rcPaintTop; public int rcPaintRight; public int rcPaintBottom;
        public int fRestore; public int fIncUpdate;
        public fixed byte rgbReserved[32];
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFOEXW
    {
        public uint cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
        public fixed char szDevice[32];
    }

    private sealed class RowRaster
    {
        public required byte[] Mask { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int[] TokenEdges { get; init; }
        public required int TotalWidth { get; init; }
    }

    private sealed class LineRaster
    {
        public required List<RowRaster> Rows { get; init; }
        public required int TotalWidth { get; init; }
        public required int MaxRowWidth { get; init; }
    }

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW")]
    private static extern ushort RegisterClassExW(WNDCLASSEXW* wc);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowExW(int exStyle, char* cls, char* name, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dcDst, POINT* ptDst, SIZE* size,
        IntPtr dcSrc, POINT* ptSrc, uint key, BLENDFUNCTION* blend, uint flags);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, RECT* rect, bool erase);
    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static extern int GetClassNameW(IntPtr hwnd, char* name, int max);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, uint* pid);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attr, void* value, uint size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attr, void* value, uint size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, RECT*, IntPtr, int> callback, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr monitor, MONITORINFOEXW* info);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, RECT* rect);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll", EntryPoint = "BeginPaint")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, PAINTSTRUCT* ps);
    [DllImport("user32.dll", EntryPoint = "EndPaint")]
    private static extern bool EndPaint(IntPtr hwnd, PAINTSTRUCT* ps);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, void* pvParam, uint fWinIni);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandleW(char* lpModuleName);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(POINT* lpPoint);
    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, POINT* lpPoint);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, byte* bmi, uint usage, IntPtr* bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", EntryPoint = "CreateFontIndirectW")]
    private static extern IntPtr CreateFontIndirectW(LOGFONTW* lf);
    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll")]
    private static extern uint SetTextAlign(IntPtr dc, uint align);
    [DllImport("gdi32.dll", EntryPoint = "TextOutW")]
    private static extern bool TextOutW(IntPtr dc, int x, int y, char* text, int length);
    [DllImport("gdi32.dll", EntryPoint = "GetTextExtentPoint32W")]
    private static extern bool GetTextExtentPoint32W(IntPtr dc, char* text, int length, SIZE* size);
    [DllImport("kernel32.dll")]
    private static extern uint GetLastError();
}
