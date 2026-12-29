using System;
using System.Collections.Generic;
using System.Numerics;
using Screenbox.Core.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Hosting;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace Screenbox.Controls;

/// <summary>
/// Animated synchronized lyrics view.
/// Lines scroll vertically with a spring-like ease and stay centered on the active line.
/// When the lyrics document carries per-word timing (Enhanced LRC / YRC) the active line
/// switches to word-by-word karaoke highlighting automatically; otherwise it falls back
/// to line-level highlighting. Bilingual documents show the translation under the original
/// line, and a slim vertical level bar beside the active line tracks playback progress.
/// </summary>
public sealed partial class LyricsView : UserControl
{
    private const double LineMaxWidth = 560;
    private const double BaseFontSize = 25;
    private const double TranslationFontSize = 17;
    private const int MaxBucket = 5;
    private const int TimerIntervalMs = 32;

    private readonly RectangleGeometry _clip = new();
    private readonly Grid _wrapper = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch
    };
    private readonly Border _scrim = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false
    };
    private readonly StackPanel _host = new()
    {
        Orientation = Orientation.Vertical,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly List<LineVisual> _lines = [];

    private LyricsDocument? _document;
    private bool _isStatic;
    private bool _isLoaded;
    private int _activeIndex = -2;
    private bool _metricsReady;
    private bool _metricsDirty;
    private bool _pendingSnap;
    private bool _playEntranceOnSnap;
    private double _currentOffsetY;

    private DispatcherQueueTimer? _timer;
    private Compositor? _compositor;
    private Visual? _hostVisual;
    private Visual? _wrapperVisual;
    private CubicBezierEasingFunction? _easeSmooth;
    private CubicBezierEasingFunction? _easeScroll;

    // Shared brushes. Objects are created once and only their colors are mutated on theme changes.
    private readonly LinearGradientBrush _brushScrim = new() { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
    private readonly SolidColorBrush _brushUnsung = new();
    private readonly SolidColorBrush _brushUpcoming = new();
    private readonly SolidColorBrush _brushPast = new();
    private readonly SolidColorBrush _brushStatic = new();
    private readonly SolidColorBrush _brushTranslation = new();
    private readonly SolidColorBrush _brushTranslationActive = new();
    private readonly LinearGradientBrush _brushActiveText = new() { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
    private readonly LinearGradientBrush _brushPillBackground = new() { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
    private readonly LinearGradientBrush _brushPillBorder = new() { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
    private readonly LinearGradientBrush _brushBarFill = new() { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
    private readonly SolidColorBrush _brushBarTrack = new();
    private readonly SolidColorBrush _brushBarGlow = new();
    private readonly LinearGradientBrush _brushWipe = new() { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
    private GradientStop _wipeStop0 = new();
    private GradientStop _wipeStop1 = new();
    private GradientStop _wipeStop2 = new();
    private GradientStop _wipeStop3 = new();
    private GradientStop _wipeStop4 = new();
    private Color _accent1;
    private Color _accent2;

    /// <summary>
    /// Returns the current playback position. Polled from the UI thread by the animation timer.
    /// </summary>
    public Func<TimeSpan>? PositionProvider { get; set; }

    public LyricsView()
    {
        InitializeComponent();
        Root.Clip = _clip;

        CreateBrushes();
        ApplyPalette();

        _scrim.Background = _brushScrim;
        Root.Children.Add(_wrapper);
        _wrapper.Children.Add(_scrim);
        _wrapper.Children.Add(_host);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        LayoutUpdated += OnLayoutUpdated;
        ActualThemeChanged += OnActualThemeChanged;
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityPropertyChanged);
    }

    /// <summary>
    /// Sets the lyrics document to display. Pass <see langword="null"/> to clear.
    /// </summary>
    public void SetDocument(LyricsDocument? document)
    {
        _document = document;
        BuildDocument();
        _playEntranceOnSnap = document is { Lines.Count: > 0 } && Visibility == Visibility.Visible;
        UpdateTimerState();
    }

    #region Brushes and theme

    private void CreateBrushes()
    {
        AddStops(_brushScrim, 5);
        AddStops(_brushActiveText, 2);
        AddStops(_brushPillBackground, 3);
        AddStops(_brushPillBorder, 2);
        AddStops(_brushBarFill, 4);
        AddStops(_brushWipe, 5);
        _wipeStop0 = _brushWipe.GradientStops[0];
        _wipeStop1 = _brushWipe.GradientStops[1];
        _wipeStop2 = _brushWipe.GradientStops[2];
        _wipeStop3 = _brushWipe.GradientStops[3];
        _wipeStop4 = _brushWipe.GradientStops[4];
    }

    private static void AddStops(LinearGradientBrush brush, int count)
    {
        for (int i = 0; i < count; i++)
        {
            brush.GradientStops.Add(new GradientStop());
        }
    }

    private static void SetStop(LinearGradientBrush brush, int index, double offset, Color color)
    {
        GradientStop stop = brush.GradientStops[index];
        stop.Offset = offset;
        stop.Color = color;
    }

    private void ApplyPalette()
    {
        // Lyrics always sit on top of media artwork (blurred cover / video), so the palette stays
        // in the "on-media" dark style regardless of the app theme: a dark focus band keeps light
        // text readable even on very bright artwork.
        _accent1 = Color.FromArgb(0xFF, 0x5F, 0xD8, 0xFF);
        _accent2 = Color.FromArgb(0xFF, 0xA7, 0x8B, 0xFF);

        _brushStatic.Color = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
        _brushUnsung.Color = Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);
        _brushUpcoming.Color = Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF);
        _brushPast.Color = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);

        // A soft focus band keeps the lyrics readable on top of bright or busy artwork.
        Color scrimColor = Colors.Black;
        SetStop(_brushScrim, 0, 0.0, WithAlpha(scrimColor, 0x00));
        SetStop(_brushScrim, 1, 0.20, WithAlpha(scrimColor, 0x52));
        SetStop(_brushScrim, 2, 0.5, WithAlpha(scrimColor, 0x9E));
        SetStop(_brushScrim, 3, 0.80, WithAlpha(scrimColor, 0x52));
        SetStop(_brushScrim, 4, 1.0, WithAlpha(scrimColor, 0x00));

        _brushTranslation.Color = Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
        _brushTranslationActive.Color = BlendColor(_accent1, Colors.White, 0.62);

        SetStop(_brushActiveText, 0, 0, _accent1);
        SetStop(_brushActiveText, 1, 1, _accent2);

        SetStop(_brushPillBackground, 0, 0, WithAlpha(_accent1, 0x30));
        SetStop(_brushPillBackground, 1, 0.55, WithAlpha(_accent2, 0x22));
        SetStop(_brushPillBackground, 2, 1, WithAlpha(_accent2, 0x0E));

        SetStop(_brushPillBorder, 0, 0, WithAlpha(_accent1, 0x7A));
        SetStop(_brushPillBorder, 1, 1, WithAlpha(_accent2, 0x3C));

        // Vertical level bar: accent gradient with a luminous leading edge.
        Color tipColor = Colors.White;
        SetStop(_brushBarFill, 0, 0.0, _accent1);
        SetStop(_brushBarFill, 1, 0.55, _accent2);
        SetStop(_brushBarFill, 2, 0.9, BlendColor(_accent2, tipColor, 0.72));
        SetStop(_brushBarFill, 3, 1.0, tipColor);
        _brushBarTrack.Color = WithAlpha(_accent1, 0x3C);
        _brushBarGlow.Color = WithAlpha(_accent2, 0x70);

        SetStop(_brushWipe, 0, 0, _accent1);
        SetStop(_brushWipe, 1, 0, _accent1);
        SetStop(_brushWipe, 2, 0, _accent1);
        SetStop(_brushWipe, 3, 0.035, _brushUnsung.Color);
        SetStop(_brushWipe, 4, 1, _brushUnsung.Color);

        for (int i = 0; i < _lines.Count; i++)
        {
            LineVisual lv = _lines[i];
            lv.Pill.Background = _brushPillBackground;
            lv.Pill.BorderBrush = _brushPillBorder;
            lv.ProgressTrack.Background = _brushBarTrack;
            lv.ProgressFill.Background = _brushBarFill;
            lv.ProgressGlow.Background = _brushBarGlow;
            if (lv.Words is { Count: > 0 })
            {
                RebuildRunBrushes(lv);
            }
        }

        ReapplyHighlights();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyPalette();
    }

    private static Color WithAlpha(Color color, byte alpha)
    {
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private static Color BlendColor(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(255,
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static double EstimateTextWidth(string text)
    {
        double width = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) width += 0.35;
            else if (c >= 0x2E80) width += 1.0;
            else width += 0.56;
        }

        return width;
    }

    #endregion

    #region Build lines

    private void BuildDocument()
    {
        _host.Children.Clear();
        _lines.Clear();
        _activeIndex = -2;
        _metricsReady = false;
        _metricsDirty = true;
        _pendingSnap = true;
        _currentOffsetY = 0;

        if (_wrapperVisual is not null)
        {
            _wrapperVisual.StopAnimation("Translation.Y");
            _wrapperVisual.StopAnimation("Opacity");
            _wrapper.Translation = Vector3.Zero;
            _wrapper.Opacity = 1;
        }

        if (_hostVisual is not null)
        {
            HoldHostOffset(0);
        }

        if (_document is null || _document.Lines.Count == 0)
        {
            _isStatic = false;
            _scrim.Visibility = Visibility.Collapsed;
            return;
        }

        _scrim.Visibility = Visibility.Visible;
        _isStatic = _document.Lines.Count == 1 && !_document.Lines[0].HasWordTiming;

        for (int i = 0; i < _document.Lines.Count; i++)
        {
            LyricLine line = _document.Lines[i];
            bool wordsAvailable = !_isStatic && line.HasWordTiming && !string.IsNullOrWhiteSpace(line.Text);
            bool isEmpty = !wordsAvailable && string.IsNullOrWhiteSpace(line.Text);
            bool hasTranslation = !_isStatic && line.HasTranslation;

            TextBlock text = new()
            {
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = _isStatic ? 20 : BaseFontSize,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = LineMaxWidth,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = false,
                IsHitTestVisible = false
            };

            Run[]? runs = null;
            IReadOnlyList<LyricWord>? words = null;
            if (wordsAvailable)
            {
                words = line.Words;
                runs = new Run[words!.Count];
                for (int w = 0; w < words.Count; w++)
                {
                    Run run = new() { Text = words[w].Text };
                    runs[w] = run;
                    text.Inlines.Add(run);
                }
            }
            else
            {
                text.Text = isEmpty ? "\u266A" : line.Text;
            }

            TextBlock? translation = null;
            if (hasTranslation)
            {
                translation = new TextBlock
                {
                    Text = line.Translation,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = TranslationFontSize,
                    FontWeight = FontWeights.Normal,
                    MaxWidth = LineMaxWidth,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextSelectionEnabled = false,
                    IsHitTestVisible = false,
                    Margin = new Thickness(0, 1, 0, 0)
                };
            }

            // Slim vertical level bar on the left edge of the glass plate (line progress).
            ScaleTransform progressScale = new() { ScaleY = 0 };
            Border progressGlow = new()
            {
                Width = 7,
                CornerRadius = new CornerRadius(3.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = _brushBarGlow,
                Opacity = 0.55
            };
            Border progressFill = new()
            {
                Width = 3,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = _brushBarFill
            };
            Grid progressFillHost = new()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                RenderTransformOrigin = new Point(0.5, 0),
                RenderTransform = progressScale
            };
            progressFillHost.Children.Add(progressGlow);
            progressFillHost.Children.Add(progressFill);

            Border progressTrack = new()
            {
                Width = 3,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = _brushBarTrack
            };

            Grid progress = new()
            {
                Width = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(12, 11, 0, 11),
                Opacity = 0,
                IsHitTestVisible = false
            };
            progress.Children.Add(progressTrack);
            progress.Children.Add(progressFillHost);

            StackPanel inner = new()
            {
                Spacing = 4,
                Padding = new Thickness(30, 5, 30, 8),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            inner.Children.Add(text);
            if (translation is not null)
            {
                inner.Children.Add(translation);
            }

            // The glowing glass plate sits behind the text so it can fade independently of the line.
            Border pill = new()
            {
                CornerRadius = new CornerRadius(20),
                BorderThickness = new Thickness(1),
                Background = _brushPillBackground,
                BorderBrush = _brushPillBorder,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Opacity = 0,
                IsHitTestVisible = false
            };

            Grid lineContainer = new()
            {
                HorizontalAlignment = HorizontalAlignment.Center
            };
            lineContainer.Children.Add(pill);
            lineContainer.Children.Add(progress);
            lineContainer.Children.Add(inner);

            StackPanel root = new()
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(0, 2, 0, 2)
            };
            root.Children.Add(lineContainer);

            LineVisual lv = new()
            {
                Line = line,
                Root = root,
                Pill = pill,
                Text = text,
                TranslationText = translation,
                Progress = progress,
                ProgressTrack = progressTrack,
                ProgressFill = progressFill,
                ProgressGlow = progressGlow,
                ProgressScale = progressScale,
                Runs = runs,
                Words = words,
                IsEmpty = isEmpty
            };
            if (words is { Count: > 0 })
            {
                RebuildRunBrushes(lv);
            }

            // Default (non-active) appearance until the line becomes active.
            Brush defaultBrush = _isStatic ? _brushStatic : _brushUpcoming;
            lv.Text.Foreground = defaultBrush;
            if (translation is not null)
            {
                translation.Foreground = _brushTranslation;
            }

            if (runs is not null)
            {
                for (int r = 0; r < runs.Length; r++)
                {
                    runs[r].Foreground = defaultBrush;
                }
            }

            _lines.Add(lv);
            _host.Children.Add(root);
        }
    }

    private void RebuildRunBrushes(LineVisual lv)
    {
        IReadOnlyList<LyricWord> words = lv.Words!;
        int count = words.Count;
        double[] weights = new double[count];
        double total = 0;
        for (int i = 0; i < count; i++)
        {
            weights[i] = Math.Max(EstimateTextWidth(words[i].Text), 0.1);
            total += weights[i];
        }

        if (total <= 0) total = 1;

        SolidColorBrush[] brushes = new SolidColorBrush[count];
        double cumulative = 0;
        for (int i = 0; i < count; i++)
        {
            double center = (cumulative + weights[i] / 2) / total;
            brushes[i] = new SolidColorBrush(BlendColor(_accent1, _accent2, center));
            cumulative += weights[i];
        }

        lv.RunBrushes = brushes;
    }

    private void ReapplyHighlights()
    {
        for (int i = 0; i < _lines.Count; i++)
        {
            LineVisual lv = _lines[i];
            if (_activeIndex >= 0 && i == _activeIndex)
            {
                lv.WordIndex = -1;
                ApplyActiveHighlight(lv);
            }
            else
            {
                ResetLineHighlight(lv, isPast: _activeIndex >= 0 && i < _activeIndex);
            }
        }
    }

    private void ApplyActiveHighlight(LineVisual lv)
    {
        if (_isStatic)
        {
            lv.Text.Foreground = _brushStatic;
            return;
        }

        if (lv.TranslationText is not null)
        {
            lv.TranslationText.Foreground = _brushTranslationActive;
        }

        if (lv.Words is { Count: > 0 })
        {
            lv.Text.Foreground = _brushUnsung;
            for (int i = 0; i < lv.Runs!.Length; i++)
            {
                lv.Runs[i].Foreground = _brushUnsung;
            }
        }
        else
        {
            // Line-level mode: the whole active line gets the luminous gradient sweep.
            lv.Text.Foreground = _brushActiveText;
        }
    }

    private void ResetLineHighlight(LineVisual lv, bool isPast)
    {
        if (_isStatic) return;

        Brush brush = isPast ? _brushPast : _brushUpcoming;
        lv.Text.Foreground = brush;
        if (lv.TranslationText is not null)
        {
            lv.TranslationText.Foreground = _brushTranslation;
        }

        if (lv.Runs is not null)
        {
            for (int i = 0; i < lv.Runs.Length; i++)
            {
                lv.Runs[i].Foreground = brush;
            }
        }
    }

    #endregion

    #region Layout and metrics

    private static Vector3 ScaleVector(double scale)
    {
        float s = (float)scale;
        return new Vector3(s, s, 1f);
    }

    private static double TargetScale(int bucket)
    {
        return bucket switch
        {
            0 => 1.14,
            1 => 0.90,
            2 => 0.85,
            3 => 0.82,
            4 => 0.80,
            _ => 0.78
        };
    }

    private static double TargetOpacity(int bucket)
    {
        return bucket switch
        {
            0 => 1.0,
            1 => 0.72,
            2 => 0.50,
            3 => 0.30,
            4 => 0.16,
            _ => 0.07
        };
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _clip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        double half = Math.Max(0, e.NewSize.Height / 2);
        _host.Padding = new Thickness(0, half, 0, half);
        _metricsDirty = true;
        _metricsReady = false;
        _pendingSnap = true;
    }

    private bool TryUpdateMetrics()
    {
        if (_lines.Count == 0 || ActualHeight <= 0 || ActualWidth <= 0) return false;

        // Wait until every line has been measured so positions are stable.
        for (int i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Root.ActualHeight <= 0) return false;
        }

        if (!EnsureComposition()) return false;

        double y = _host.Padding.Top;
        for (int i = 0; i < _lines.Count; i++)
        {
            LineVisual lv = _lines[i];
            double height = lv.Root.ActualHeight;
            lv.CenterY = y + height / 2;
            y += height;
            UpdateVisualCenter(lv);
        }

        _metricsReady = true;
        _metricsDirty = false;
        return true;
    }

    private void UpdateVisualCenter(LineVisual lv)
    {
        if (lv.RootVisual is null) return;
        lv.RootVisual.CenterPoint = new Vector3(
            (float)(lv.Root.ActualWidth / 2),
            (float)(lv.Root.ActualHeight / 2),
            0);
    }

    private void OnLayoutUpdated(object? sender, object e)
    {
        if (_document is null || _lines.Count == 0) return;
        if (!EnsureComposition()) return;

        if (_metricsDirty && !_metricsReady)
        {
            TryUpdateMetrics();
        }

        if (_metricsReady && _pendingSnap)
        {
            SnapNow();
        }
    }

    #endregion

    #region Composition helpers

    private bool EnsureComposition()
    {
        if (_compositor is not null) return true;

        try
        {
            _compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
            ElementCompositionPreview.SetIsTranslationEnabled(_host, true);
            ElementCompositionPreview.SetIsTranslationEnabled(_wrapper, true);
            _hostVisual = ElementCompositionPreview.GetElementVisual(_host);
            _wrapperVisual = ElementCompositionPreview.GetElementVisual(_wrapper);
            _easeSmooth = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
            _easeScroll = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

            // The scroll offset lives purely in the composition animation channel. The XAML
            // Translation base value stays at zero: it is applied on top of the animated value,
            // so mixing both would double-count the offset (and permanently shift the lyrics).
            _host.Translation = Vector3.Zero;
        }
        catch (Exception)
        {
            _compositor = null;
            return false;
        }

        for (int i = 0; i < _lines.Count; i++)
        {
            LineVisual lv = _lines[i];
            if (lv.RootVisual is null)
            {
                lv.RootVisual = ElementCompositionPreview.GetElementVisual(lv.Root);
            }
        }

        return true;
    }

    private Visual? EnsureLineVisual(LineVisual lv)
    {
        if (lv.RootVisual is not null) return lv.RootVisual;
        if (!EnsureComposition()) return null;
        lv.RootVisual ??= ElementCompositionPreview.GetElementVisual(lv.Root);
        UpdateVisualCenter(lv);
        return lv.RootVisual;
    }

    private void ScrollToActive(bool animate)
    {
        if (!_metricsReady || _lines.Count == 0) return;
        int focus = _activeIndex >= 0 && _activeIndex < _lines.Count ? _activeIndex : 0;
        double target = ActualHeight / 2 - _lines[focus].CenterY;
        ScrollTo(target, animate);
    }

    private void HoldHostOffset(double offsetY)
    {
        if (_hostVisual is null || _compositor is null) return;
        _currentOffsetY = offsetY;
        ScalarKeyFrameAnimation hold = _compositor.CreateScalarKeyFrameAnimation();
        hold.InsertKeyFrame(0f, (float)offsetY);
        hold.InsertKeyFrame(1f, (float)offsetY);
        hold.Duration = TimeSpan.FromMilliseconds(1);
        _hostVisual.StartAnimation("Translation.Y", hold);
    }

    private void ScrollTo(double targetY, bool animate)
    {
        if (!EnsureComposition() || _hostVisual is null || _compositor is null) return;

        double from = _currentOffsetY;
        double delta = targetY - from;
        _currentOffsetY = targetY;

        ScalarKeyFrameAnimation animation = _compositor.CreateScalarKeyFrameAnimation();
        if (!animate || Math.Abs(delta) < 0.5)
        {
            animation.InsertKeyFrame(0f, (float)targetY);
            animation.InsertKeyFrame(1f, (float)targetY);
            animation.Duration = TimeSpan.FromMilliseconds(1);
        }
        else
        {
            animation.InsertKeyFrame(0f, (float)from);
            animation.InsertKeyFrame(1f, (float)targetY, _easeScroll);
            animation.Duration = TimeSpan.FromMilliseconds(Math.Clamp(340 + Math.Abs(delta) * 0.6, 380, 780));
        }

        _hostVisual.StartAnimation("Translation.Y", animation);
    }

    private void AnimatePill(LineVisual lv, bool show, bool animate)
    {
        if (_isStatic)
        {
            lv.Pill.Opacity = 0;
            return;
        }

        if (!animate)
        {
            lv.Pill.Opacity = show ? 1 : 0;
            return;
        }

        DoubleAnimation animation = new()
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 360 : 220),
            EasingFunction = show ? new CubicEase { EasingMode = EasingMode.EaseOut } : null
        };
        Storyboard storyboard = new();
        Storyboard.SetTarget(animation, lv.Pill);
        Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Children.Add(animation);
        storyboard.Begin();
    }

    private void PlayEntrance()
    {
        if (!EnsureComposition() || _wrapperVisual is null || _compositor is null) return;

        _wrapper.Translation = Vector3.Zero;
        ScalarKeyFrameAnimation offsetAnimation = _compositor.CreateScalarKeyFrameAnimation();
        offsetAnimation.InsertKeyFrame(0f, 18f);
        offsetAnimation.InsertKeyFrame(1f, 0f, _easeSmooth);
        offsetAnimation.Duration = TimeSpan.FromMilliseconds(520);
        _wrapperVisual.StartAnimation("Translation.Y", offsetAnimation);

        _wrapper.Opacity = 1;
        ScalarKeyFrameAnimation opacityAnimation = _compositor.CreateScalarKeyFrameAnimation();
        opacityAnimation.InsertKeyFrame(0f, 0f);
        opacityAnimation.InsertKeyFrame(1f, 1f, _easeSmooth);
        opacityAnimation.Duration = TimeSpan.FromMilliseconds(420);
        _wrapperVisual.StartAnimation("Opacity", opacityAnimation);
    }

    #endregion

    #region State transitions

    private TimeSpan GetPosition()
    {
        try
        {
            return PositionProvider?.Invoke() ?? TimeSpan.Zero;
        }
        catch (Exception)
        {
            return TimeSpan.Zero;
        }
    }

    private void SnapNow()
    {
        if (_document is null || !_metricsReady) return;

        _pendingSnap = false;
        TimeSpan position = GetPosition();
        int index = _document.FindLineIndex(position);
        if (index != _activeIndex)
        {
            TransitionTo(index, animate: false);
        }
        else
        {
            ScrollToActive(animate: false);
        }

        UpdateProgress(position);

        if (_playEntranceOnSnap)
        {
            _playEntranceOnSnap = false;
            PlayEntrance();
        }
    }

    private void TransitionTo(int newIndex, bool animate)
    {
        int old = _activeIndex;
        if (newIndex == old)
        {
            ScrollToActive(animate: false);
            return;
        }

        _activeIndex = newIndex;

        if (old >= 0 && old < _lines.Count)
        {
            LineVisual oldView = _lines[old];
            ResetLineHighlight(oldView, isPast: newIndex > old);
            oldView.Progress.Opacity = 0;
            oldView.ProgressScale.ScaleY = 0;
            oldView.WordIndex = -1;
            AnimatePill(oldView, show: false, animate);
        }

        if (newIndex >= 0 && newIndex < _lines.Count)
        {
            LineVisual newView = _lines[newIndex];
            ApplyActiveHighlight(newView);
            newView.WordIndex = -1;
            newView.ProgressScale.ScaleY = 0;
            newView.Progress.Opacity = _isStatic ? 0 : 1;
            AnimatePill(newView, show: !_isStatic, animate);
        }

        UpdateBuckets(newIndex, animate);

        bool animateScroll = animate && old >= 0 && newIndex >= 0 && Math.Abs(newIndex - old) <= 4;
        ScrollToActive(animateScroll);
    }

    private void UpdateBuckets(int newIndex, bool animate)
    {
        for (int i = 0; i < _lines.Count; i++)
        {
            LineVisual lv = _lines[i];
            int distance;
            if (_isStatic) distance = 0;
            else if (newIndex < 0) distance = i + 1;
            else distance = Math.Abs(i - newIndex);

            int bucket = Math.Min(distance, MaxBucket);
            if (lv.Bucket == bucket) continue;

            bool animateThis = animate && lv.Bucket >= 0;
            lv.Bucket = bucket;
            ApplyLineVisual(lv, bucket, animateThis);
        }
    }

    private void ApplyLineVisual(LineVisual lv, int bucket, bool animate)
    {
        Visual? visual = EnsureLineVisual(lv);
        if (visual is null) return;

        double scale = _isStatic ? 1.0 : TargetScale(bucket);
        double opacity = _isStatic ? 1.0 : TargetOpacity(bucket);
        Vector3 scaleVector = ScaleVector(scale);
        UpdateVisualCenter(lv);

        if (!animate || lv.Root.ActualWidth <= 0)
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = scaleVector;
            visual.Opacity = (float)opacity;
            return;
        }

        ScalarKeyFrameAnimation opacityAnimation = _compositor!.CreateScalarKeyFrameAnimation();
        opacityAnimation.InsertKeyFrame(1f, (float)opacity, _easeSmooth);
        opacityAnimation.Duration = TimeSpan.FromMilliseconds(bucket == 0 ? 420 : 360);
        visual.StartAnimation("Opacity", opacityAnimation);

        Vector3KeyFrameAnimation scaleAnimation = _compositor.CreateVector3KeyFrameAnimation();
        if (bucket == 0)
        {
            // A soft overshoot gives the newly active line a springy pop.
            float overshoot = (float)(scale + 0.035);
            scaleAnimation.InsertKeyFrame(0.62f, new Vector3(overshoot, overshoot, 1f), _easeSmooth);
            scaleAnimation.InsertKeyFrame(1f, scaleVector, _easeSmooth);
            scaleAnimation.Duration = TimeSpan.FromMilliseconds(560);
        }
        else
        {
            scaleAnimation.InsertKeyFrame(1f, scaleVector, _easeSmooth);
            scaleAnimation.Duration = TimeSpan.FromMilliseconds(460);
        }

        visual.StartAnimation("Scale", scaleAnimation);
    }

    #endregion

    #region Playback progress

    private void UpdateProgress(TimeSpan position)
    {
        if (_document is null || _isStatic) return;
        if (_activeIndex < 0 || _activeIndex >= _lines.Count) return;

        LineVisual lv = _lines[_activeIndex];
        long positionMs = (long)position.TotalMilliseconds;
        long lineStartMs = lv.Line.TimestampMs;
        long lineEndMs = GetLineEndMs(_activeIndex);

        bool hasProgress = lineEndMs > lineStartMs;
        double progress = hasProgress
            ? Math.Clamp((positionMs - lineStartMs) / (double)(lineEndMs - lineStartMs), 0, 1)
            : 0;

        double barOpacity = hasProgress ? 1 : 0;
        if (Math.Abs(lv.Progress.Opacity - barOpacity) > 0.001)
        {
            lv.Progress.Opacity = barOpacity;
        }

        lv.ProgressScale.ScaleY = progress;

        if (lv.Words is { Count: > 0 } && lv.Runs is not null)
        {
            UpdateWordHighlight(lv, position);
        }
    }

    private long GetLineEndMs(int index)
    {
        LyricLine line = _lines[index].Line;
        if (line.Words is { Count: > 0 } words)
        {
            long lastEnd = words[^1].EndMs;
            if (lastEnd > line.TimestampMs) return lastEnd;
        }

        if (_document is not null && index + 1 < _document.Lines.Count)
        {
            return _document.Lines[index + 1].TimestampMs;
        }

        return line.TimestampMs + 4000;
    }

    private void UpdateWordHighlight(LineVisual lv, TimeSpan position)
    {
        IReadOnlyList<LyricWord> words = lv.Words!;
        Run[] runs = lv.Runs!;
        SolidColorBrush[] colors = lv.RunBrushes!;

        int wordIndex = -1;
        for (int i = 0; i < words.Count; i++)
        {
            if (words[i].Start <= position)
            {
                wordIndex = i;
            }
            else
            {
                break;
            }
        }

        double fraction = 0;
        if (wordIndex >= 0)
        {
            LyricWord word = words[wordIndex];
            long span = word.EndMs - word.StartMs;
            if (span <= 0)
            {
                fraction = position >= word.Start ? 1 : 0;
            }
            else
            {
                fraction = Math.Clamp((position - word.Start).TotalMilliseconds / span, 0, 1);
            }
        }

        int previous = lv.WordIndex;
        if (wordIndex != previous)
        {
            if (wordIndex == previous + 1 && previous >= 0)
            {
                // Sequential step: the previous word is finished, the next one begins.
                runs[previous].Foreground = colors[previous];
                runs[wordIndex].Foreground = _brushWipe;
            }
            else
            {
                // Jump (seek, initial paint, backwards): repaint deterministically.
                for (int i = 0; i < runs.Length; i++)
                {
                    runs[i].Foreground = i < wordIndex
                        ? colors[i]
                        : (i == wordIndex ? _brushWipe : _brushUnsung);
                }
            }

            if (wordIndex >= 0)
            {
                Color wordColor = colors[wordIndex].Color;
                _wipeStop0.Color = wordColor;
                _wipeStop1.Color = wordColor;
                _wipeStop2.Color = BlendColor(wordColor, Colors.White, 0.55);
                _wipeStop3.Color = _brushUnsung.Color;
                _wipeStop4.Color = _brushUnsung.Color;
            }

            lv.WordIndex = wordIndex;
        }

        if (wordIndex >= 0)
        {
            double edge = Math.Clamp(fraction, 0, 1);
            _wipeStop0.Offset = 0;
            _wipeStop1.Offset = Math.Clamp(edge - 0.35, 0, 1);
            _wipeStop2.Offset = edge;
            _wipeStop3.Offset = Math.Min(1, edge + 0.035);
            _wipeStop4.Offset = 1;
        }
    }

    #endregion

    #region Timer and lifetime

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        EnsureComposition();
        _metricsDirty = true;
        _metricsReady = false;
        _pendingSnap = true;
        UpdateTimerState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _timer?.Stop();
    }

    private void OnVisibilityPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (Visibility == Visibility.Visible)
        {
            _metricsDirty = true;
            _metricsReady = false;
            _pendingSnap = true;
            _playEntranceOnSnap = _document is { Lines.Count: > 0 };
            UpdateTimerState();
        }
        else
        {
            _timer?.Stop();
        }
    }

    private void UpdateTimerState()
    {
        if (_isLoaded && Visibility == Visibility.Visible && _document is { Lines.Count: > 0 })
        {
            if (_timer is null)
            {
                DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();
                if (queue is null) return;

                _timer = queue.CreateTimer();
                _timer.Interval = TimeSpan.FromMilliseconds(TimerIntervalMs);
                _timer.IsRepeating = true;
                _timer.Tick += OnTimerTick;
            }

            if (!_timer.IsRunning)
            {
                _timer.Start();
            }
        }
        else
        {
            _timer?.Stop();
        }
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_document is null || _document.Lines.Count == 0 || Visibility != Visibility.Visible) return;

        if (!_metricsReady)
        {
            if (!_metricsDirty && _pendingSnap)
            {
                _metricsDirty = true;
            }

            if (_metricsDirty && !TryUpdateMetrics()) return;
            if (!_metricsReady) return;
        }

        if (_pendingSnap)
        {
            SnapNow();
            return;
        }

        TimeSpan position = GetPosition();
        int index = _document.FindLineIndex(position);
        if (index != _activeIndex)
        {
            TransitionTo(index, animate: true);
        }

        UpdateProgress(position);
    }

    #endregion

    private sealed class LineVisual
    {
        public required LyricLine Line { get; init; }
        public required StackPanel Root { get; init; }
        public required Border Pill { get; init; }
        public required TextBlock Text { get; init; }
        public TextBlock? TranslationText { get; init; }
        public required Grid Progress { get; init; }
        public required Border ProgressTrack { get; init; }
        public required Border ProgressFill { get; init; }
        public required Border ProgressGlow { get; init; }
        public required ScaleTransform ProgressScale { get; init; }
        public required bool IsEmpty { get; init; }
        public Run[]? Runs { get; init; }
        public IReadOnlyList<LyricWord>? Words { get; init; }
        public SolidColorBrush[]? RunBrushes { get; set; }
        public Visual? RootVisual { get; set; }
        public int Bucket { get; set; } = -1;
        public int WordIndex { get; set; } = -1;
        public double CenterY { get; set; }
    }
}
