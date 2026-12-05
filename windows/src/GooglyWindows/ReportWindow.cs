using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using GooglyRealtime;

namespace GooglyWindows;

/// <summary>
/// Floating research report card in the top-right corner of the main screen
/// (above the cursor overlay). Port of <c>Mac/ReportPanel.swift</c>.
/// </summary>
public sealed class ReportWindow : Window
{
    private readonly ReportCardState _state = new();
    private readonly Grid _root = new();
    private readonly Border _card = new();
    private readonly StackPanel _layout = new();
    private readonly Canvas _headerIcon = new() { Width = 18, Height = 18 };
    private readonly TextBlock _titleText = new();
    private readonly Border _collapseButton;
    private readonly Border _closeButton;
    private readonly ContentPresenter _bodyHost = new();
    private readonly RotateTransform _spinnerRotate = new(0);

    private static readonly SolidColorBrush InkBrush = FrozenBrush(Palette.Ink);
    private static readonly SolidColorBrush Berry2Brush = FrozenBrush(Palette.Berry2);
    private static readonly SolidColorBrush SoftBrush = FrozenBrush(Color.FromRgb(0x5D, 0x58, 0x73));
    private static readonly SolidColorBrush SelectionHighlightBrush = FrozenBrush(Color.FromRgb(0x3B, 0x82, 0xF6));

    private bool _hasDragged;
    private bool _dragging;
    private bool _dragMoved;
    private NativeMethods.POINT _dragStartScreenPx;
    private Pt _dragStartDipOrigin;
    private bool _spinnerRunning;
    private double _spinnerLast;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public ReportWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Focusable = false;

        _root.Margin = new Thickness(6, 4, 6, 8);
        Content = _root;

        var fill = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Colors.White, 0),
                new(Color.FromRgb(0xEE, 0xF0, 0xFF), 1),
            },
            new Point(0, 0), new Point(0, 1));
        fill.Freeze();

        _card.CornerRadius = new CornerRadius(22);
        _card.Background = fill;
        _card.BorderBrush = Berry2Brush;
        _card.BorderThickness = new Thickness(2.5);
        _card.Padding = new Thickness(18);
        _card.Effect = new DropShadowEffect
        {
            Color = Color.FromArgb(0x66, 0, 0, 0),
            BlurRadius = 14,
            ShadowDepth = 3,
            Opacity = 0.4,
        };
        _card.Child = _layout;
        _root.Children.Add(_card);

        _collapseButton = MakeCircleButton(isClose: false, ToggleExpanded);
        _closeButton = MakeCircleButton(isClose: true, CloseCard);

        BuildStaticHeader();
        HookCardPointer();
    }

    public ReportCardState State => _state;

    /// <summary>True when Windows excluded the report card from desktop screen capture.</summary>
    public bool ExcludedFromCapture { get; private set; }

    public void ShowLoading(string question)
    {
        _hasDragged = false;
        _state.ShowLoading(question);
        Present();
    }

    public void Show(ResearchReport report)
    {
        _state.ShowReport(report);
        Present();
    }

    public void ShowError(string message)
    {
        _state.ShowError(message);
        Present();
    }

    public void ToggleExpanded()
    {
        if (!_state.CanExpand) return;
        _state.ToggleExpanded();
        Present();
    }

    public void CloseCard()
    {
        _state.Close();
        _hasDragged = false;
        SetSpinnerActive(false);
        Hide();
    }

    /// <summary>Renders the visible card (including drop-shadow padding) cleanly to a PNG file for verification.</summary>
    public void SaveSnapshot(string path)
    {
        if (!IsVisible) Show();
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(_root);
        var w = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
        var h = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
        var rtb = new RenderTargetBitmap(w, h, 96.0 * dpi.DpiScaleX, 96.0 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        rtb.Render(_root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.ApplyNonActivatingToolStyle(hwnd);
        ExcludedFromCapture = NativeMethods.TryExcludeFromCapture(hwnd);
    }

    protected override void OnClosed(EventArgs e)
    {
        SetSpinnerActive(false);
        base.OnClosed(e);
    }

    private void Present()
    {
        RenderContent();
        ApplyFrameLayout();
        if (!IsVisible) Show();
        // Ensure card floats above OverlayWindow without activating.
        Topmost = false;
        Topmost = true;
        SetSpinnerActive(_state.IsLoading);
    }

    private void BuildStaticHeader()
    {
        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _headerIcon.VerticalAlignment = VerticalAlignment.Top;
        _headerIcon.Margin = new Thickness(0, 3, 10, 0);
        Grid.SetColumn(_headerIcon, 0);
        header.Children.Add(_headerIcon);

        _titleText.FontFamily = Fonts.Display;
        _titleText.FontWeight = FontWeights.Bold;
        _titleText.FontSize = 20;
        _titleText.Foreground = InkBrush;
        _titleText.TextWrapping = TextWrapping.Wrap;
        _titleText.TextTrimming = TextTrimming.CharacterEllipsis;
        _titleText.LineHeight = 25;
        Grid.SetColumn(_titleText, 1);
        header.Children.Add(_titleText);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 0, 0, 0),
        };
        _collapseButton.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(_collapseButton);
        buttons.Children.Add(_closeButton);
        Grid.SetColumn(buttons, 2);
        header.Children.Add(buttons);

        _layout.Children.Add(header);
        _layout.Children.Add(_bodyHost);
    }

    private void RenderContent()
    {
        RenderHeaderIcon(_state.IsLoading);
        _titleText.Text = _state.HeaderTitle;
        _titleText.MaxHeight = _state.Expanded ? 80 : 54;
        _collapseButton.Visibility = _state.Expanded ? Visibility.Visible : Visibility.Collapsed;
        _card.Cursor = !_state.Expanded && _state.CanExpand ? Cursors.Hand : Cursors.Arrow;

        if (_state.Report is { } report)
        {
            _bodyHost.Content = _state.Expanded ? BuildExpandedBody(report) : BuildCollapsedPreview(report.PreviewText, "Click to read more");
        }
        else if (_state.Error is { } error)
        {
            _bodyHost.Content = _state.Expanded ? BuildExpandedError(error) : BuildCollapsedPreview(error, "Click to read details");
        }
        else
        {
            _bodyHost.Content = BuildLoadingBody();
        }
    }

    private UIElement BuildLoadingBody()
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var ringCanvas = new Canvas
        {
            Width = 18,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _spinnerRotate,
        };
        var track = new Ellipse
        {
            Width = 16,
            Height = 16,
            Stroke = new SolidColorBrush(Color.FromArgb(0x33, Palette.Berry2.R, Palette.Berry2.G, Palette.Berry2.B)),
            StrokeThickness = 2.2,
        };
        Canvas.SetLeft(track, 1);
        Canvas.SetTop(track, 1);
        ringCanvas.Children.Add(track);

        var arc = new System.Windows.Shapes.Path
        {
            Stroke = Berry2Brush,
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M 9,1 A 8,8 0 0 1 17,9"),
        };
        ringCanvas.Children.Add(arc);

        Grid.SetColumn(ringCanvas, 0);
        row.Children.Add(ringCanvas);

        var label = new TextBlock
        {
            Text = $"Doing some research on \u201C{_state.Question}\u201D",
            FontFamily = Fonts.Sans,
            FontSize = 14,
            Foreground = SoftBrush,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 44,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    private UIElement BuildCollapsedPreview(string text, string actionHint)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = text,
            FontFamily = Fonts.Sans,
            FontSize = 14,
            LineHeight = 20,
            Foreground = InkBrush,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 62,
        });
        stack.Children.Add(new TextBlock
        {
            Text = actionHint,
            FontFamily = Fonts.Mono,
            FontSize = 11,
            Foreground = Berry2Brush,
            Margin = new Thickness(0, 8, 0, 0),
        });
        return stack;
    }

    private UIElement BuildExpandedError(string error)
    {
        var workHeight = Math.Max(300, SystemParameters.WorkArea.Height);
        var cardHeight = ReportLayout.ComputeSize(_state, workHeight).Height;
        var scroller = new ScrollViewer
        {
            MaxHeight = Math.Max(100, cardHeight - 108),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        scroller.Content = BuildSelectableRichTextBox(
            [error], fontSize: 14, lineHeight: 21, paragraphGap: 0, copyAllText: error, scroller: scroller,
            margin: new Thickness(-5, 0, 6, 0));
        return scroller;
    }

    private UIElement BuildExpandedBody(ResearchReport report)
    {
        var workHeight = Math.Max(300, SystemParameters.WorkArea.Height);
        var cardHeight = ReportLayout.ComputeSize(_state, workHeight).Height;
        var maxBodyHeight = Math.Max(100, cardHeight - 108);
        var scroller = new ScrollViewer
        {
            MaxHeight = maxBodyHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var stack = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        if (report.Paragraphs.Count > 0)
        {
            stack.Children.Add(BuildSelectableRichTextBox(
                report.Paragraphs,
                fontSize: 15,
                lineHeight: 21,
                paragraphGap: 12,
                copyAllText: report.PlainText,
                scroller: scroller,
                margin: new Thickness(-5, 0, 0, report.Sources.Count > 0 ? 4 : 0)));
        }

        if (report.Sources.Count > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "SOURCES",
                FontFamily = Fonts.Mono,
                FontSize = 11,
                Foreground = SoftBrush,
                Margin = new Thickness(0, 8, 0, 4),
            });

            foreach (var source in report.Sources)
                stack.Children.Add(BuildSourceLink(source));
        }

        scroller.Content = stack;
        return scroller;
    }

    private RichTextBox BuildSelectableRichTextBox(
        IReadOnlyList<string> paragraphs,
        double fontSize,
        double lineHeight,
        double paragraphGap,
        string copyAllText,
        ScrollViewer scroller,
        Thickness margin)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = Fonts.Sans,
            FontSize = fontSize,
            Foreground = InkBrush,
        };

        for (var i = 0; i < paragraphs.Count; i++)
        {
            var isLast = i == paragraphs.Count - 1;
            doc.Blocks.Add(new Paragraph(new Run(paragraphs[i]))
            {
                Margin = new Thickness(0, 0, 0, isLast ? 0 : paragraphGap),
                LineHeight = lineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            });
        }

        var box = new RichTextBox(doc)
        {
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            IsDocumentEnabled = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = margin,
            Cursor = Cursors.IBeam,
            Focusable = true,
            IsInactiveSelectionHighlightEnabled = true,
            SelectionBrush = SelectionHighlightBrush,
            SelectionOpacity = 0.35,
            AutoWordSelection = false,
            AcceptsReturn = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        // Keep browser-style scroll + copy behavior inside the scrollable panel.
        box.PreviewMouseWheel += (_, e) =>
        {
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset - e.Delta * 0.5);
            e.Handled = true;
        };

        box.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (!box.Selection.IsEmpty)
            {
                Activate();
                box.Focus();
            }
        };

        box.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (!box.Selection.IsEmpty)
                e.Handled = true;
        };

        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && !box.Selection.IsEmpty)
            {
                TryCopyText(box.Selection.Text);
                e.Handled = true;
            }
        };

        var copySelectedItem = new MenuItem { Header = "Copy" };
        copySelectedItem.Click += (_, _) => TryCopyText(box.Selection.Text);

        var selectAllItem = new MenuItem { Header = "Select All" };
        selectAllItem.Click += (_, _) =>
        {
            Activate();
            box.Focus();
            box.SelectAll();
        };

        var copyAllItem = new MenuItem { Header = "Copy Full Report" };
        copyAllItem.Click += (_, _) => TryCopyText(copyAllText);

        var menu = new ContextMenu();
        menu.Items.Add(copySelectedItem);
        menu.Items.Add(selectAllItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(copyAllItem);
        box.ContextMenu = menu;
        box.ContextMenuOpening += (_, _) => copySelectedItem.IsEnabled = !box.Selection.IsEmpty;

        return box;
    }

    private TextBlock BuildSourceLink(ResearchSource source)
    {
        var tb = new TextBlock
        {
            Text = source.Title,
            FontFamily = Fonts.Sans,
            FontSize = 13,
            Foreground = Berry2Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 2, 0, 2),
            ToolTip = source.Url,
        };
        tb.MouseEnter += (_, _) => tb.TextDecorations = TextDecorations.Underline;
        tb.MouseLeave += (_, _) => tb.TextDecorations = null;
        tb.MouseLeftButtonDown += (_, e) => e.Handled = true;
        tb.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenUrl(source.Url);
        };

        var openItem = new MenuItem { Header = "Open in browser" };
        openItem.Click += (_, _) => OpenUrl(source.Url);
        var copyLinkItem = new MenuItem { Header = "Copy link address" };
        copyLinkItem.Click += (_, _) => TryCopyText(source.Url);
        var menu = new ContextMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(copyLinkItem);
        tb.ContextMenu = menu;
        return tb;
    }

    private static void OpenUrl(string url)
    {
        if (!WebResearchClient.IsSafeWebUrl(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { /* invalid or blocked shell handler */ }
    }

    private static void TryCopyText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var normalized = text.TrimEnd('\r', '\n');
        if (normalized.Length == 0) return;
        try
        {
            Clipboard.SetText(normalized);
        }
        catch { /* clipboard busy */ }
    }

    private void ApplyFrameLayout()
    {
        var wa = SystemParameters.WorkArea;
        var workArea = new RectBox(wa.Left, wa.Top, wa.Width, wa.Height);
        var size = ReportLayout.ComputeSize(_state, workArea.Height);

        Width = size.Width + 12;
        Height = size.Height + 12;

        if (!_hasDragged)
        {
            var frame = ReportLayout.ComputeTopRightFrame(workArea, size);
            Left = frame.X - 6;
            Top = frame.Y - 4;
        }
        else
        {
            var clamped = ReportLayout.ClampOrigin(new Pt(Left + 6, Top + 4), size, workArea);
            Left = clamped.X - 6;
            Top = clamped.Y - 4;
        }
    }

    private void RenderHeaderIcon(bool searching)
    {
        _headerIcon.Children.Clear();
        if (searching)
        {
            var circle = new Ellipse
            {
                Width = 11,
                Height = 11,
                Stroke = Berry2Brush,
                StrokeThickness = 2.2,
            };
            Canvas.SetLeft(circle, 1.5);
            Canvas.SetTop(circle, 1.5);
            _headerIcon.Children.Add(circle);
            _headerIcon.Children.Add(new Line
            {
                X1 = 10.8,
                Y1 = 10.8,
                X2 = 16,
                Y2 = 16,
                Stroke = Berry2Brush,
                StrokeThickness = 2.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
            return;
        }

        // Stylized report doc + search lens glyph matching SF Symbol doc.text.magnifyingglass.
        var page = new Rectangle
        {
            Width = 11,
            Height = 14,
            RadiusX = 2.2,
            RadiusY = 2.2,
            Stroke = Berry2Brush,
            StrokeThickness = 1.9,
        };
        Canvas.SetLeft(page, 1.5);
        Canvas.SetTop(page, 1.5);
        _headerIcon.Children.Add(page);

        var glass = new Ellipse
        {
            Width = 6.5,
            Height = 6.5,
            Fill = Brushes.White,
            Stroke = Berry2Brush,
            StrokeThickness = 1.9,
        };
        Canvas.SetLeft(glass, 8.5);
        Canvas.SetTop(glass, 7.5);
        _headerIcon.Children.Add(glass);

        _headerIcon.Children.Add(new Line
        {
            X1 = 14,
            Y1 = 13,
            X2 = 16.8,
            Y2 = 15.8,
            Stroke = Berry2Brush,
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
    }

    private static Border MakeCircleButton(bool isClose, Action onClick)
    {
        var canvas = new Canvas { Width = 14, Height = 14 };
        if (isClose)
        {
            canvas.Children.Add(new Line
            {
                X1 = 2.5,
                Y1 = 7,
                X2 = 11.5,
                Y2 = 7,
                Stroke = Brushes.White,
                StrokeThickness = 2.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
        }
        else
        {
            canvas.Children.Add(new Polyline
            {
                Points = { new Point(2.5, 9), new Point(7, 4.5), new Point(11.5, 9) },
                Stroke = Brushes.White,
                StrokeThickness = 2.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
            });
        }

        var button = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = Berry2Brush,
            Cursor = Cursors.Hand,
            Child = canvas,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        canvas.HorizontalAlignment = HorizontalAlignment.Center;
        canvas.VerticalAlignment = VerticalAlignment.Center;

        button.MouseLeftButtonDown += (_, e) => e.Handled = true;
        button.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        button.MouseRightButtonDown += (_, e) => e.Handled = true;
        button.MouseRightButtonUp += (_, e) => e.Handled = true;
        return button;
    }

    private void HookCardPointer()
    {
        _card.MouseLeftButtonDown += (_, e) =>
        {
            if (IsInteractiveDescendant(e.OriginalSource as DependencyObject)) return;
            if (!NativeMethods.GetCursorPos(out var screenPx)) return;
            e.Handled = true;
            _dragging = true;
            _dragMoved = false;
            _dragStartScreenPx = screenPx;
            _dragStartDipOrigin = new Pt(Left, Top);
            _card.CaptureMouse();
        };

        _card.MouseMove += (_, _) =>
        {
            if (!_dragging || !NativeMethods.GetCursorPos(out var nowPx)) return;
            var dxPx = nowPx.X - _dragStartScreenPx.X;
            var dyPx = nowPx.Y - _dragStartScreenPx.Y;
            if (!_dragMoved && Math.Abs(dxPx) <= 4 && Math.Abs(dyPx) <= 4) return;

            _dragMoved = true;
            _hasDragged = true;
            _card.Cursor = Cursors.SizeAll;

            var scaleX = 1.0;
            var scaleY = 1.0;
            if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            {
                scaleX = target.TransformFromDevice.M11;
                scaleY = target.TransformFromDevice.M22;
            }
            var wa = SystemParameters.WorkArea;
            var workArea = new RectBox(wa.Left, wa.Top, wa.Width, wa.Height);
            var size = ReportLayout.ComputeSize(_state, workArea.Height);
            var desired = new Pt(_dragStartDipOrigin.X + dxPx * scaleX + 6, _dragStartDipOrigin.Y + dyPx * scaleY + 4);
            var clamped = ReportLayout.ClampOrigin(desired, size, workArea);
            Left = clamped.X - 6;
            Top = clamped.Y - 4;
        };

        _card.MouseLeftButtonUp += (_, e) =>
        {
            if (!_dragging) return;
            e.Handled = true;
            var moved = _dragMoved;
            _dragging = false;
            _dragMoved = false;
            _card.ReleaseMouseCapture();
            _card.Cursor = !_state.Expanded && _state.CanExpand ? Cursors.Hand : Cursors.Arrow;
            if (!moved && _state.CanExpand && !_state.Expanded)
                ToggleExpanded();
        };

        _card.MouseRightButtonDown += (_, e) =>
        {
            if (_state.Expanded || !_state.CanExpand) return;
            e.Handled = true;
        };

        _card.MouseRightButtonUp += (_, e) =>
        {
            if (_state.Expanded || !_state.CanExpand) return;
            e.Handled = true;
            ToggleExpanded();
        };

        _card.LostMouseCapture += (_, _) =>
        {
            _dragging = false;
            _dragMoved = false;
            _card.Cursor = !_state.Expanded && _state.CanExpand ? Cursors.Hand : Cursors.Arrow;
        };
    }

    private static bool IsInteractiveDescendant(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is System.Windows.Controls.Primitives.ScrollBar
                or System.Windows.Controls.Primitives.TextBoxBase)
                return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void SetSpinnerActive(bool on)
    {
        if (on == _spinnerRunning) return;
        _spinnerRunning = on;
        if (on)
        {
            _spinnerLast = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnSpinnerFrame;
        }
        else
        {
            CompositionTarget.Rendering -= OnSpinnerFrame;
        }
    }

    private void OnSpinnerFrame(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _spinnerLast, 0, 0.05);
        _spinnerLast = now;
        _spinnerRotate.Angle = (_spinnerRotate.Angle + dt * 360.0) % 360.0;
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
