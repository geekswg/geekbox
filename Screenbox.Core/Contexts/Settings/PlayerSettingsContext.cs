using System;
using Screenbox.Core.Enums;
using Screenbox.Core.Helpers;
using Screenbox.Core.Services;

namespace Screenbox.Core.Contexts;

/// <summary>
/// Observable state holder for media player UI presentation, transport controls, seek intervals,
/// touch and pointer gestures, frame capture location, Lively audio visualizer, video upscaling,
/// and LibVLC engine configuration.
/// </summary>
public sealed partial class PlayerSettingsContext : SettingsContextBase<PlayerSettingsContext>
{
    private const string AutoResizeKey = "Player/AutoResize";
    private const string ShowControlsKey = "Player/ShowControls";
    private const string ControlsHideDelayKey = "Player/ControlsHideDelay";
    private const string ShowChaptersKey = "Player/ShowChapters";
    private const string ShowLyricsKey = "Player/ShowLyrics";
    private const string LyricsFontSizeKey = "Player/Lyrics/FontSize";
    private const string ShowLyricsTranslationKey = "Player/Lyrics/ShowTranslation";
    private const string LyricsOffsetMsKey = "Player/Lyrics/OffsetMs";
    private const string LyricsAnimationKey = "Player/Lyrics/Animation";
    private const string DesktopLyricsEnabledKey = "Player/DesktopLyrics/Enabled";
    private const string DesktopLyricsFontSizeKey = "Player/DesktopLyrics/FontSize";
    private const string DesktopLyricsBackgroundOpacityKey = "Player/DesktopLyrics/BackgroundOpacity";
    private const string DesktopLyricsOpacityKey = "Player/DesktopLyrics/Opacity";
    private const string DesktopLyricsPositionKey = "Player/DesktopLyrics/Position";
    private const string DesktopLyricsCustomXKey = "Player/DesktopLyrics/CustomX";
    private const string DesktopLyricsCustomYKey = "Player/DesktopLyrics/CustomY";
    private const string DesktopLyricsLockedKey = "Player/DesktopLyrics/Locked";
    private const string DesktopLyricsRenderModeKey = "Player/DesktopLyrics/RenderMode";
    private const string PersistentShowRemainingTimeKey = "Values/ShowRemainingTime";
    private const string RewindStepKey = "Player/RewindStep";
    private const string FastForwardStepKey = "Player/FastForwardStep";
    private const string GeneralFrameCaptureFolderTokenKey = "General/FrameCaptureFolderToken";
    private const string GestureTapKey = "Player/Gesture/Tap";
    private const string GestureSwipeUpKey = "Player/Gesture/SwipeUp";
    private const string GestureSwipeDownKey = "Player/Gesture/SwipeDown";
    private const string GestureSwipeLeftKey = "Player/Gesture/SwipeLeft";
    private const string GestureSwipeRightKey = "Player/Gesture/SwipeRight";
    private const string GestureSlideVerticalKey = "Player/Gesture/SlideVertical";
    private const string GestureSlideHorizontalKey = "Player/Gesture/SlideHorizontal";
    private const string GesturePressAndHoldKey = "Player/Gesture/PressAndHold";
    private const string LivelyPathKey = "Player/Lively/Path";
    private const string AdvancedModeKey = "Advanced/IsEnabled";
    private const string AdvancedVideoUpscaleKey = "Advanced/VideoUpscale";
    private const string GlobalArgumentsKey = "Values/GlobalArguments";

    private static bool IsXbox => SystemInformation.IsXbox;

    public PlayerAutoResizeOption AutoResize
    {
        get => Get(AutoResizeKey, PlayerAutoResizeOption.Never);
        set => Set(AutoResizeKey, value);
    }

    public bool ShowControls
    {
        get => Get(ShowControlsKey, true);
        set => Set(ShowControlsKey, value);
    }

    public int ControlsHideDelay
    {
        get => Get(ControlsHideDelayKey, 3);
        set => Set(ControlsHideDelayKey, value);
    }

    public bool ShowChapters
    {
        get => Get(ShowChaptersKey, true);
        set => Set(ShowChaptersKey, value);
    }

    public bool ShowLyrics
    {
        get => Get(ShowLyricsKey, true);
        set => Set(ShowLyricsKey, value);
    }

    public int LyricsFontSize
    {
        get => Get(LyricsFontSizeKey, 25);
        set => Set(LyricsFontSizeKey, value);
    }

    public bool ShowLyricsTranslation
    {
        get => Get(ShowLyricsTranslationKey, true);
        set => Set(ShowLyricsTranslationKey, value);
    }

    /// <summary>
    /// Manual timing correction in milliseconds (-5000..+5000) applied to all lyric views.
    /// Positive values make lyrics advance later; negative values make them advance earlier.
    /// </summary>
    public int LyricsOffsetMs
    {
        get => Get(LyricsOffsetMsKey, 0);
        set => Set(LyricsOffsetMsKey, Math.Clamp(value, -5000, 5000));
    }

    /// <summary>
    /// Line-switch animation style: 0 = flip, 1 = slide up, 2 = zoom, 3 = bounce, 4 = fade.
    /// </summary>
    public int LyricsAnimation
    {
        get => Get(LyricsAnimationKey, 0);
        set => Set(LyricsAnimationKey, Math.Clamp(value, 0, 4));
    }

    public bool DesktopLyricsEnabled
    {
        get => Get(DesktopLyricsEnabledKey, false);
        set => Set(DesktopLyricsEnabledKey, value);
    }

    public int DesktopLyricsFontSize
    {
        get => Get(DesktopLyricsFontSizeKey, 34);
        set => Set(DesktopLyricsFontSizeKey, Math.Clamp(value, 20, 56));
    }

    public int DesktopLyricsBackgroundOpacity
    {
        get => Get(DesktopLyricsBackgroundOpacityKey, 45);
        set => Set(DesktopLyricsBackgroundOpacityKey, Math.Clamp(value, 0, 80));
    }

    /// <summary>
    /// Overall opacity of the desktop lyrics overlay in percent (20..100).
    /// </summary>
    public int DesktopLyricsOpacity
    {
        get => Get(DesktopLyricsOpacityKey, 100);
        set => Set(DesktopLyricsOpacityKey, Math.Clamp(value, 20, 100));
    }

    /// <summary>
    /// When true the desktop lyrics window is click-through and its position is fixed.
    /// When false it can be dragged and resized directly with the mouse.
    /// </summary>
    public bool DesktopLyricsLocked
    {
        get => Get(DesktopLyricsLockedKey, true);
        set => Set(DesktopLyricsLockedKey, value);
    }

    /// <summary>0 = bottom, 1 = top, 2 = center, 3 = custom position.</summary>
    public int DesktopLyricsPosition
    {
        get => Get(DesktopLyricsPositionKey, 0);
        set => Set(DesktopLyricsPositionKey, Math.Clamp(value, 0, 3));
    }

    public int DesktopLyricsCustomX
    {
        get => Get(DesktopLyricsCustomXKey, -1);
        set => Set(DesktopLyricsCustomXKey, value);
    }

    public int DesktopLyricsCustomY
    {
        get => Get(DesktopLyricsCustomYKey, -1);
        set => Set(DesktopLyricsCustomYKey, value);
    }

    /// <summary>
    /// Rendering mode that was automatically detected to be visible on this machine:
    /// 0 = per-pixel alpha (default), 1 = color-key layered, 2 = opaque topmost window.
    /// </summary>
    public int DesktopLyricsRenderMode
    {
        get => Get(DesktopLyricsRenderModeKey, 0);
        set => Set(DesktopLyricsRenderModeKey, Math.Clamp(value, 0, 2));
    }

    public bool ShowRemainingTime
    {
        get => Get(PersistentShowRemainingTimeKey, false);
        set => Set(PersistentShowRemainingTimeKey, value);
    }

    public int RewindStep
    {
        get => Get(RewindStepKey, 5);
        set => Set(RewindStepKey, value);
    }

    public int FastForwardStep
    {
        get => Get(FastForwardStepKey, 5);
        set => Set(FastForwardStepKey, value);
    }

    public string FrameCaptureFolderToken
    {
        get => Get(GeneralFrameCaptureFolderTokenKey, string.Empty);
        set => Set(GeneralFrameCaptureFolderTokenKey, value);
    }

    public PlaybackActionKind GestureTap
    {
        get => Get(GestureTapKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.PlayPause);
        set => Set(GestureTapKey, value);
    }

    public PlaybackActionKind GestureSwipeUp
    {
        get => Get(GestureSwipeUpKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.IncreaseVolume);
        set => Set(GestureSwipeUpKey, value);
    }

    public PlaybackActionKind GestureSwipeDown
    {
        get => Get(GestureSwipeDownKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.DecreaseVolume);
        set => Set(GestureSwipeDownKey, value);
    }

    public PlaybackActionKind GestureSwipeLeft
    {
        get => Get(GestureSwipeLeftKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.Rewind);
        set => Set(GestureSwipeLeftKey, value);
    }

    public PlaybackActionKind GestureSwipeRight
    {
        get => Get(GestureSwipeRightKey, IsXbox ? PlaybackActionKind.None : PlaybackActionKind.FastForward);
        set => Set(GestureSwipeRightKey, value);
    }

    public bool GestureSlideVertical
    {
        get => Get(GestureSlideVerticalKey, !IsXbox);
        set => Set(GestureSlideVerticalKey, value);
    }

    public bool GestureSlideHorizontal
    {
        get => Get(GestureSlideHorizontalKey, !IsXbox);
        set => Set(GestureSlideHorizontalKey, value);
    }

    public bool GesturePressAndHold
    {
        get => Get(GesturePressAndHoldKey, !IsXbox);
        set => Set(GesturePressAndHoldKey, value);
    }

    public string LivelyActivePath
    {
        get => Get(LivelyPathKey, string.Empty);
        set => Set(LivelyPathKey, value);
    }

    public bool AdvancedMode
    {
        get => Get(AdvancedModeKey, false);
        set => Set(AdvancedModeKey, value);
    }

    public VideoUpscaleOption VideoUpscale
    {
        get => Get(AdvancedVideoUpscaleKey, VideoUpscaleOption.Linear);
        set => Set(AdvancedVideoUpscaleKey, value);
    }

    public string GlobalArguments
    {
        get => Get(GlobalArgumentsKey, string.Empty);
        set => Set(GlobalArgumentsKey, value);
    }

    public PlayerSettingsContext(ISettingsStorage storage) : base(storage)
    {
    }
}
