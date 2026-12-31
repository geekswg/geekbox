using System;
using System.Collections.Generic;
using System.Numerics;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Screenbox.Core.Contexts;
using Screenbox.Core.Messages;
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

namespace Screenbox.Controls;

/// <summary>
/// Animated synchronized lyrics view.
/// Lines scroll vertically with a spring-like ease and stay centered on the active line.
/// When the lyrics document carries per-word timing (Enhanced LRC / YRC) the active line
/// switches to word-by-word karaoke highlighting automatically; otherwise it falls back
/// to line-level highlighting. In both modes the sung part of the active line fills from
/// left to right with a luminous color sweep and a glowing leading edge. Bilingual
/// documents show the translation under the original line. The control has no background,
/// border or scrim of its own so it blends directly into the player page.
/// </summary>
public sealed partial class LyricsView : UserControl
{
    private const double LineMaxWidth = 560;
    private const double DefaultFontSize = 25;
    private const int MaxBucket = 5;
    private const int TimerIntervalMs = 16;
    private const double SmoothTauMs = 55;
    private const double SmoothSnapMs = 500;
    private const double GapSettleDelayMs = 140;
    private const double GapFadeOpacity = 0.86;

    private readonly RectangleGeometry _clip = new();
    private readonly Grid _wrapper = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch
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
    private double _smoothMs;
    private bool _hasSmooth;
    private long _lastTickMs;
    private int _lyricsOffsetMs;
    private int _gapFadedIndex = -1;
    private int _lineAnimation;

    private DispatcherQueueTimer? _timer;
    private Compositor? _compositor;
    private Visual? _hostVisual;
    private Visual? _wrapperVisual;
    private CubicBezierEasingFunction? _easeSmooth;
    private CubicBezierEasingFunction? _easeScroll;

    // Shared brushes. Objects are created once and only their colors are mutated on theme changes.
    private readonly SolidColorBrush _brushUnsung = new();
    private readonly SolidColorBrush _brushUpcoming = new();
    private readonly SolidColorBrush _brushPast = new();
    private readonly SolidColorBrush _brushStatic = new();
    private readonly SolidColorBrush _brushTranslation = new();
    private readonly SolidColorBrush _brushTranslationActive = new();
    private readonly SolidColorBrush _brushShadowDrop = new();
    private readonly SolidColorBrush _brushShadowEdge = new();
    private readonly LinearGradientBrush _brushWipe = new() { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
    private GradientStop _wipeStop0 = new();
    private GradientStop _wipeStop1 = new();
    private GradientStop _wipeStop2 = new();
    private GradientStop _wipeStop3 = new();
    private GradientStop _wipeStop4 = new();
    private Color _accent1;
    private Color _accent2;
    private double _baseFontSize = DefaultFontSize;
    private double _translationFontSize = DefaultFontSize * 0.68;
    private bool _showTranslation = true;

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

        Root.Children.Add(_wrapper);
        _wrapper.Children.Add(_host);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        LayoutUpdated += OnLayoutUpdated;
        ActualThemeChanged += OnActualThemeChanged;
        PlayerSettingsContext settings = Ioc.Default.GetRequiredService<PlayerSettingsContext>();
        _lyricsOffsetMs = settings.LyricsOffsetMs;
        _lineAnimation = settings.LyricsAnimation;
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityPropertyChanged);
        WeakReferenceMessenger.Default.Register<SettingChangedMessage<PlayerSettingsContext, bool>>(this, (_, m) =>
        {
            if (m.PropertyName is nameof(PlayerSettingsContext.ShowLyricsTranslation))
            {
                SetAppearance(m.Context.LyricsFontSize, m.Context.ShowLyricsTranslation);
            }
        });
        WeakReferenceMessenger.Default.Register<SettingChangedMessage<PlayerSettingsContext, int>>(this, (_, m) =>
        {
            if (m.PropertyName is nameof(PlayerSettingsContext.LyricsFontSize))
            {
                SetAppearance(m.Context.LyricsFontSize, m.Context.ShowLyricsTranslation);
            }
            else if (m.PropertyName is nameof(PlayerSettingsContext.LyricsOffsetMs))
            {
                _lyricsOffsetMs = m.NewValue;
            }
            else if (m.PropertyName is nameof(PlayerSettingsContext.LyricsAnimation))
            {
                _lineAnimation = Math.Clamp(m.NewValue, 0, 4);
            }
        });
    }

    /// <summary>
    /// Applies user-adjustable lyrics appearance without rebuilding the active line state.
    /// </summary>
    public void SetAppearance(int fontSize, bool showTranslation)
    {
        _baseFontSize = Math.Clamp(fontSize, 18, 44);
        _translationFontSize = Math.Max(13, _baseFontSize * 0.68);
        _showTranslation = showTranslation;

        for (int i = 0; i < _lines.Count; i++)
        {
            LineVisual lv = _lines[i];
            double mainSize = _isStatic ? Math.Min(_baseFontSize, 22) : _baseFontSize;
            lv.Text.FontSize = mainSize;
            if (lv.MainShadows is not null)
            {
                for (int s = 0; s < lv.MainShadows.Count; s++)
                {
                    lv.MainShadows[s].FontSize = mainSize;
                }
            }

            if (lv.TranslationText is not null)
            {
                lv.TranslationText.FontSize = _translationFontSize;
                lv.TranslationText.Visibility = showTranslation ? Visibility.Visible : Visibility.Collapsed;
            }

            if (lv.TranslationShadows is not null)
            {
                for (int s = 0; s < lv.TranslationShadows.Count; s++)
                {
                    lv.TranslationShadows[s].FontSize = _translationFontSize;
                    lv.TranslationShadows[s].Visibility = showTranslation ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }

        _metricsDirty = true;
        InvalidateMeasure();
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
        // Lyrics float directly on the player's own blurred artwork / dark background with
        // no scrim, border or capsule of their own. Readability comes from brighter type plus
        // layered dark shadows behind every glyph, so lines stay crisp on both bright and dark
        // artwork without boxing the lyrics in.
        _accent1 = Color.FromArgb(0xFF, 0x6F, 0xE0, 0xFF);
        _accent2 = Color.FromArgb(0xFF, 0xB1, 0x93, 0xFF);

        _brushShadowDrop.Color = Color.FromArgb(0xCC, 0x02, 0x04, 0x0C);
        _brushShadowEdge.Color = Color.FromArgb(0xD6, 0x02, 0x04, 0x0C);

        _brushStatic.Color = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        _brushUnsung.Color = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        _brushUpcoming.Color = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
        _brushPast.Color = Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);

        _brushTranslation.Color = Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF);
        _brushTranslationActive.Color = BlendColor(_accent1, Colors.White, 0.60);

        SetStop(_brushWipe, 0, 0, _accent1);
        SetStop(_brushWipe, 1, 0, _accent1);
        SetStop(_brushWipe, 2, 0, _accent1);
        SetStop(_brushWipe, 3, 0.035, _brushUnsung.Color);
        SetStop(_brushWipe, 4, 1, _brushUnsung.Color);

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

    /// <summary>
    /// Splits a plain lyric line into small tokens so the color fill can sweep across it in
    /// reading order regardless of how the text wraps. CJK characters and emoji become single
    /// tokens while Latin words (with their trailing spaces) stay together.
    /// </summary>
    private static string[] TokenizeLine(string text)
    {
        List<string> tokens = [];
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                int start = i;
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                string whitespace = text.Substring(start, i - start);
                if (tokens.Count > 0) tokens[^1] += whitespace;
                else tokens.Add(whitespace);
                continue;
            }

            if (c >= 0x2E80 || char.IsSurrogate(c))
            {
                int length = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                tokens.Add(text.Substring(i, length));
                i += length;
                continue;
            }

            int wordStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] < 0x2E80 && !char.IsSurrogate(text[i]))
            {
                i++;
            }

            tokens.Add(text.Substring(wordStart, i - wordStart));
        }

        if (tokens.Count == 0) tokens.Add(text);
        return tokens.ToArray();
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
        _gapFadedIndex = -1;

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
            return;
        }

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
                FontSize = _isStatic ? Math.Min(_baseFontSize, 22) : _baseFontSize,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = LineMaxWidth,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = false,
                IsHitTestVisible = false
            };

            Run[]? runs = null;
            IReadOnlyList<LyricWord>? words = null;
            string[]? tokens = null;
            if (wordsAvailable)
            {
                words = line.Words;
                tokens = new string[words!.Count];
                for (int w = 0; w < words.Count; w++)
                {
                    tokens[w] = words[w].Text;
                }
            }
            else if (!_isStatic)
            {
                tokens = TokenizeLine(isEmpty ? "\u266A" : line.Text);
            }

            string mainText = isEmpty ? "\u266A" : line.Text;
            if (tokens is not null)
            {
                runs = new Run[tokens.Length];
                for (int w = 0; w < tokens.Length; w++)
                {
                    Run run = new() { Text = tokens[w] };
                    runs[w] = run;
                    text.Inlines.Add(run);
                }
            }
            else
            {
                text.Text = mainText;
            }

            // Multi-directional dark halo + soft drop shadow behind every glyph. The previous
            // single zero-offset shadow was hidden behind the text and did almost nothing,
            // leaving lyrics hard to read on bright or busy album art. No box or scrim is added.
            List<TextBlock> mainShadows = CreateShadowStack(mainText, text.FontSize, FontWeights.SemiBold, true, false);
            Grid mainLayer = new()
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            for (int s = 0; s < mainShadows.Count; s++)
            {
                mainLayer.Children.Add(mainShadows[s]);
            }

            mainLayer.Children.Add(text);

            TextBlock? translation = null;
            List<TextBlock>? translationShadows = null;
            if (hasTranslation)
            {
                translation = new TextBlock
                {
                    Text = line.Translation,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = _translationFontSize,
                    FontWeight = FontWeights.Normal,
                    Visibility = _showTranslation ? Visibility.Visible : Visibility.Collapsed,
                    MaxWidth = LineMaxWidth,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextSelectionEnabled = false,
                    IsHitTestVisible = false
                };
                translationShadows = CreateShadowStack(line.Translation!, _translationFontSize, FontWeights.Normal, _showTranslation, true);
            }

            StackPanel inner = new()
            {
                Spacing = 4,
                Padding = new Thickness(20, 6, 20, 6),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            inner.Children.Add(mainLayer);
            if (translation is not null)
            {
                Grid translationLayer = new()
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (translationShadows is not null)
                {
                    for (int s = 0; s < translationShadows.Count; s++)
                    {
                        translationLayer.Children.Add(translationShadows[s]);
                    }
                }

                translationLayer.Children.Add(translation);
                inner.Children.Add(translationLayer);
            }

            Grid lineContainer = new()
            {
                HorizontalAlignment = HorizontalAlignment.Center
            };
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
                Content = lineContainer,
                Text = text,
                MainShadows = mainShadows,
                TranslationText = translation,
                TranslationShadows = translationShadows,
                Runs = runs,
                Words = words,
                IsEmpty = isEmpty
            };
            BuildTokenMetrics(lv);
            if (runs is not null)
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

    private List<TextBlock> CreateShadowStack(string text, double fontSize, FontWeight weight, bool visible, bool compact)
    {
        List<TextBlock> shadows = compact
            ? [
                CreateShadowText(text, fontSize, weight, -1.2, 0, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 1.2, 0, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 0, 0.6, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 0, 2.4, _brushShadowDrop)
            ]
            : [
                CreateShadowText(text, fontSize, weight, -1.5, 0, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 1.5, 0, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 0, -1.7, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 0, 1.7, _brushShadowEdge),
                CreateShadowText(text, fontSize, weight, 0, 3.4, _brushShadowDrop),
                CreateShadowText(text, fontSize, weight, 0, 5.5, _brushShadowDrop)
            ];
        if (!visible)
        {
            for (int i = 0; i < shadows.Count; i++)
            {
                shadows[i].Visibility = Visibility.Collapsed;
            }
        }

        return shadows;
    }

    private static TextBlock CreateShadowText(string text, double fontSize, FontWeight weight, double offsetX, double offsetY, SolidColorBrush brush)
    {
        TextBlock shadow = new()
        {
            Text = text,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = fontSize,
            FontWeight = weight,
            MaxWidth = LineMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = false,
            IsHitTestVisible = false,
            Foreground = brush
        };

        if (offsetX != 0 || offsetY != 0)
        {
            shadow.RenderTransform = new TranslateTransform { X = offsetX, Y = offsetY };
        }

        return shadow;
    }

    private static void BuildTokenMetrics(LineVisual lv)
    {
        if (lv.Runs is null) return;

        int count = lv.Runs.Length;
        double[] weights = new double[count];
        double[] cumulative = new double[count + 1];
        for (int i = 0; i < count; i++)
        {
            double weight = Math.Max(EstimateTextWidth(lv.Runs[i].Text), 0.1);
            weights[i] = weight;
            cumulative[i + 1] = cumulative[i] + weight;
        }

        lv.TokenWeights = weights;
        lv.TokenCum = cumulative;
    }

    private void RebuildRunBrushes(LineVisual lv)
    {
        double[] weights = lv.TokenWeights!;
        double[] cumulative = lv.TokenCum!;
        int count = weights.Length;
        double total = cumulative[count];
        if (total <= 0) total = 1;

        SolidColorBrush[] brushes = new SolidColorBrush[count];
        for (int i = 0; i < count; i++)
        {
            double center = (cumulative[i] + weights[i] / 2) / total;
            brushes[i] = new SolidColorBrush(BlendColor(_accent1, _accent2, center));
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

        // The whole line waits in the unsung color; the first progress update paints the
        // left-to-right color fill over its tokens.
        lv.TokenIndex = -1;
        lv.Text.Foreground = _brushUnsung;
        if (lv.Runs is not null)
        {
            for (int i = 0; i < lv.Runs.Length; i++)
            {
                lv.Runs[i].Foreground = _brushUnsung;
            }
        }
    }

    private void ResetLineHighlight(LineVisual lv, bool isPast)
    {
        if (_isStatic) return;

        Brush brush = isPast ? _brushPast : _brushUpcoming;
        lv.TokenIndex = -1;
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
            0 => 1.16,
            1 => 0.94,
            2 => 0.89,
            3 => 0.86,
            4 => 0.84,
            _ => 0.82
        };
    }

    private static double TargetOpacity(int bucket)
    {
        return bucket switch
        {
            0 => 1.0,
            1 => 0.92,
            2 => 0.78,
            3 => 0.62,
            4 => 0.48,
            _ => 0.36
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
        if (lv.RootVisual is not null)
        {
            lv.RootVisual.CenterPoint = new Vector3(
                (float)(lv.Root.ActualWidth / 2),
                (float)(lv.Root.ActualHeight / 2),
                0);
        }

        if (lv.ContentVisual is not null && lv.Content.ActualWidth > 0)
        {
            lv.ContentVisual.CenterPoint = new Vector3(
                (float)(lv.Content.ActualWidth / 2),
                (float)(lv.Content.ActualHeight / 2),
                0);
        }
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

            if (lv.ContentVisual is null)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(lv.Content, true);
                lv.ContentVisual = ElementCompositionPreview.GetElementVisual(lv.Content);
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

    private Visual? EnsureContentVisual(LineVisual lv)
    {
        if (lv.ContentVisual is not null) return lv.ContentVisual;
        if (!EnsureComposition()) return null;
        ElementCompositionPreview.SetIsTranslationEnabled(lv.Content, true);
        lv.ContentVisual ??= ElementCompositionPreview.GetElementVisual(lv.Content);
        UpdateVisualCenter(lv);
        return lv.ContentVisual;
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

    /// <summary>
    /// Plays the user-selected line-switch animation on the inner content visual so it never
    /// conflicts with the bucket Scale/Opacity animations running on the outer line visual.
    /// Animation styles: 0 = flip, 1 = slide up, 2 = zoom, 3 = bounce, 4 = fade.
    /// </summary>
    private void PlayLineTransition(LineVisual lv)
    {
        if (_isStatic || !EnsureComposition() || _compositor is null) return;
        Visual? visual = EnsureContentVisual(lv);
        if (visual is null || lv.Content.ActualWidth <= 0) return;

        UpdateVisualCenter(lv);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation.Y");
        visual.StopAnimation("RotationAngleInDegrees");
        visual.RotationAxis = new Vector3(1f, 0f, 0f);
        visual.Opacity = 1f;
        visual.Scale = Vector3.One;
        visual.RotationAngleInDegrees = 0f;
        // The XAML translation is the base value the composition channel is added onto; it must
        // stay at zero so every new transition starts from a clean state.
        lv.Content.Translation = Vector3.Zero;

        switch (_lineAnimation)
        {
            case 1:
                PlaySlideTransition(visual);
                break;
            case 2:
                PlayZoomTransition(visual);
                break;
            case 3:
                PlayBounceTransition(visual);
                break;
            case 4:
                PlayFadeTransition(visual);
                break;
            default:
                PlayFlipTransition(visual);
                break;
        }
    }

    private void PlayFlipTransition(Visual visual)
    {
        ScalarKeyFrameAnimation rotation = _compositor!.CreateScalarKeyFrameAnimation();
        rotation.InsertKeyFrame(0f, 82f);
        rotation.InsertKeyFrame(0.58f, -7f, _easeSmooth);
        rotation.InsertKeyFrame(1f, 0f, _easeSmooth);
        rotation.Duration = TimeSpan.FromMilliseconds(560);
        visual.StartAnimation("RotationAngleInDegrees", rotation);

        ScalarKeyFrameAnimation opacity = _compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, 0.1f);
        opacity.InsertKeyFrame(1f, 1f, _easeSmooth);
        opacity.Duration = TimeSpan.FromMilliseconds(300);
        visual.StartAnimation("Opacity", opacity);

        ScalarKeyFrameAnimation lift = _compositor.CreateScalarKeyFrameAnimation();
        lift.InsertKeyFrame(0f, 14f);
        lift.InsertKeyFrame(1f, 0f, _easeSmooth);
        lift.Duration = TimeSpan.FromMilliseconds(420);
        visual.StartAnimation("Translation.Y", lift);
    }

    private void PlaySlideTransition(Visual visual)
    {
        ScalarKeyFrameAnimation slide = _compositor!.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0f, 30f);
        slide.InsertKeyFrame(1f, 0f, _easeSmooth);
        slide.Duration = TimeSpan.FromMilliseconds(460);
        visual.StartAnimation("Translation.Y", slide);

        ScalarKeyFrameAnimation opacity = _compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, 0f);
        opacity.InsertKeyFrame(1f, 1f, _easeSmooth);
        opacity.Duration = TimeSpan.FromMilliseconds(260);
        visual.StartAnimation("Opacity", opacity);
    }

    private void PlayZoomTransition(Visual visual)
    {
        Vector3KeyFrameAnimation zoom = _compositor!.CreateVector3KeyFrameAnimation();
        zoom.InsertKeyFrame(0f, ScaleVector(0.78));
        zoom.InsertKeyFrame(0.62f, ScaleVector(1.06), _easeSmooth);
        zoom.InsertKeyFrame(1f, Vector3.One, _easeSmooth);
        zoom.Duration = TimeSpan.FromMilliseconds(520);
        visual.StartAnimation("Scale", zoom);

        ScalarKeyFrameAnimation opacity = _compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, 0f);
        opacity.InsertKeyFrame(1f, 1f, _easeSmooth);
        opacity.Duration = TimeSpan.FromMilliseconds(220);
        visual.StartAnimation("Opacity", opacity);
    }

    private void PlayBounceTransition(Visual visual)
    {
        ScalarKeyFrameAnimation bounce = _compositor!.CreateScalarKeyFrameAnimation();
        bounce.InsertKeyFrame(0f, 38f);
        bounce.InsertKeyFrame(0.45f, -9f, _easeSmooth);
        bounce.InsertKeyFrame(0.68f, 5f, _easeSmooth);
        bounce.InsertKeyFrame(0.84f, -2f, _easeSmooth);
        bounce.InsertKeyFrame(1f, 0f, _easeSmooth);
        bounce.Duration = TimeSpan.FromMilliseconds(680);
        visual.StartAnimation("Translation.Y", bounce);

        ScalarKeyFrameAnimation opacity = _compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, 0f);
        opacity.InsertKeyFrame(1f, 1f, _easeSmooth);
        opacity.Duration = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Opacity", opacity);
    }

    private void PlayFadeTransition(Visual visual)
    {
        ScalarKeyFrameAnimation opacity = _compositor!.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, 0f);
        opacity.InsertKeyFrame(1f, 1f, _easeSmooth);
        opacity.Duration = TimeSpan.FromMilliseconds(380);
        visual.StartAnimation("Opacity", opacity);

        Vector3KeyFrameAnimation scale = _compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0f, ScaleVector(0.94));
        scale.InsertKeyFrame(1f, Vector3.One, _easeSmooth);
        scale.Duration = TimeSpan.FromMilliseconds(420);
        visual.StartAnimation("Scale", scale);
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

    private TimeSpan GetAdjustedPosition()
    {
        TimeSpan raw = GetPosition();
        if (_lyricsOffsetMs == 0) return raw;
        TimeSpan adjusted = raw + TimeSpan.FromMilliseconds(_lyricsOffsetMs);
        return adjusted < TimeSpan.Zero ? TimeSpan.Zero : adjusted;
    }

    private void SnapNow()
    {
        if (_document is null || !_metricsReady) return;

        _pendingSnap = false;
        TimeSpan position = GetAdjustedPosition();
        ResetSmooth(position);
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

    private void ResetSmooth(TimeSpan position)
    {
        _smoothMs = position.TotalMilliseconds;
        _hasSmooth = true;
        _lastTickMs = 0;
    }

    /// <summary>
    /// The player clock arrives in coarse steps (VLC reports roughly every 250 ms). Easing the
    /// displayed clock toward it turns those steps into a continuous sweep for the color fill.
    /// Large jumps (seek, track change) snap immediately.
    /// </summary>
    private TimeSpan SmoothPosition(TimeSpan raw)
    {
        long now = Environment.TickCount64;
        double dt = _lastTickMs == 0 ? TimerIntervalMs : Math.Clamp(now - _lastTickMs, 1, 120);
        _lastTickMs = now;

        double target = raw.TotalMilliseconds;
        if (!_hasSmooth || Math.Abs(target - _smoothMs) > SmoothSnapMs)
        {
            _smoothMs = target;
            _hasSmooth = true;
        }
        else
        {
            double alpha = 1 - Math.Exp(-dt / SmoothTauMs);
            _smoothMs += (target - _smoothMs) * alpha;
            if (Math.Abs(target - _smoothMs) > SmoothSnapMs) _smoothMs = target;
        }

        return TimeSpan.FromMilliseconds(_smoothMs);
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
        _gapFadedIndex = -1;

        if (old >= 0 && old < _lines.Count)
        {
            LineVisual oldView = _lines[old];
            ResetLineHighlight(oldView, isPast: newIndex > old);
        }

        if (newIndex >= 0 && newIndex < _lines.Count)
        {
            LineVisual newView = _lines[newIndex];
            ApplyActiveHighlight(newView);
            if (animate)
            {
                PlayLineTransition(newView);
            }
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
        if (lv.Runs is null) return;

        long positionMs = (long)position.TotalMilliseconds;
        long lineStartMs = lv.Line.TimestampMs;
        long lineEndMs = _document.GetSungEndMs(_activeIndex);
        long nextLineStartMs = _activeIndex + 1 < _document.Lines.Count
            ? _document.Lines[_activeIndex + 1].TimestampMs
            : long.MaxValue;

        // A long pause after this line is an instrumental break: the line has already been sung,
        // so freeze the highlight at 100% and gently settle it instead of stretching the last
        // word or sweeping across the entire silence.
        bool hasInstrumentalGap = nextLineStartMs - lineEndMs >= LyricsDocument.InstrumentalGapThresholdMs;
        bool settled = hasInstrumentalGap && positionMs >= lineEndMs + GapSettleDelayMs;
        double progress = lineEndMs > lineStartMs
            ? Math.Clamp((positionMs - lineStartMs) / (double)(lineEndMs - lineStartMs), 0, 1)
            : 0;

        if (lv.Words is { Count: > 0 })
        {
            UpdateWordHighlight(lv, position, settled);
        }
        else
        {
            UpdateTokenHighlight(lv, progress, settled);
        }

        UpdateGapFade(_activeIndex, settled);
    }

    private void UpdateGapFade(int index, bool settled)
    {
        if (settled)
        {
            if (_gapFadedIndex == index) return;
            _gapFadedIndex = index;
            AnimateActiveOpacity(index, GapFadeOpacity);
        }
        else if (_gapFadedIndex >= 0)
        {
            int previous = _gapFadedIndex;
            _gapFadedIndex = -1;
            AnimateActiveOpacity(previous, 1.0);
        }
    }

    private void AnimateActiveOpacity(int index, double opacity)
    {
        if (index < 0 || index >= _lines.Count || _compositor is null) return;
        Visual? visual = EnsureLineVisual(_lines[index]);
        if (visual is null) return;

        ScalarKeyFrameAnimation animation = _compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1f, (float)opacity, _easeSmooth);
        animation.Duration = TimeSpan.FromMilliseconds(420);
        visual.StartAnimation("Opacity", animation);
    }

    /// <summary>
    /// Sets up the shared wipe brush for the token currently being sung. Everything left of the
    /// edge is filled with the token color brightening toward a luminous leading edge, while
    /// everything to the right stays in the unsung color.
    /// </summary>
    private void UpdateWipeBrush(Color tokenColor, double edge, bool settled = false)
    {
        edge = Math.Clamp(edge, 0, 1);
        _wipeStop0.Color = tokenColor;
        _wipeStop1.Color = tokenColor;
        // Remove the moving white leading edge once the line is finished and the song is
        // paused in an instrumental break, so no sweep appears to keep crawling.
        _wipeStop2.Color = settled ? tokenColor : BlendColor(tokenColor, Colors.White, 0.62);
        _wipeStop3.Color = _brushUnsung.Color;
        _wipeStop4.Color = _brushUnsung.Color;
        _wipeStop0.Offset = 0;
        _wipeStop1.Offset = Math.Clamp(edge - 0.30, 0, 1);
        _wipeStop2.Offset = edge;
        _wipeStop3.Offset = Math.Min(1, edge + 0.045);
        _wipeStop4.Offset = 1;
    }

    private void UpdateWordHighlight(LineVisual lv, TimeSpan position, bool settled)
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

        int previous = lv.TokenIndex;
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

            lv.TokenIndex = wordIndex;
        }

        if (wordIndex >= 0)
        {
            UpdateWipeBrush(colors[wordIndex].Color, fraction, settled);
        }
    }

    /// <summary>
    /// Line-level fill for plain (non word-timed) lyrics. Progress is mapped onto the estimated
    /// widths of the line's tokens; finished tokens keep their solid accent color, the token
    /// under the play head is wiped with the luminous edge, and later tokens stay unsung.
    /// </summary>
    private void UpdateTokenHighlight(LineVisual lv, double progress, bool settled)
    {
        Run[] runs = lv.Runs!;
        SolidColorBrush[] colors = lv.RunBrushes!;
        double[] weights = lv.TokenWeights!;
        double[] cumulative = lv.TokenCum!;
        int count = runs.Length;
        double total = cumulative[count];
        if (total <= 0) return;

        progress = Math.Clamp(progress, 0, 1);
        int tokenIndex;
        double fraction = 0;
        if (progress <= 0)
        {
            tokenIndex = -1;
        }
        else if (progress >= 1)
        {
            tokenIndex = count;
        }
        else
        {
            double pos = progress * total;
            tokenIndex = 0;
            while (tokenIndex < count - 1 && pos >= cumulative[tokenIndex + 1])
            {
                tokenIndex++;
            }

            double span = weights[tokenIndex];
            fraction = span > 0 ? Math.Clamp((pos - cumulative[tokenIndex]) / span, 0, 1) : 1;
        }

        if (tokenIndex != lv.TokenIndex)
        {
            for (int i = 0; i < count; i++)
            {
                runs[i].Foreground = i < tokenIndex
                    ? colors[i]
                    : (i == tokenIndex ? _brushWipe : _brushUnsung);
            }

            lv.TokenIndex = tokenIndex;
        }

        if (tokenIndex >= 0 && tokenIndex < count)
        {
            UpdateWipeBrush(colors[tokenIndex].Color, fraction, settled);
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

        TimeSpan position = SmoothPosition(GetAdjustedPosition());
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
        public required Grid Content { get; init; }
        public required TextBlock Text { get; init; }
        public IReadOnlyList<TextBlock>? MainShadows { get; init; }
        public TextBlock? TranslationText { get; init; }
        public IReadOnlyList<TextBlock>? TranslationShadows { get; init; }
        public required bool IsEmpty { get; init; }
        public Run[]? Runs { get; init; }
        public IReadOnlyList<LyricWord>? Words { get; init; }
        public double[]? TokenWeights { get; set; }
        public double[]? TokenCum { get; set; }
        public SolidColorBrush[]? RunBrushes { get; set; }
        public Visual? RootVisual { get; set; }
        public Visual? ContentVisual { get; set; }
        public int Bucket { get; set; } = -1;
        public int TokenIndex { get; set; } = -1;
        public double CenterY { get; set; }
    }
}
