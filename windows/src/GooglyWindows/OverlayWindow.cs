using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using GooglyProtocol;
using GooglyRealtime;

namespace GooglyWindows;

/// <summary>
/// The M3 overlay: a click-through, transparent, topmost window over the whole main
/// screen that shows the googly-eyed cursor character. Port of <c>CursorOverlay</c> +
/// <c>CursorView</c> + <c>TeardropLayer</c> in Mac/CursorOverlay.swift.
///
/// The window itself is fitted to the screen once and never moves or resizes while
/// visible (the M2.17 ghost-free lesson); the character inside it is positioned purely
/// with render transforms, and its body art is cached (<see cref="BitmapCache"/>) so
/// per-frame work is transform-and-opacity only. The M2 caption bubble stays in its own
/// window until the M3.3 choreography moves it in here.
/// </summary>
public sealed class OverlayWindow : Window
{
    private readonly PhoneServer _server;
    private readonly HostSettings _settings;
    private readonly CursorEngine _engine = new();

    /// <summary>The cursor engine — the realtime host drives awake/mood/talk from M3.3 on.</summary>
    public CursorEngine Engine => _engine;

    // Visual tree: root canvas → string → comet trail → transient effects → cursor → label bubble → speech cloud.
    private readonly Canvas _root = new();
    private readonly System.Windows.Shapes.Path _stringPath = new();
    private readonly System.Windows.Shapes.Path _trailPath = new();
    private readonly Canvas _effectsCanvas = new() { IsHitTestVisible = false };
    private readonly Canvas _cursor = new() { IsHitTestVisible = false };
    private readonly Canvas _bodyHost = new();
    private readonly Border _labelBorder = new();
    private readonly TextBlock _labelText = new();
    private readonly ScaleTransform _labelScale = new(1, 1);
    private readonly TranslateTransform _labelPosition = new();
    private string? _lastLabelText;

    // Speech cloud (M3.3): integrated curved tail + click/✕ dismissibility + surgical HTTRANSPARENT everywhere else.
    private readonly Canvas _speechHolder = new();
    private readonly System.Windows.Shapes.Path _speechCloudPath = new();
    private readonly TextBlock _speechText = new();
    private readonly Border _speechClose = new();
    private readonly ScaleTransform _speechScale = new(1, 1);
    private readonly TranslateTransform _speechPosition = new();
    private readonly SpeechBubbleAnimator _speechAnim = new();
    private string? _captionText;
    private Sz _speechSize;
    private SpeechPlacement? _lastSpeechPlacement;
    private double _lastMeasuredScreenWidth;
    private bool _draggingSpeech;
    private bool _speechDragMoved;
    private bool _speechHasDragged;
    private Point _speechDragStartDip;
    private Pt _speechDragStartOffset;
    private Pt _speechDragOffset;

    private const int WmNcHitTest = 0x0084;
    private static readonly IntPtr HtTransparent = new(-1);

    private readonly CometTrail _comet = new();
    private readonly CursorString _string = new();
    private readonly EffectTimeline _effects = new();
    private readonly List<RingFrame> _ringScratch = new();
    private readonly List<StarFrame> _starScratch = new();
    private readonly List<GlyphFrame> _glyphScratch = new();
    private readonly Dictionary<string, (DrawingImage Image, double Width, double Height)> _glyphCache = new();

    private static readonly SolidColorBrush Berry1Brush = FrozenBrush(Palette.Berry1);
    private static readonly SolidColorBrush Berry2Brush = FrozenBrush(Palette.Berry2);
    private static readonly SolidColorBrush Berry3Brush = FrozenBrush(Palette.Berry3);
    private static readonly SolidColorBrush Berry4Brush = FrozenBrush(Palette.Berry4);
    private static readonly Pen GlyphStrokePen = FrozenPen(Brushes.White, 3.5);
    private static readonly StreamGeometry UnitStarGeometry = BuildUnitStarGeometry();

    private readonly List<Canvas> _sockets = new();
    private readonly List<Ellipse> _pupils = new();
    private RotateTransform _cursorRotate = new(0);
    private ScaleTransform _cursorScale = new(1, 1);
    private TranslateTransform _cursorPosition = new(-1000, -1000);
    private readonly List<ScaleTransform> _socketScales = new();
    private readonly List<TranslateTransform> _pupilOffsets = new();

    /// <summary>Optional transient overrides (used by demo/preview choreography without mutating saved settings).</summary>
    public string? TrailOverride { get; set; }
    public bool? ShowCursorOverride { get; set; }
    private bool ShowCursorEffective => ShowCursorOverride ?? _settings.ShowCursor;

    /// <summary>Primary-screen bounding box of the thing Bluey is pointing at (DIPs), so his speech cloud sits above it.</summary>
    public RectBox? SpeechTarget { get; set; }

    /// <summary>Raised when the user clicks the speech cloud or its ✕ badge to dismiss it early.</summary>
    public event Action? CaptionDismissed;

    /// <summary>Primary screen size in DIPs.</summary>
    public Sz ScreenBounds => new(
        Math.Max(1, ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth),
        Math.Max(1, ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight));

    /// <summary>What Bluey is saying, displayed in his cursor-attached speech cloud.</summary>
    public string? Caption
    {
        get => _captionText;
        set => SetCaption(value);
    }

    private (double side, bool glow, double dpi)? _builtArt;

    // Frame clock.
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrame;
    private double _lastFaceSend;
    private bool _running;

    /// <summary>
    /// The heartbeat backstop (v0.4.1). The original steps its engine on a
    /// CADisplayLink, which fires every vsync forever. WPF's
    /// <see cref="CompositionTarget.Rendering"/> only fires when something actually
    /// invalidated — and a settled overlay invalidates nothing: every transform has
    /// converged bit-exactly, the body is tucked below the screen edge at opacity 0,
    /// and property writes that don't change a value schedule no render pass. The
    /// loop would stall, the ~1 Hz face heartbeat would stop, and the phone — whose
    /// 2.5 s liveness falls back to an awake, wandering-eyed listening face, exactly
    /// like the original iOS — would "wake up by itself" and never doze again (the
    /// M3.1 hardware report). This timer notices a stalled loop and drives the frames
    /// itself; the moment anything visual changes, the transform writes invalidate,
    /// the render pass resumes, and the vsync loop takes over seamlessly.
    /// </summary>
    private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromMilliseconds(100) };

    // Where the eyes look (engine-space unit vector), eased every frame.
    private Pt _look = new(-0.7, -0.7);
    private Pt? _lastMouse;

    public OverlayWindow(PhoneServer server, HostSettings settings)
    {
        _server = server;
        _settings = settings;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = null;
        Focusable = false;
        // Managed hit tests stay enabled ONLY for the speech cloud + ✕ badge; WndProc returns
        // HTTRANSPARENT everywhere else so clicks behind the overlay always pass through.
        IsHitTestVisible = true;

        Content = _root;

        _stringPath.IsHitTestVisible = false;
        _stringPath.Fill = null;
        _stringPath.Stroke = new SolidColorBrush(Color.FromArgb(0xB3, Palette.Berry1.R, Palette.Berry1.G, Palette.Berry1.B));
        _stringPath.Stroke.Freeze();
        _stringPath.StrokeThickness = 2.5;
        _stringPath.StrokeStartLineCap = PenLineCap.Round;
        _stringPath.StrokeEndLineCap = PenLineCap.Round;
        _stringPath.Visibility = Visibility.Collapsed;
        _root.Children.Add(_stringPath);

        _trailPath.IsHitTestVisible = false;
        _trailPath.Fill = Berry2Brush;
        _trailPath.Visibility = Visibility.Collapsed;
        _root.Children.Add(_trailPath);

        _effectsCanvas.IsHitTestVisible = false;
        _root.Children.Add(_effectsCanvas);

        _cursor.IsHitTestVisible = false;
        _cursor.RenderTransform = new TransformGroup
        {
            Children =
            {
                _cursorRotate, // around the tip (container origin)
                _cursorScale, // press squish, also around the tip
                _cursorPosition, // outermost: where the tip sits
            },
        };
        _root.Children.Add(_cursor);

        _labelText.FontFamily = Fonts.Display;
        _labelText.FontSize = 19;
        _labelText.Foreground = Brushes.White;
        _labelText.TextAlignment = TextAlignment.Center;

        _labelBorder.IsHitTestVisible = false;
        _labelBorder.Background = new SolidColorBrush(Color.FromArgb(0xEB, Palette.Ink.R, Palette.Ink.G, Palette.Ink.B));
        _labelBorder.Background.Freeze();
        _labelBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0xE6, Palette.Berry2.R, Palette.Berry2.G, Palette.Berry2.B));
        _labelBorder.BorderBrush.Freeze();
        _labelBorder.BorderThickness = new Thickness(2);
        _labelBorder.CornerRadius = new CornerRadius(14);
        _labelBorder.Padding = new Thickness(14, 7, 14, 7);
        _labelBorder.Child = _labelText;
        _labelBorder.RenderTransformOrigin = new Point(0.5, 0.5);
        _labelBorder.RenderTransform = new TransformGroup { Children = { _labelScale, _labelPosition } };
        _labelBorder.Visibility = Visibility.Collapsed;
        _root.Children.Add(_labelBorder);

        InitSpeechCloud();

        _engine.OnLand += point =>
        {
            _engine.Press(0.05, CurrentNow);
            _effects.SoftLand(point, CurrentNow);
            _root.InvalidateVisual();
        };
        _engine.OnLaunch += point =>
        {
            _effects.Puff(point, ShowCursorEffective, CurrentNow);
            _root.InvalidateVisual();
        };
    }

    private double CurrentNow => _clock.Elapsed.TotalSeconds;

    /// <summary>True when Windows excluded this overlay from desktop screen capture via <c>WDA_EXCLUDEFROMCAPTURE</c>.</summary>
    public bool ExcludedFromCapture { get; private set; }

    /// <summary>Shared overlay animation clock in seconds (used by M4 cursor arrival timing).</summary>
    public double CurrentClockNow => CurrentNow;

    /// <summary>Flies the cursor to a pinned point in DIPs and wakes the vsync loop immediately.</summary>
    public void FlyTo(Pt point)
    {
        _engine.SetMode(CursorMode.Pinned(point.X, point.Y));
        _root.InvalidateVisual();
    }

    /// <summary>Pops the cursor up to peek at the bottom dock anchor during keyboard/app actions.</summary>
    public void Dock()
    {
        _engine.SetMode(CursorMode.Docked);
        _root.InvalidateVisual();
    }

    /// <summary>Enables/disables steady straight-line drag timing while dragging with the mouse held.</summary>
    public void SetDragging(bool dragging)
    {
        _engine.Dragging = dragging;
        _root.InvalidateVisual();
    }

    /// <summary>Parks the cursor at its idle home (tucked when following mouse, else docked).</summary>
    public void GoHome()
    {
        _engine.SetMode(_settings.FollowMouse ? CursorMode.Following : CursorMode.Docked);
        _root.InvalidateVisual();
    }

    /// <summary>Triggers the click burst effect (Berry3 ring for right-click + 6 spinning stars).</summary>
    public void ClickEffect(Pt point, bool right = false)
    {
        var now = CurrentNow;
        _engine.Press(0.14, now);
        _effects.ClickBurst(point, right, now);
        _root.InvalidateVisual();
    }

    /// <summary>Spawns floating outlined letters rising from the cursor while typing.</summary>
    public void TypedEffect(string text)
    {
        var now = CurrentNow;
        if (!ShowCursorEffective || _engine.Opacity <= 0.1 || string.IsNullOrEmpty(text)) return;
        _engine.Press(0.035, now);
        _effects.Typed(text, _engine.Tip, _engine.Size, _engine.Opacity, ShowCursorEffective, now);
        _root.InvalidateVisual();
    }

    /// <summary>Pops a key/action label pill beside the cursor (replacing any previous label).</summary>
    public void Bubble(string text, double life = 1.4)
    {
        _effects.ShowBubble(text, ShowCursorEffective, CurrentNow, life);
        _root.InvalidateVisual();
    }

    private void InitSpeechCloud()
    {
        var cloudFill = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Colors.White, 0),
                new(Color.FromRgb(0xEE, 0xF0, 0xFF), 1),
            },
            new Point(0, 0), new Point(0, 1));
        cloudFill.Freeze();

        _speechCloudPath.Fill = cloudFill;
        _speechCloudPath.Stroke = Berry2Brush;
        _speechCloudPath.StrokeThickness = 2.5;
        _speechCloudPath.StrokeLineJoin = PenLineJoin.Round;
        _speechCloudPath.Cursor = Cursors.Hand;
        _speechCloudPath.Effect = new DropShadowEffect
        {
            Color = Color.FromArgb(0x66, 0, 0, 0),
            BlurRadius = 14,
            ShadowDepth = 3,
            Opacity = 0.4,
        };
        _speechCloudPath.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _draggingSpeech = true;
            _speechDragMoved = false;
            _speechDragStartDip = e.GetPosition(_root);
            _speechDragStartOffset = _speechDragOffset;
            _speechCloudPath.CaptureMouse();
        };
        _speechCloudPath.MouseMove += (_, e) =>
        {
            if (!_draggingSpeech) return;
            var nowPos = e.GetPosition(_root);
            var dx = nowPos.X - _speechDragStartDip.X;
            var dy = nowPos.Y - _speechDragStartDip.Y;
            if (!_speechDragMoved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
            {
                _speechDragMoved = true;
                _speechHasDragged = true;
                _speechCloudPath.Cursor = Cursors.SizeAll;
                if (_lastSpeechPlacement is { TailLength: > 0 } p)
                {
                    var noTail = p with { TailLength = 0 };
                    _lastSpeechPlacement = noTail;
                    _speechCloudPath.Data = BuildSpeechCloudGeometry(noTail);
                }
            }
            if (_speechDragMoved)
            {
                _speechDragOffset = new Pt(_speechDragStartOffset.X + dx, _speechDragStartOffset.Y + dy);
                if (_lastSpeechPlacement is { } last)
                {
                    var bounds = ScreenBounds;
                    _speechPosition.X = Math.Clamp(
                        last.Origin.X + _speechDragOffset.X,
                        SpeechCloudLayout.Margin,
                        Math.Max(SpeechCloudLayout.Margin, bounds.Width - last.Width - SpeechCloudLayout.Margin));
                    _speechPosition.Y = Math.Clamp(
                        last.Origin.Y + _speechDragOffset.Y,
                        SpeechCloudLayout.Margin,
                        Math.Max(SpeechCloudLayout.Margin, bounds.Height - last.Height - SpeechCloudLayout.Margin));
                }
                _root.InvalidateVisual();
            }
        };
        _speechCloudPath.MouseLeftButtonUp += (_, e) =>
        {
            if (!_draggingSpeech) return;
            e.Handled = true;
            var wasDrag = _speechDragMoved;
            _draggingSpeech = false;
            _speechDragMoved = false;
            _speechCloudPath.Cursor = Cursors.Hand;
            if (_speechCloudPath.IsMouseCaptured) _speechCloudPath.ReleaseMouseCapture();
            if (!wasDrag) DismissCaption();
        };
        _speechCloudPath.LostMouseCapture += (_, _) =>
        {
            _draggingSpeech = false;
            _speechDragMoved = false;
            _speechCloudPath.Cursor = Cursors.Hand;
        };

        _speechText.FontFamily = Fonts.Display;
        _speechText.TextWrapping = TextWrapping.Wrap;
        _speechText.TextAlignment = TextAlignment.Center;
        _speechText.Foreground = new SolidColorBrush(Palette.Ink);
        _speechText.Foreground.Freeze();
        _speechText.IsHitTestVisible = false;
        Canvas.SetLeft(_speechText, SpeechCloudLayout.PadX);
        Canvas.SetTop(_speechText, SpeechCloudLayout.PadY);

        _speechClose.Width = 22;
        _speechClose.Height = 22;
        _speechClose.CornerRadius = new CornerRadius(11);
        _speechClose.Background = Brushes.White;
        _speechClose.BorderBrush = Berry2Brush;
        _speechClose.BorderThickness = new Thickness(1.5);
        _speechClose.Opacity = 0.55;
        _speechClose.Cursor = Cursors.Hand;
        _speechClose.ToolTip = "Close";
        _speechClose.Child = BuildCloseCrossGlyph();
        _speechClose.MouseEnter += (_, _) => _speechClose.Opacity = 1.0;
        _speechClose.MouseLeave += (_, _) => _speechClose.Opacity = 0.55;
        _speechClose.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            DismissCaption();
        };

        _speechHolder.RenderTransform = new TransformGroup { Children = { _speechScale, _speechPosition } };
        _speechHolder.Visibility = Visibility.Collapsed;
        _speechHolder.Opacity = 0;
        _speechHolder.Children.Add(_speechCloudPath);
        _speechHolder.Children.Add(_speechText);
        _speechHolder.Children.Add(_speechClose);
        _root.Children.Add(_speechHolder);
    }

    private void SetCaption(string? text)
    {
        var trimmed = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var bounds = ScreenBounds;
        if (string.Equals(trimmed, _captionText, StringComparison.Ordinal) &&
            Math.Abs(bounds.Width - _lastMeasuredScreenWidth) < 1)
        {
            return;
        }

        var wasEmpty = _captionText is null;
        _captionText = trimmed;
        if (trimmed is null)
        {
            _draggingSpeech = false;
            _speechDragMoved = false;
            _speechHasDragged = false;
            _speechDragOffset = default;
            _speechAnim.Hide(CurrentNow);
            _root.InvalidateVisual();
            return;
        }

        if (wasEmpty)
        {
            _speechHasDragged = false;
            _speechDragOffset = default;
        }
        MeasureSpeechText(trimmed, bounds);
        _speechAnim.Show(CurrentNow);
        _root.InvalidateVisual();
    }

    private void DismissCaption()
    {
        SetCaption(null);
        CaptionDismissed?.Invoke();
    }

    private void MeasureSpeechText(string text, Sz bounds)
    {
        _lastMeasuredScreenWidth = bounds.Width;
        var length = text.Length;
        var fontSize = CaptionGeometry.FontSizeFor(length);
        var maxTextWidth = CaptionGeometry.TextWidthFor(length, bounds.Width);
        _speechText.FontSize = fontSize;
        _speechText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _speechText.LineHeight = fontSize + 1.5;
        _speechText.MaxWidth = maxTextWidth;
        _speechText.Width = double.NaN;
        _speechText.Height = double.NaN;
        _speechText.Text = text;
        _speechText.Measure(new Size(maxTextWidth, double.PositiveInfinity));
        var desired = _speechText.DesiredSize;
        _speechSize = new Sz(
            Math.Max(Math.Ceiling(desired.Width) + SpeechCloudLayout.PadX * 2, 70),
            Math.Ceiling(desired.Height) + SpeechCloudLayout.PadY * 2);
        _speechText.Width = _speechSize.Width - SpeechCloudLayout.PadX * 2;
        _speechText.Height = _speechSize.Height - SpeechCloudLayout.PadY * 2;
    }

    private static Canvas BuildCloseCrossGlyph()
    {
        var glyph = new Canvas
        {
            Width = 8,
            Height = 8,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var (x1, y1, x2, y2) in new[] { (1.0, 1.0, 7.0, 7.0), (7.0, 1.0, 1.0, 7.0) })
        {
            glyph.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = Berry2Brush,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
        }
        return glyph;
    }

    /// <summary>Captures the overlay onto a dark-grey background (+ optional target box) for automated/demo review.</summary>
    public void SaveSnapshot(string path, Rect? demoTarget = null)
    {
        var width = Math.Max(1, (int)Math.Round(_root.ActualWidth > 0 ? _root.ActualWidth : Width));
        var height = Math.Max(1, (int)Math.Round(_root.ActualHeight > 0 ? _root.ActualHeight : Height));
        if (width <= 1 || height <= 1) return;

        var fullRect = new Rect(0, 0, width, height);
        _root.Measure(new Size(width, height));
        _root.Arrange(fullRect);
        _root.UpdateLayout();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F)), null, fullRect);
            if (demoTarget is { } rect)
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)), null, rect);
            var brush = new VisualBrush(_root)
            {
                Viewbox = fullRect,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewport = fullRect,
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.None,
            };
            dc.DrawRectangle(brush, null, fullRect);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    /// <summary>Applies every setting the overlay consumes; safe to call any time.</summary>
    public void ApplySettings()
    {
        _engine.Size = _settings.CursorSize;
        _engine.PhonePosition = _settings.PhonePosition;
        _engine.BaseMood = MapMood(_settings.Mood);
        if (_engine.IsHome)
        {
            // Idle resting spot: tucked away with eyes on your mouse, or parked above the phone.
            _engine.SetMode(_settings.FollowMouse ? CursorMode.Following : CursorMode.Docked);
        }
        RebuildArt(); // size/glow may have changed
    }

    internal static CursorMood MapMood(string mood) => mood switch
    {
        "resting" => CursorMood.Resting,
        "thinking" => CursorMood.Thinking,
        "talking" => CursorMood.Talking,
        "pointing" => CursorMood.Pointing,
        "happy" => CursorMood.Happy,
        "sleepy" => CursorMood.Sleepy,
        _ => CursorMood.Listening,
    };

    internal static Mood MapMood(CursorMood mood) => mood switch
    {
        CursorMood.Resting => Mood.resting,
        CursorMood.Thinking => Mood.thinking,
        CursorMood.Talking => Mood.talking,
        CursorMood.Pointing => Mood.pointing,
        CursorMood.Happy => Mood.happy,
        CursorMood.Sleepy => Mood.sleepy,
        _ => Mood.listening,
    };

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // No WS_EX_TRANSPARENT here so WM_NCHITTEST fires selectively for the speech cloud + ✕ badge;
        // everywhere else WndProc returns HTTRANSPARENT so clicks behind the overlay pass straight through.
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.ApplyNonActivatingToolStyle(hwnd);
        ExcludedFromCapture = NativeMethods.TryExcludeFromCapture(hwnd);
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmNcHitTest) return IntPtr.Zero;
        if (_draggingSpeech) return IntPtr.Zero;
        if (_speechHolder.Visibility != Visibility.Visible || _speechHolder.Opacity <= 0.01)
        {
            handled = true;
            return HtTransparent;
        }

        var x = (short)((long)lParam & 0xFFFF);
        var y = (short)(((long)lParam >> 16) & 0xFFFF);
        try
        {
            if (!IsSpeechHit(PointFromScreen(new Point(x, y))))
            {
                handled = true;
                return HtTransparent;
            }
        }
        catch (InvalidOperationException)
        {
            handled = true;
            return HtTransparent;
        }
        return IntPtr.Zero;
    }

    private bool IsSpeechHit(Point point)
    {
        // Use InputHitTest instead of VisualTreeHelper.HitTest so elements with
        // IsHitTestVisible = false (like _speechText sitting over _speechCloudPath)
        // are skipped cleanly and the entire cloud interior resolves to _speechCloudPath.
        var visual = InputHitTest(point) as DependencyObject;
        while (visual is not null)
        {
            if (ReferenceEquals(visual, _speechCloudPath) || ReferenceEquals(visual, _speechClose))
                return true;
            visual = VisualTreeHelper.GetParent(visual);
        }
        return false;
    }

    public new void Show()
    {
        base.Show();
        FitScreen();
        ApplySettings();
        if (_running) return;
        _running = true;
        _lastFrame = 0;
        CompositionTarget.Rendering += OnFrame;
        _heartbeat.Tick += OnHeartbeat;
        _heartbeat.Start();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= OnFrame;
        _heartbeat.Stop();
        _heartbeat.Tick -= OnHeartbeat;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _running = false;
        base.OnClosed(e);
    }

    /// <summary>True when the render loop has gone quiet — the settled-overlay stall
    /// the heartbeat exists to cover.</summary>
    private void OnHeartbeat(object? sender, EventArgs e)
    {
        if (!_running) return;
        if (_clock.Elapsed.TotalSeconds - _lastFrame < 0.15) return; // vsync loop alive
        OnFrame(sender, e);
    }

    private void OnDisplayChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(FitScreen);

    /// <summary>Full primary screen, taskbar included, exactly like the original's
    /// screenSaver-level window over NSScreen.screens.first.</summary>
    private void FitScreen()
    {
        var width = SystemParameters.PrimaryScreenWidth;
        var height = SystemParameters.PrimaryScreenHeight;
        if (width <= 0 || height <= 0) return;
        Left = 0;
        Top = 0;
        Width = width;
        Height = height;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (!_running) return;
        var now = _clock.Elapsed.TotalSeconds;
        var dt = _lastFrame == 0 ? 1.0 / 60 : CursorClock.ClampDt(now - _lastFrame);
        _lastFrame = now;

        var bounds = new Sz(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        // Keep ticking and sending face heartbeats even if GetCursorPos fails
        // (e.g. UAC prompt, lock screen, or non-input desktop) so the phone's 10 s
        // watchdog does not drop the link.
        if (NativeMethods.GetCursorPos(out var point))
            _lastMouse = ScreenToDip(point.X, point.Y);
        var mouse = _lastMouse ?? new Pt(bounds.Width / 2, bounds.Height / 2);

        _engine.Step(dt, now, mouse, bounds);
        _effects.Step(now, dt);
        Render(now, dt, bounds);

        // The face goes to the phone at the proven ~30 Hz cadence (the original sends
        // every display-link frame; PhoneServer's write thread coalesces either way).
        if (now - _lastFaceSend >= 1.0 / 30)
        {
            _lastFaceSend = now;
            var face = _engine.Face(bounds, now);
            _server.Send(FaceState.Create(face.GazeX, face.GazeY, MapMood(face.Mood), face.Talk));
        }
    }

    /// <summary>Triggers the local Talk Test mouth animation without using Gemini.</summary>
    public void TalkTest(double seconds = 3.0)
    {
        _engine.TalkUntil = CurrentNow + seconds;
        _root.InvalidateVisual();
    }

    public Pt ScreenToDip(int x, int y)
    {
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            var dip = target.TransformFromDevice.Transform(new Point(x, y));
            return new Pt(dip.X, dip.Y);
        }
        return new Pt(x, y);
    }

    internal NativeMethods.POINT DipToScreenPx(Pt dip)
    {
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            var px = target.TransformToDevice.Transform(new Point(dip.X, dip.Y));
            return new NativeMethods.POINT { X = (int)Math.Round(px.X), Y = (int)Math.Round(px.Y) };
        }
        return new NativeMethods.POINT { X = (int)Math.Round(dip.X), Y = (int)Math.Round(dip.Y) };
    }

    // MARK: Art

    /// <summary>Rebuilds the teardrop + eyes when size, glow or DPI changes — the port
    /// of <c>buildArtIfNeeded</c>. Everything static is rasterized once into the body's
    /// <see cref="BitmapCache"/>; frames after that only touch transforms.</summary>
    private void RebuildArt()
    {
        var side = _engine.Size;
        var glow = _settings.Glow;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (_builtArt is { } art && art.side == side && art.glow == glow && Math.Abs(art.dpi - dpi) < 0.01) return;
        _builtArt = (side, glow, dpi);

        var k = side / 96;
        _cursor.Width = side;
        _cursor.Height = side;

        // The body: a square with three fully rounded corners and one sharp one (the
        // tip), drawn top-down (y down) so the art matches the engine's coordinates.
        // The cached host expands by `padding` on every side for the shadow glow, while
        // the teardrop paths sit at `(padding, padding)` inside it so the tip stays at
        // `(0, 0)` of `_cursor` (aligned with the rotation pivot and the eye sockets).
        var layout = CursorArtLayout.ForSize(side);
        var path = new System.Windows.Shapes.Path
        {
            Data = TeardropGeometry(side, 6 * k),
            Fill = BodyBrush(side),
            Stroke = Brushes.White,
            StrokeThickness = 8 * k, // half is clipped away, leaving a 4 pt rim
            Clip = TeardropGeometry(side, 6 * k),
            Effect = glow
                ? new DropShadowEffect
                {
                    Color = Palette.Berry2, Opacity = 0.7, BlurRadius = 30 * k, ShadowDepth = 0,
                }
                : new DropShadowEffect
                {
                    Color = Palette.Berry4, Opacity = 0.45, BlurRadius = 16 * k, ShadowDepth = 0,
                },
        };
        Canvas.SetLeft(path, layout.PathOffset);
        Canvas.SetTop(path, layout.PathOffset);
        _bodyHost.Width = layout.HostSize;
        _bodyHost.Height = layout.HostSize;
        _bodyHost.Children.Clear();
        _bodyHost.Children.Add(path);
        // The shine rides on top of the gradient inside the same cached host.
        var shine = new System.Windows.Shapes.Path
        {
            Data = TeardropGeometry(side, 6 * k),
            Fill = ShineBrush(side),
        };
        Canvas.SetLeft(shine, layout.PathOffset);
        Canvas.SetTop(shine, layout.PathOffset);
        _bodyHost.Children.Add(shine);
        _bodyHost.CacheMode = new BitmapCache(dpi);
        Canvas.SetLeft(_bodyHost, layout.HostLeft);
        Canvas.SetTop(_bodyHost, layout.HostTop);
        if (!_cursor.Children.Contains(_bodyHost)) _cursor.Children.Insert(0, _bodyHost);

        // The eyes: two sockets at the design positions, white + pupil, blinking via
        // scaleY and looking via pupil offsets (never cached — they move every frame).
        foreach (var socket in _sockets) _cursor.Children.Remove(socket);
        _sockets.Clear();
        _pupils.Clear();
        _socketScales.Clear();
        _pupilOffsets.Clear();
        for (var i = 0; i < 2; i++)
        {
            var d = 18 * k;
            var socket = new Canvas { Width = d, Height = d, RenderTransformOrigin = new Point(0.5, 0.5) };
            var scale = new ScaleTransform(1, 1);
            socket.RenderTransform = scale;
            Canvas.SetLeft(socket, (34 + i * 24) * k);
            Canvas.SetTop(socket, 40 * k);

            var white = new Ellipse { Width = d, Height = d, Fill = Brushes.White };
            socket.Children.Add(white);

            var pupil = new Ellipse
            {
                Width = 9 * k,
                Height = 9 * k,
                Fill = new SolidColorBrush(Palette.Ink),
            };
            var offset = new TranslateTransform();
            pupil.RenderTransform = offset;
            Canvas.SetLeft(pupil, (d - 9 * k) / 2);
            Canvas.SetTop(pupil, (d - 9 * k) / 2);
            socket.Children.Add(pupil);

            _cursor.Children.Add(socket);
            _sockets.Add(socket);
            _pupils.Add(pupil);
            _socketScales.Add(scale);
            _pupilOffsets.Add(offset);
        }
    }

    /// <summary>A square with three fully rounded corners and one sharp one (the tip)
    /// at the origin. Port of <c>Teardrop.path</c> — y down, clockwise.</summary>
    internal static StreamGeometry TeardropGeometry(double s, double tipRadius)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            var big = s / 2;
            ctx.BeginFigure(new Point(tipRadius, 0), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(big, 0), isStroked: true, isSmoothJoin: false);
            ctx.ArcTo(new Point(s, big), new Size(big, big), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(new Point(big, s), new Size(big, big), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(new Point(0, big), new Size(big, big), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(0, tipRadius), isStroked: true, isSmoothJoin: false);
            ctx.ArcTo(new Point(tipRadius, 0), new Size(tipRadius, tipRadius), 0, false, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    private static Brush BodyBrush(double s)
    {
        // berry1 → berry2 → berry3 → berry4 along the diagonal, exactly like the
        // original's linear gradient from (0.25s, 0.067s) to (0.75s, 0.933s).
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.25 * s, 0.067 * s),
            EndPoint = new Point(0.75 * s, 0.933 * s),
            MappingMode = BrushMappingMode.Absolute,
            GradientStops =
            {
                new GradientStop(Palette.Berry1, 0),
                new GradientStop(Palette.Berry2, 0.34),
                new GradientStop(Palette.Berry3, 0.68),
                new GradientStop(Palette.Berry4, 1),
            },
            SpreadMethod = GradientSpreadMethod.Pad,
        };
        brush.Freeze();
        return brush;
    }

    private static Brush ShineBrush(double s)
    {
        // A soft radial shine centered at (0.3s, 0.24s), radius 0.38s.
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.3 * s / s, 0.24 * s / s),
            GradientOrigin = new Point(0.3 * s / s, 0.24 * s / s),
            RadiusX = 0.38,
            RadiusY = 0.38,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF), 0), // white @ 0.55
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1),
            },
        };
        brush.Freeze();
        return brush;
    }

    // MARK: Frame

    /// <summary>The per-frame render: cursor transforms, comet/string trails, transient effects,
    /// and label bubbles — the port of <c>CursorView.render</c> minus the speech cloud (M3.3).</summary>
    private void Render(double now, double dt, Sz bounds)
    {
        RebuildArt();

        // The cursor itself.
        _cursorPosition.X = _engine.Tip.X;
        _cursorPosition.Y = _engine.Tip.Y + _engine.Hover(now);
        var squish = _engine.PressScale(now);
        _cursorScale.ScaleX = squish;
        _cursorScale.ScaleY = squish;
        _cursorRotate.Angle = _engine.Angle * 180 / Math.PI; // y-down engine space = WPF's
        _cursor.Opacity = ShowCursorEffective ? _engine.Opacity : 0;

        // Its eyes look where it's heading, and back at the tip when it stops.
        // They blink now and then.
        var speed = _engine.Velocity.Length;
        var wantLook = new Pt(-0.7, -0.7);
        if (speed > 90)
        {
            var a = -_engine.Angle;
            var local = new Pt(
                _engine.Velocity.X * Math.Cos(a) - _engine.Velocity.Y * Math.Sin(a),
                _engine.Velocity.X * Math.Sin(a) + _engine.Velocity.Y * Math.Cos(a));
            var n = Math.Max(local.Length, 1);
            wantLook = new Pt(local.X / n, local.Y / n);
        }
        var follow = Math.Min(1, dt * 12);
        _look = new Pt(
            _look.X + (wantLook.X - _look.X) * follow,
            _look.Y + (wantLook.Y - _look.Y) * follow);
        var blinking = now < _engine.BlinkUntil;
        for (var i = 0; i < _sockets.Count; i++)
        {
            var k = _engine.Size / 96;
            _pupilOffsets[i].X = _look.X * 3.4 * k;
            _pupilOffsets[i].Y = _look.Y * 3.4 * k;
            _socketScales[i].ScaleY = blinking ? 0.12 : 1;
        }

        var visible = ShowCursorEffective;
        var trailMode = TrailOverride ?? _settings.Trail;
        RenderTrail(now, speed, visible, trailMode);
        RenderString(now, dt, bounds, visible, trailMode);
        RenderEffectsAndBubble(now, bounds);
        RenderSpeechCloud(now, dt, bounds);
    }

    private void RenderSpeechCloud(double now, double dt, Sz bounds)
    {
        var state = _speechAnim.Step(now, dt);
        if (!state.Visible || _speechSize.Width <= 0 || _speechSize.Height <= 0)
        {
            if (_speechHolder.Visibility != Visibility.Collapsed)
                _speechHolder.Visibility = Visibility.Collapsed;
            _speechHolder.Opacity = 0;
            return;
        }

        if (_captionText is not null && Math.Abs(bounds.Width - _lastMeasuredScreenWidth) >= 1)
            MeasureSpeechText(_captionText, bounds);

        var pointing = _engine.Opacity > 0.1 && !_engine.IsHome;
        var placement = SpeechCloudLayout.Place(
            _speechSize.Width,
            _speechSize.Height,
            bounds,
            pointing,
            _engine.Tip,
            _engine.Size,
            _settings.PhonePosition,
            SpeechTarget,
            state.Age);

        if (_speechHasDragged)
            placement = placement with { TailLength = 0 };

        _speechHolder.Width = placement.Width;
        _speechHolder.Height = placement.Height;
        _speechHolder.Opacity = state.Opacity;
        _speechHolder.Visibility = Visibility.Visible;

        var originX = Math.Clamp(
            placement.Origin.X + _speechDragOffset.X,
            SpeechCloudLayout.Margin,
            Math.Max(SpeechCloudLayout.Margin, bounds.Width - placement.Width - SpeechCloudLayout.Margin));
        var originY = Math.Clamp(
            placement.Origin.Y + _speechDragOffset.Y,
            SpeechCloudLayout.Margin,
            Math.Max(SpeechCloudLayout.Margin, bounds.Height - placement.Height - SpeechCloudLayout.Margin));

        _speechScale.CenterX = placement.Width / 2;
        _speechScale.CenterY = placement.Height / 2;
        _speechScale.ScaleX = state.Scale;
        _speechScale.ScaleY = state.Scale;
        _speechPosition.X = originX;
        _speechPosition.Y = originY;

        Canvas.SetLeft(_speechClose, placement.Width - 15);
        Canvas.SetTop(_speechClose, -7);

        if (_lastSpeechPlacement is not { } last ||
            Math.Abs(last.Width - placement.Width) > 0.05 ||
            Math.Abs(last.Height - placement.Height) > 0.05 ||
            last.TailUp != placement.TailUp ||
            Math.Abs(last.TailLength - placement.TailLength) > 0.05 ||
            Math.Abs(last.BaseX - placement.BaseX) > 0.05 ||
            Math.Abs(last.TipX - placement.TipX) > 0.05)
        {
            _lastSpeechPlacement = placement;
            _speechCloudPath.Data = BuildSpeechCloudGeometry(placement);
        }
    }

    private static StreamGeometry BuildSpeechCloudGeometry(SpeechPlacement p)
    {
        var w = p.Width;
        var h = p.Height;
        var r = p.CornerRadius;
        var baseX = p.BaseX;
        var half = p.TailHalf;
        var tipX = p.TipX;
        var tipY = p.TailUp ? -p.TailLength : h + p.TailLength;

        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(r, 0), isFilled: true, isClosed: true);
            if (p.TailLength > 0 && p.TailUp)
            {
                ctx.LineTo(new Point(baseX - half, 0), isStroked: true, isSmoothJoin: false);
                ctx.BezierTo(
                    new Point(baseX - half * 0.3, 0),
                    new Point(tipX - 1, tipY * 0.5),
                    new Point(tipX, tipY),
                    isStroked: true, isSmoothJoin: true);
                ctx.BezierTo(
                    new Point(tipX + 2, tipY * 0.45),
                    new Point(baseX + half * 0.4, 0),
                    new Point(baseX + half, 0),
                    isStroked: true, isSmoothJoin: true);
            }
            ctx.LineTo(new Point(w - r, 0), isStroked: true, isSmoothJoin: false);
            if (r > 0)
                ctx.ArcTo(new Point(w, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(w, h - r), isStroked: true, isSmoothJoin: false);
            if (r > 0)
                ctx.ArcTo(new Point(w - r, h), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);

            if (p.TailLength > 0 && !p.TailUp)
            {
                ctx.LineTo(new Point(baseX + half, h), isStroked: true, isSmoothJoin: false);
                ctx.BezierTo(
                    new Point(baseX + half * 0.3, h),
                    new Point(tipX + 1, h + p.TailLength * 0.5),
                    new Point(tipX, tipY),
                    isStroked: true, isSmoothJoin: true);
                ctx.BezierTo(
                    new Point(tipX - 2, h + p.TailLength * 0.45),
                    new Point(baseX - half * 0.4, h),
                    new Point(baseX - half, h),
                    isStroked: true, isSmoothJoin: true);
            }
            ctx.LineTo(new Point(r, h), isStroked: true, isSmoothJoin: false);
            if (r > 0)
                ctx.ArcTo(new Point(0, h - r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(0, r), isStroked: true, isSmoothJoin: false);
            if (r > 0)
                ctx.ArcTo(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    private void RenderTrail(double now, double speed, bool visible, string trailMode)
    {
        var center = _engine.BodyCenter;
        var frame = _comet.Update(center, now, speed, _engine.Size, _engine.Opacity, visible, trailMode);
        if (frame.Vertices.Length == 0)
        {
            _trailPath.Visibility = Visibility.Collapsed;
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(frame.Vertices[0].X, frame.Vertices[0].Y), isFilled: true, isClosed: true);
            for (var i = 1; i < frame.Vertices.Length; i++)
                ctx.LineTo(new Point(frame.Vertices[i].X, frame.Vertices[i].Y), isStroked: false, isSmoothJoin: false);
        }
        geometry.Freeze();
        _trailPath.Data = geometry;
        _trailPath.Opacity = frame.Opacity;
        _trailPath.Visibility = Visibility.Visible;

        if (frame.SpawnTwinkle)
            _effects.Twinkle(center, now);
    }

    private void RenderString(double now, double dt, Sz bounds, bool visible, string trailMode)
    {
        var curve = _string.Update(_engine.BodyCenter, bounds, _settings.PhonePosition, now, dt, _engine.Opacity, visible, trailMode);
        if (curve is not { } s)
        {
            _stringPath.Visibility = Visibility.Collapsed;
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(s.From.X, s.From.Y), isFilled: false, isClosed: false);
            ctx.QuadraticBezierTo(new Point(s.Control.X, s.Control.Y), new Point(s.To.X, s.To.Y), isStroked: true, isSmoothJoin: true);
        }
        geometry.Freeze();
        _stringPath.Data = geometry;
        _stringPath.Opacity = s.Opacity;
        _stringPath.Visibility = Visibility.Visible;
    }

    private void RenderEffectsAndBubble(double now, Sz bounds)
    {
        if (!_effects.HasActive)
        {
            if (_effectsCanvas.Children.Count > 0) _effectsCanvas.Children.Clear();
            if (_labelBorder.Visibility != Visibility.Collapsed) _labelBorder.Visibility = Visibility.Collapsed;
            return;
        }

        _effects.Evaluate(now, _ringScratch, _starScratch, _glyphScratch, out var bubble);
        _effectsCanvas.Children.Clear();

        foreach (var r in _ringScratch)
        {
            var ellipse = new Ellipse
            {
                Width = r.Radius * 2,
                Height = r.Radius * 2,
                Stroke = EffectBrush(r.Color),
                StrokeThickness = 3.5,
                Opacity = r.Opacity,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(r.Scale, r.Scale),
            };
            Canvas.SetLeft(ellipse, r.Center.X - r.Radius);
            Canvas.SetTop(ellipse, r.Center.Y - r.Radius);
            _effectsCanvas.Children.Add(ellipse);
        }

        foreach (var s in _starScratch)
        {
            var star = new System.Windows.Shapes.Path
            {
                Data = UnitStarGeometry,
                Fill = EffectBrush(s.Color),
                Opacity = s.Opacity,
                RenderTransform = new TransformGroup
                {
                    Children =
                    {
                        new ScaleTransform(s.Radius * s.Scale, s.Radius * s.Scale),
                        new RotateTransform(s.AngleRadians * 180 / Math.PI),
                        new TranslateTransform(s.Center.X, s.Center.Y),
                    },
                },
            };
            _effectsCanvas.Children.Add(star);
        }

        foreach (var g in _glyphScratch)
        {
            var cached = GetOrCreateGlyphImage(g.Text);
            var img = new Image
            {
                Source = cached.Image,
                Width = cached.Width,
                Height = cached.Height,
                Stretch = Stretch.None,
                Opacity = g.Opacity,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(g.Scale, g.Scale),
            };
            Canvas.SetLeft(img, g.Center.X - cached.Width / 2);
            Canvas.SetTop(img, g.Center.Y - cached.Height / 2);
            _effectsCanvas.Children.Add(img);
        }

        if (bubble is { } b)
        {
            if (_lastLabelText != b.Text)
            {
                _lastLabelText = b.Text;
                _labelText.Text = b.Text;
                _labelBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            var bubbleWidth = _labelBorder.DesiredSize.Width;
            var origin = EffectTimeline.LabelBubbleOrigin(
                bubbleWidth, b.Age, _engine.Tip, _engine.Size, _engine.Opacity, bounds, _settings.PhonePosition);
            _labelScale.ScaleX = b.Scale;
            _labelScale.ScaleY = b.Scale;
            _labelPosition.X = origin.X;
            _labelPosition.Y = origin.Y;
            _labelBorder.Opacity = b.Opacity;
            _labelBorder.Visibility = Visibility.Visible;
        }
        else if (_labelBorder.Visibility != Visibility.Collapsed)
        {
            _labelBorder.Visibility = Visibility.Collapsed;
        }
    }

    private (DrawingImage Image, double Width, double Height) GetOrCreateGlyphImage(string ch)
    {
        if (_glyphCache.TryGetValue(ch, out var hit)) return hit;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(Fonts.Display, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var formatted = new FormattedText(ch, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 22, Brushes.Black, dpi);
        var geom = formatted.BuildGeometry(new Point(0, 0));
        geom.Freeze();

        // Keep exact 1:1 scale and unified font em-box height so short letters like 'e' match 'B'/'y' baselines
        // instead of stretching up to fill a minimum box.
        var pad = 4.0;
        var geomBounds = geom.Bounds;
        var boxLeft = Math.Min(0, geomBounds.Left) - pad;
        var boxRight = Math.Max(formatted.WidthIncludingTrailingWhitespace, geomBounds.Right) + pad;
        var boxTop = Math.Min(0, geomBounds.Top) - pad;
        var boxBottom = Math.Max(formatted.Height, geomBounds.Bottom) + pad;
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(null, GlyphStrokePen, geom));
        drawing.Children.Add(new GeometryDrawing(Berry3Brush, null, geom));
        drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(
            new Rect(boxLeft, boxTop, Math.Max(1, boxRight - boxLeft), Math.Max(1, boxBottom - boxTop)))));
        drawing.Freeze();

        var image = new DrawingImage(drawing);
        image.Freeze();
        var bounds = drawing.Bounds;
        var entry = (image, bounds.Width, bounds.Height);
        _glyphCache[ch] = entry;
        return entry;
    }

    private static SolidColorBrush EffectBrush(BerryColor color) => color switch
    {
        BerryColor.Berry1 => Berry1Brush,
        BerryColor.Berry2 => Berry2Brush,
        BerryColor.Berry3 => Berry3Brush,
        _ => Berry4Brush,
    };

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static StreamGeometry BuildUnitStarGeometry()
    {
        var pts = EffectCurves.StarVertices(1.0);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), isFilled: true, isClosed: true);
            for (var i = 1; i < pts.Length; i++)
                ctx.LineTo(new Point(pts[i].X, pts[i].Y), isStroked: false, isSmoothJoin: false);
        }
        g.Freeze();
        return g;
    }
}
