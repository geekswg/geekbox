using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Screenbox.Core.Contexts;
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
    private const int SwpHide = 0;
    private const int SwpShow = 5;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int UlwAlpha = 0x00000002;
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

    // Line-switch fade/slide transition.
    private long _lineSwitchMs;
    private bool _transitionActive;
    private double _drawAlpha = 1;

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

        SyncVisibility();
    }

    private void SyncVisibility()
    {
        if (_disposed) return;
        bool shouldShow = _settings.DesktopLyricsEnabled && _document is { Lines.Count: > 0 };
        if (!shouldShow)
        {
            Hide();
            _timer.Stop();
            return;
        }

        if (!EnsureWindow())
        {
            Hide();
            _timer.Stop();
            return;
        }

        Reposition();
        Show();
        _dirty = true;
        _timer.Start();
    }

    private bool EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return true;
        if (_windowFailed) return false;

        try
        {
            fixed (char* cls = WindowClass)
            {
                WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&OnWndProc,
                    lpszClassName = cls
                };
                if (RegisterClassExW(&wc) == 0 && GetLastError() != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    _windowFailed = true;
                    return false;
                }

                _hwnd = CreateWindowExW(
                    ExLayered | ExToolWindow | ExTopmost | ExNoActivate,
                    cls, null, WsPopup,
                    0, 0, 64, 64,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                {
                    _windowFailed = true;
                    return false;
                }
            }

            _dpi = (int)GetDpiForSystem();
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
            return true;
        }
        catch (Exception)
        {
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
        if (_settings.DesktopLyricsLocked)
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

    /// <summary>
    /// Computes the window height needed to show the full main line and its translation,
    /// including every wrapped row, so the translation is never clipped at the bottom.
    /// </summary>
    private int ComputeRequiredHeight(int width, int fontPx, LyricLine? line)
    {
        int textWidth = Math.Max(120, width - 80);
        string mainText = line?.Text ?? string.Empty;
        int mainRows = Math.Max(1, WrapText(mainText, textWidth, fontPx, FwSemiBold, 3).Count);
        int height = mainRows * RowHeight(fontPx);

        if (_settings.ShowLyricsTranslation && line is { HasTranslation: true })
        {
            int translationPx = TranslationPx(fontPx);
            int translationRows = Math.Max(1, WrapText(line.Translation!, textWidth, translationPx, FwNormal, 4).Count);
            height += 6 + translationRows * RowHeight(translationPx);
        }

        height += 32;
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
        SetWindowPos(_hwnd, new IntPtr(-1), x, y, width, height, SwpNoActivate | SwpShowWindow);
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

    private static RECT GetPrimaryWorkArea()
    {
        int screenWidth = GetSystemMetrics(0);
        int screenHeight = GetSystemMetrics(1);
        return new RECT { Left = 0, Top = 0, Right = screenWidth, Bottom = Math.Max(200, screenHeight - 56) };
    }

    private void Show()
    {
        if (_hwnd != IntPtr.Zero && !_visible)
        {
            ShowWindow(_hwnd, SwpShow);
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            _visible = true;
        }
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
        if (_disposed || !_settings.DesktopLyricsEnabled || _document is null || _document.Lines.Count == 0)
        {
            Hide();
            _timer.Stop();
            return;
        }

        if (!_visible)
        {
            Show();
            _dirty = true;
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
            if (_lastIndex != -1)
            {
                _lastIndex = -1;
                _dirty = true;
            }

            if (_dirty) RenderBlank();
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
        bool changed = lineChanged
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

    private void RenderBlank()
    {
        Array.Clear(_pixels);
        CompositeChrome();
        _dirty = false;
        Commit();
    }

    private void RenderLine(LyricLine line, double progress, bool settled)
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
        int maxTextWidth = _width - 80;
        int radius = Scale(18);

        DrawBackgroundPill(radius, _settings.DesktopLyricsBackgroundOpacity);

        // Line-switch fade + upward slide. Cheap to render because the raster masks are cached.
        long elapsed = _lineSwitchMs > 0 ? Environment.TickCount64 - _lineSwitchMs : (long)LineTransitionMs;
        double t = Math.Clamp(elapsed / LineTransitionMs, 0, 1);
        double ease = 1 - Math.Pow(1 - t, 3);
        int slideOffset = (int)((1 - ease) * Scale(10));
        _drawAlpha = 0.12 + 0.88 * ease;

        LineRaster main = GetLineRaster(line.Text, fontPx, FwSemiBold, maxTextWidth, 3);
        LineRaster? translation = showTranslation && line.HasTranslation
            ? GetLineRaster(line.Translation!, translationPx, FwNormal, maxTextWidth, 4)
            : null;

        int mainHeight = TotalHeight(main);
        int translationHeight = translation is null ? 0 : TotalHeight(translation);
        int gap = translation is null ? 0 : 6;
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
        double drawAlpha = _drawAlpha;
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

                for (int rx = 0; rx < row.Width; rx++)
                {
                    int dx = rowX + rx;
                    if (dx < 0 || dx >= _width) continue;
                    byte mask = row.Mask[maskRow + rx];
                    if (mask == 0) continue;

                    int idx = (dstRow + dx) * 4;
                    if (shadow)
                    {
                        int shadowAlpha = (int)(mask * 0.42 * drawAlpha);
                        if (shadowAlpha <= 0) continue;
                        Blend(_pixels, idx, 0, 0, 0, (byte)Math.Min(255, shadowAlpha));
                        continue;
                    }

                    int alpha;
                    byte cr, cg, cb;
                    if (translation)
                    {
                        alpha = (int)(mask * 0.94 * drawAlpha);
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
                        alpha = (int)(mask * 0.90 * drawAlpha);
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

    private void DrawBackgroundPill(int radius, int opacityPercent)
    {
        if (opacityPercent <= 0) return;
        byte maxAlpha = (byte)Math.Clamp(opacityPercent * 2.55 * 0.85, 0, 210);
        int left = 20, right = _width - 20, top = 8, bottom = _height - 8;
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
                byte alpha = (byte)(maxAlpha * (0.85 + 0.15 * (1 - (y - top) / (double)(bottom - top))));
                bool border = x < left + 2 || x >= right - 2 || y < top + 2 || y >= bottom - 2;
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
        if (_hwnd == IntPtr.Zero || _paintBits == IntPtr.Zero) return;
        Marshal.Copy(_pixels, 0, _paintBits, _pixels.Length);
        POINT dst = new() { X = 0, Y = 0 };
        POINT src = new() { X = 0, Y = 0 };
        SIZE size = new() { cx = _width, cy = _height };
        byte overall = (byte)Math.Clamp(_settings.DesktopLyricsOpacity * 2.55, 0, 255);
        BLENDFUNCTION blend = new() { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = overall, AlphaFormat = 1 };
        UpdateLayeredWindow(_hwnd, IntPtr.Zero, &dst, &size, _paintDc, &src, 0, &blend, UlwAlpha);
    }

    private LineRaster GetLineRaster(string text, int fontPx, int weight, int maxWidth, int maxRows)
    {
        string key = $"{fontPx}|{weight}|{maxRows}|{maxWidth}|{text}";
        if (_rasterCache.TryGetValue(key, out LineRaster? cached)) return cached;

        if (_rasterCache.Count > 160) _rasterCache.Clear();
        SelectObject(_maskDc, _font);
        SetBkMode(_maskDc, TransparentBkMode);
        SetTextColor(_maskDc, 0x00FFFFFF);
        SetTextAlign(_maskDc, TaLeftTop);

        int fontHeight = (int)(fontPx * 1.35) + 6;
        List<RowRaster> rows = [];
        List<string> lines = WrapText(text, maxWidth, fontPx, weight, maxRows);
        for (int i = 0; i < lines.Count; i++)
        {
            string lineText = lines[i];
            int[] edges = MeasureTokenEdges(lineText, fontPx, weight);
            int totalWidth = edges.Length > 0 ? edges[^1] : 0;
            if (totalWidth <= 0) continue;

            int maskWidth = Math.Min(totalWidth + 4, _width);
            int maskHeight = Math.Min(fontHeight, _height);
            if (maskWidth <= 0 || maskHeight <= 0) continue;
            Array.Clear(_maskBuffer, 0, _width * _height * 4);
            Marshal.Copy(_maskBuffer, 0, _maskBits, _maskBuffer.Length);
            fixed (char* txt = lineText)
            {
                TextOutW(_maskDc, 0, 0, txt, lineText.Length);
            }
            Marshal.Copy(_maskBits, _maskBuffer, 0, _maskBuffer.Length);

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

    private List<string> WrapText(string text, int maxWidth, int fontPx, int weight, int maxRows)
    {
        List<string> result = [];
        if (string.IsNullOrWhiteSpace(text)) return result;

        IntPtr font = CreateFont(fontPx, weight);
        try
        {
            SelectObject(_maskDc, font);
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
        finally
        {
            SelectObject(_maskDc, _font);
            DeleteObject(font);
        }
    }

    private int[] MeasureTokenEdges(string line, int fontPx, int weight)
    {
        IntPtr font = CreateFont(fontPx, weight);
        try
        {
            SelectObject(_maskDc, font);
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
        finally
        {
            SelectObject(_maskDc, _font);
            DeleteObject(font);
        }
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        WeakReferenceMessenger.Default.UnregisterAll(this);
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
    private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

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
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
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
