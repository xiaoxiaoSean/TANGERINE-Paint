using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TANGERINE_Paint;

internal sealed class CanvasViewport : Grid
{
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private readonly Canvas _surface = new() { Background = Brushes.White, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Image _preview = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Image _visibleRegion = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Ellipse _halo = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Ellipse _cursor = new() { Fill = Brushes.White, Stroke = Brushes.Gray, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Border _navBorder;
    private readonly Canvas _navigator = new() { Width = 1, Height = 1, Background = Brushes.Transparent, Focusable = false, ClipToBounds = true };
    private readonly Thumb _navigatorResize = new() { Width = 14, Height = 14, Cursor = Cursors.SizeNWSE, ToolTip = LanguageManager.Get("NavigatorResizeHint") };
    private readonly TextBlock _navigatorLimit = new() { Foreground = Brushes.SandyBrown, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer _navigatorLimitTimer = new() { Interval = TimeSpan.FromSeconds(1.7) };
    private readonly Image _thumb = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Rectangle _visible = new() { Stroke = Brushes.PeachPuff, StrokeThickness = 1.5, Fill = new SolidColorBrush(Color.FromArgb(35, 255, 202, 166)), IsHitTestVisible = false };
    private readonly TextBlock _percent = new() { Width = 59, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
    private readonly Slider _slider = new() { Minimum = 0, Maximum = 1, Width = 124, VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true, SmallChange = .04, LargeChange = .1 };
    private readonly DispatcherTimer _renderTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(45) };
    private readonly DispatcherTimer _overviewTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
    private PaintImage? _image, _overviewImage;
    private PaintSession.HeldTool? _held;
    private (Point Start, double Left, double Top, MouseButton Button)? _drag;
    private double _scale = 1, _lastHaloStop = double.NaN;
    private Size? _navigatorChosenSize;
    private bool _actualPixels, _resizeQueued;
    private bool _fit = true, _updating, _viewPending, _viewWorking, _overviewWorking, _dragNavigator;
    private int _document, _viewVersion;
    private CancellationTokenSource? _viewWork, _overviewWork;
    private Rect _miniRect;
    private Crop? _renderedCrop;

    public CanvasViewport()
    {
        ClipToBounds = true;
        var root = new Grid();
        root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _surface.Children.Add(_preview); _surface.Children.Add(_visibleRegion); _surface.Children.Add(_halo); _surface.Children.Add(_cursor);
        _scroll.Content = _surface; root.Children.Add(_scroll);
        _navigator.Children.Add(_thumb); _navigator.Children.Add(_visible); _navigator.Children.Add(_navigatorResize);
        _navigatorResize.Template = NavigatorHandleTemplate();
        SetLeft(_navigatorResize, 1); SetTop(_navigatorResize, 1);
        System.Windows.Automation.AutomationProperties.SetName(_navigatorResize, LanguageManager.Get("NavigatorResize"));
        _navBorder = new Border { Child = _navigator, Visibility = Visibility.Collapsed, BorderBrush = Brushes.SlateGray, BorderThickness = new(1), Background = new SolidColorBrush(Color.FromRgb(32, 28, 34)),
            Margin = new(0, 0, 15, 15), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        root.Children.Add(_navBorder);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 7, 12, 0) };
        Grid.SetRow(controls, 1); root.Children.Add(controls);
        controls.Children.Add(_navigatorLimit);
        controls.Children.Add(Command("－", LanguageManager.Get("ZoomOut"), () => Zoom(.8)));
        controls.Children.Add(_slider);
        controls.Children.Add(Command("＋", LanguageManager.Get("ZoomIn"), () => Zoom(1.25)));
        controls.Children.Add(_percent);
        controls.Children.Add(Command(LanguageManager.Get("FitWindow"), LanguageManager.Get("FitWindow"), Fit));
        controls.Children.Add(Command("100%", LanguageManager.Get("ActualPixels"), ActualPixels));
        System.Windows.Automation.AutomationProperties.SetName(_slider, LanguageManager.Get("ZoomLevel"));
        Children.Add(root);
        _scroll.SizeChanged += (_, _) => QueueResize();
        _scroll.ScrollChanged += (_, _) => UpdateView();
        _scroll.PreviewMouseWheel += Wheel;
        _scroll.PreviewMouseDown += PanStart; _scroll.PreviewMouseMove += PanMove; _scroll.PreviewMouseUp += PanEnd;
        _scroll.LostMouseCapture += (_, _) => EndPan();
        _navigator.MouseLeftButtonDown += (_, e) => { if (_navigatorResize.IsMouseOver || _navigatorResize.IsDragging) return; _dragNavigator = _navigator.CaptureMouse(); Navigate(e.GetPosition(_navigator)); e.Handled = true; };
        _navigator.MouseMove += (_, e) => { if (_dragNavigator && e.LeftButton == MouseButtonState.Pressed) Navigate(e.GetPosition(_navigator)); };
        _navigator.MouseLeftButtonUp += (_, e) => { _dragNavigator = false; _navigator.ReleaseMouseCapture(); e.Handled = true; };
        _navigator.LostMouseCapture += (_, _) => _dragNavigator = false;
        _navigatorResize.DragDelta += (_, e) => ResizeNavigatorByDrag(e.HorizontalChange, e.VerticalChange);
        _navigator.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) ResizeNavigatorByWheel(e.Delta);
            else if (e.Delta != 0) Zoom(e.Delta > 0 ? 1.25 : .8);
            e.Handled = true;
        };
        _navigatorLimitTimer.Tick += (_, _) => ClearNavigatorLimit();
        _slider.ValueChanged += (_, _) => { if (!_updating) { _actualPixels = _fit = false; double min = Minimum(); SetScale(min * Math.Pow(Maximum(min) / min, _slider.Value), null); } };
        _renderTimer.Tick += RenderTick; _overviewTimer.Tick += OverviewTick;
        Unloaded += (_, _) => { EndPan(); ClearNavigatorLimit(); _viewWork?.Cancel(); _overviewWork?.Cancel(); _renderTimer.Stop(); _overviewTimer.Stop(); };
    }

    private static Button Command(string content, string help, Action action)
    {
        var button = new Button { Content = content, ToolTip = help, Margin = new(3, 0, 3, 0), Padding = new(5, 2, 5, 2), MinWidth = 26 };
        button.Click += (_, _) => action(); return button;
    }
    public void SetImage(PaintImage? image, PaintSession.HeldTool? held, bool changedDocument)
    {
        _held = held;
        if (changedDocument) { ++_document; _overviewImage = null; _preview.Source = _visibleRegion.Source = _thumb.Source = null; _renderedCrop = null; _viewWork?.Cancel(); _overviewWork?.Cancel(); }
        bool altered = !ReferenceEquals(_image, image);
        _image = image;
        if (image is null) { UpdateNavigatorVisibility(); UpdateCursor(); EndPan(); return; }
        if (changedDocument)
        {
            _actualPixels = false; _fit = true; ApplyNavigatorSize(false); SetScale(Minimum(), null);
            _scroll.ScrollToHorizontalOffset(0); _scroll.ScrollToVerticalOffset(0);
        }
        UpdateCursor();
        if (altered || changedDocument) { QueueView(); if (!_overviewWorking) _overviewTimer.Start(); }
    }
    private void QueueResize()
    {
        if (_resizeQueued) return;
        _resizeQueued = true;
        // A maximize/restore changes the ScrollViewer during layout. Read its settled size.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _resizeQueued = false;
            if (!IsLoaded || _image is null) return;
            ApplyNavigatorSize(false);
            var fit = Minimum();
            if (_fit || !_actualPixels && _scale < fit) SetScale(fit, null);
            else { UpdateZoomControls(); UpdateView(); }
        });
    }
    private double Minimum() => _image is { } image ? Math.Max(1e-10, Math.Min(
        Math.Max(1, _scroll.ActualWidth) / image.Width,
        Math.Max(1, _scroll.ActualHeight) / image.Height)) : 1;
    private static double Maximum(double fit) => Math.Max(32, fit);
    internal double ZoomScale => _scale;
    internal bool HasOverview => _thumb.Source is not null;
    internal bool NavigatorVisible => _navBorder.Visibility == Visibility.Visible;
    internal double HorizontalOffset => _scroll.HorizontalOffset;
    internal void Zoom(double delta, Point? anchor = null)
    {
        _fit = false;
        var next = _scale * delta;
        if (next >= Minimum()) _actualPixels = false;
        SetScale(next, anchor);
    }
    internal void Fit() { _actualPixels = false; _fit = true; SetScale(Minimum(), null); }
    internal void ActualPixels() { _actualPixels = true; _fit = false; SetScale(1, null); }
    private void SetScale(double zoom, Point? anchor)
    {
        if (_image is not { } image) return;
        var where = anchor ?? new Point(_scroll.ViewportWidth * .5, _scroll.ViewportHeight * .5);
        var sourceX = (_scroll.HorizontalOffset + where.X) / _scale;
        var sourceY = (_scroll.VerticalOffset + where.Y) / _scale;
        var minimum = Minimum();
        _scale = Math.Clamp(zoom, _actualPixels ? Math.Min(1, minimum) : minimum, Maximum(minimum));
        if (!_actualPixels && _scale <= minimum * 1.00001) _fit = true;
        _surface.Width = _preview.Width = image.Width * _scale;
        _surface.Height = _preview.Height = image.Height * _scale;
        PlaceRegion();
        if (IsLoaded) _scroll.UpdateLayout();
        _scroll.ScrollToHorizontalOffset(sourceX * _scale - where.X); _scroll.ScrollToVerticalOffset(sourceY * _scale - where.Y);
        UpdateZoomControls(); UpdateCursor(); UpdateView();
    }
    private void UpdateZoomControls()
    {
        double min = Minimum(), max = Maximum(min);
        _updating = true;
        try
        {
            _slider.Value = max > min ? Math.Clamp(Math.Log(_scale / min) / Math.Log(max / min), 0, 1) : 0;
            _percent.Text = (_scale * 100).ToString(_scale < .05 ? "0.00" : "0.#", CultureInfo.InvariantCulture) + "%";
        }
        finally { _updating = false; }
    }
    private void PlaceRegion()
    {
        if (_renderedCrop is not { } r) return;
        SetLeft(_visibleRegion, r.X * _scale); SetTop(_visibleRegion, r.Y * _scale);
        _visibleRegion.Width = r.Width * _scale; _visibleRegion.Height = r.Height * _scale;
    }
    private static void SetLeft(UIElement e, double x) => Canvas.SetLeft(e, x);
    private static void SetTop(UIElement e, double y) => Canvas.SetTop(e, y);
    internal static double HaloSpread(double projectedDiameter) => Math.Clamp(23 - projectedDiameter * .58, 3, 22);
    private void UpdateCursor()
    {
        if (_image is null || _held is not { } h) { _cursor.Visibility = _halo.Visibility = Visibility.Collapsed; return; }
        var diameter = h.Settings.Width * _scale;
        var x = (h.Point.X + .5) * _scale; var y = (h.Point.Y + .5) * _scale;
        var spread = HaloSpread(diameter); var haloDiameter = diameter + 2 * spread;
        _cursor.Width = _cursor.Height = diameter;
        _cursor.StrokeThickness = Math.Min(1, diameter * .2);
        SetLeft(_cursor, x - diameter / 2); SetTop(_cursor, y - diameter / 2);
        _halo.Width = _halo.Height = haloDiameter;
        SetLeft(_halo, x - haloDiameter / 2); SetTop(_halo, y - haloDiameter / 2);
        // Keep the blue at the perimeter even when the white center fills most of the ellipse.
        var stop = diameter / haloDiameter;
        if (stop != _lastHaloStop)
        {
            _lastHaloStop = stop;
            var color = Color.FromArgb(142, 62, 154, 255);
            var brush = new RadialGradientBrush(color, Color.FromArgb(0, 38, 110, 255));
            brush.GradientStops.Insert(1, new(color, stop)); brush.Freeze();
            _halo.Fill = brush;
        }
        _cursor.Visibility = _halo.Visibility = Visibility.Visible;
    }
    private void UpdateNavigatorVisibility()
    {
        bool visible = _image is not null && _scale > Minimum() * 1.00001;
        _navBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            ClearNavigatorLimit();
            if (_navigatorResize.IsDragging) _navigatorResize.CancelDrag();
        }
        if (!visible && _dragNavigator) { _dragNavigator = false; _navigator.ReleaseMouseCapture(); }
    }

    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (_image is null) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) Zoom(e.Delta > 0 ? 1.25 : .8, e.GetPosition(_scroll));
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset - e.Delta);
        else _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }
    private void PanStart(object sender, MouseButtonEventArgs e)
    {
        if (_image is null || !_surface.IsMouseOver || Mouse.Captured is not null ||
            e.ChangedButton is not (MouseButton.Left or MouseButton.Middle) ||
            _scroll.ScrollableWidth == 0 && _scroll.ScrollableHeight == 0) return;
        if (!_scroll.CaptureMouse()) return;
        _drag = (e.GetPosition(_scroll), _scroll.HorizontalOffset, _scroll.VerticalOffset, e.ChangedButton);
        _scroll.Cursor = Cursors.SizeAll; e.Handled = true;
    }
    private void PanMove(object sender, MouseEventArgs e)
    {
        if (_drag is not { } drag) return;
        if ((drag.Button == MouseButton.Left ? e.LeftButton : e.MiddleButton) != MouseButtonState.Pressed) { EndPan(); return; }
        var at = e.GetPosition(_scroll);
        _scroll.ScrollToHorizontalOffset(drag.Left + drag.Start.X - at.X);
        _scroll.ScrollToVerticalOffset(drag.Top + drag.Start.Y - at.Y);
        e.Handled = true;
    }
    private void PanEnd(object sender, MouseButtonEventArgs e)
    {
        if (_drag is not { } drag || e.ChangedButton != drag.Button) return;
        EndPan(); e.Handled = true;
    }
    private void EndPan()
    {
        if (_drag is null) return;
        _drag = null; _scroll.ClearValue(CursorProperty);
        if (ReferenceEquals(Mouse.Captured, _scroll)) _scroll.ReleaseMouseCapture();
    }
    internal bool PanWithKey(Key key)
    {
        if (_image is null) return false;
        int x = key == Key.Left ? -1 : key == Key.Right ? 1 : 0;
        int y = key == Key.Up ? -1 : key == Key.Down ? 1 : 0;
        if (x == 0 && y == 0) return false;
        if (x != 0) _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset + x * 64);
        if (y != 0) _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + y * 64);
        return true;
    }

    internal void Navigate(Point p)
    {
        if (!NavigatorVisible || _miniRect.IsEmpty || _miniRect.Width <= 0 || _miniRect.Height <= 0) return;
        _scroll.ScrollToHorizontalOffset(Math.Clamp((p.X - _miniRect.X) / _miniRect.Width, 0, 1) * _surface.Width - _scroll.ViewportWidth * .5);
        _scroll.ScrollToVerticalOffset(Math.Clamp((p.Y - _miniRect.Y) / _miniRect.Height, 0, 1) * _surface.Height - _scroll.ViewportHeight * .5);
    }
    private void UpdateView()
    {
        if (_image is not { } image || _surface.Width <= 0 || _surface.Height <= 0) return;
        UpdateNavigatorVisibility();
        UpdateMini();
        ++_viewVersion; _viewWork?.Cancel(); QueueView();
    }
    private void QueueView() { _viewPending = true; if (!_viewWorking) _renderTimer.Start(); }
    private async void RenderTick(object? sender, EventArgs e)
    {
        _renderTimer.Stop();
        if (_image is not { } image || !_viewPending || _viewWorking || _scroll.ViewportWidth < 1 || _scroll.ViewportHeight < 1) return;
        _viewPending = false; _viewWorking = true; int version = _viewVersion, document = _document;
        using var cts = _viewWork = new();
        try
        {
            int x = (int)Math.Clamp(Math.Floor(_scroll.HorizontalOffset / _scale), 0, image.Width - 1d);
            int y = (int)Math.Clamp(Math.Floor(_scroll.VerticalOffset / _scale), 0, image.Height - 1d);
            int w = (int)Math.Clamp(Math.Ceiling(_scroll.ViewportWidth / _scale) + 2, 1, image.Width - (double)x);
            int h = (int)Math.Clamp(Math.Ceiling(_scroll.ViewportHeight / _scale) + 2, 1, image.Height - (double)y);
            var r = new Crop(x, y, w, h); var dpi = VisualTreeHelper.GetDpi(_scroll);
            int tw = (int)Math.Clamp(Math.Ceiling(w * _scale * dpi.DpiScaleX), 1, Math.Min(w, 3840));
            int th = (int)Math.Clamp(Math.Ceiling(h * _scale * dpi.DpiScaleY), 1, Math.Min(h, 2560));
            var rendered = await Task.Run(() => image.Render(r, tw, th, cts.Token), cts.Token);
            if (document != _document || version != _viewVersion) return;
            _visibleRegion.Source = rendered; _renderedCrop = r; PlaceRegion();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is System.IO.IOException or OutOfMemoryException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
        finally { _viewWork = null; _viewWorking = false; if (_viewPending) _renderTimer.Start(); }
    }
    private async void OverviewTick(object? sender, EventArgs e)
    {
        _overviewTimer.Stop();
        if (_image is not { } image || _overviewWorking || ReferenceEquals(image, _overviewImage)) return;
        _overviewWorking = true; int version = _document; using var cts = _overviewWork = new();
        try
        {
            var ratio = Math.Min(1, 900d / Math.Max(image.Width, image.Height));
            var bmp = await Task.Run(() => image.Render(new(0, 0, image.Width, image.Height), Math.Max(1, (int)(ratio * image.Width)), Math.Max(1, (int)(ratio * image.Height)), cts.Token), cts.Token);
            if (_document != version) return;
            _overviewImage = image; _preview.Source = _thumb.Source = bmp;
            UpdateNavigatorImage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is System.IO.IOException or OutOfMemoryException or UnauthorizedAccessException) { _overviewImage = image; System.Diagnostics.Trace.TraceWarning(ex.Message); }
        finally { _overviewWork = null; _overviewWorking = false; if (_image is not null && !ReferenceEquals(_image, _overviewImage)) _overviewTimer.Start(); }
    }
    private static ControlTemplate NavigatorHandleTemplate()
    {
        var glyph = new FrameworkElementFactory(typeof(Path));
        glyph.SetValue(Path.DataProperty, Geometry.Parse("M 1,9 L 1,1 9,1 M 3,7 L 3,3 7,3"));
        glyph.SetValue(Shape.StrokeProperty, Brushes.PeachPuff);
        glyph.SetValue(Shape.StrokeThicknessProperty, 1.2);
        glyph.SetValue(MarginProperty, new Thickness(2));
        var background = new FrameworkElementFactory(typeof(Border));
        background.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(215, 32, 28, 34)));
        background.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        background.AppendChild(glyph);
        return new(typeof(Thumb)) { VisualTree = background };
    }

    internal Size NavigatorSize => new(_navigator.Width, _navigator.Height);
    internal Rect NavigatorImageBounds => _miniRect;
    internal void ResizeNavigatorByDrag(double dx, double dy)
    {
        if (!NavigatorVisible) return;
        _navigatorChosenSize = new(Math.Max(1, _navigator.Width - dx), Math.Max(1, _navigator.Height - dy));
        ApplyNavigatorSize(true);
    }
    internal void ResizeNavigatorByWheel(int delta)
    {
        if (!NavigatorVisible || delta == 0) return;
        double factor = Math.Pow(1.15, delta / 120d);
        _navigatorChosenSize = new(_navigator.Width * factor, _navigator.Height * factor);
        ApplyNavigatorSize(true);
    }
    private void ApplyNavigatorSize(bool showLimit)
    {
        if (_scroll.ActualWidth <= 0 || _scroll.ActualHeight <= 0) return;
        var viewport = new Size(_scroll.ActualWidth, _scroll.ActualHeight);
        var desired = _navigatorChosenSize ?? new Size(viewport.Width / 8, viewport.Height / 7);
        var size = ClampNavigatorSize(desired, viewport, out var limit);
        _navigator.Width = size.Width; _navigator.Height = size.Height;
        if (showLimit)
        {
            _navigatorChosenSize = size;
            if (limit != 0)
            {
                _navigatorLimit.Text = limit > 0 ? LanguageManager.Get("NavigatorMax") : LanguageManager.Get("NavigatorMin");
                _navigatorLimit.Visibility = Visibility.Visible;
                _navigatorLimitTimer.Stop(); _navigatorLimitTimer.Start();
            }
            else ClearNavigatorLimit();
        }
        UpdateNavigatorImage();
    }
    internal static Size ClampNavigatorSize(Size desired, Size viewport, out int limit)
    {
        // Same area bounds as PhotoViewer. Also keep the corner handle usable and the panel inside the viewport.
        var maxW = Math.Max(1, viewport.Width - 22); var maxH = Math.Max(1, viewport.Height - 22);
        var area = Math.Max(1, viewport.Width * viewport.Height);
        var maxArea = Math.Min(maxW * maxH, area / 4);
        var minArea = Math.Min(maxArea, area / 200);
        var minW = Math.Min(24, Math.Min(maxW, maxArea));
        var minH = Math.Min(24, Math.Min(maxH, maxArea / minW));
        var w = Math.Clamp(desired.Width, minW, maxW);
        var h = Math.Clamp(desired.Height, minH, maxH);
        limit = w < desired.Width || h < desired.Height ? 1 : w > desired.Width || h > desired.Height ? -1 : 0;
        if (w * h > maxArea)
        {
            double factor = Math.Sqrt(maxArea / (w * h));
            w = Math.Max(minW, Math.Min(w * factor, maxArea / minH));
            h = Math.Max(minH, Math.Min(h * factor, maxArea / w));
            limit = 1;
        }
        else if (w * h < minArea)
        {
            double factor = Math.Sqrt(minArea / (w * h));
            w = Math.Min(maxW, w * factor);
            h = Math.Min(maxH, Math.Max(h * factor, minArea / w));
            w = Math.Min(maxW, Math.Max(w, minArea / h));
            limit = -1;
        }
        return new(w, h);
    }
    private void ClearNavigatorLimit()
    {
        _navigatorLimitTimer.Stop(); _navigatorLimit.Visibility = Visibility.Collapsed;
    }
    private void UpdateNavigatorImage()
    {
        if (_image is not { } image) return;
        var ratio = Math.Min(_navigator.Width / image.Width, _navigator.Height / image.Height);
        _thumb.Width = image.Width * ratio; _thumb.Height = image.Height * ratio;
        _miniRect = new((_navigator.Width - _thumb.Width) * .5, (_navigator.Height - _thumb.Height) * .5, _thumb.Width, _thumb.Height);
        SetLeft(_thumb, _miniRect.X); SetTop(_thumb, _miniRect.Y);
        UpdateMini();
    }

    private void UpdateMini()
    {
        if (_miniRect.Width <= 0 || _miniRect.Height <= 0 || _surface.Width <= 0 || _surface.Height <= 0) return;
        var left = Math.Clamp(_scroll.HorizontalOffset / _surface.Width, 0, 1); var top = Math.Clamp(_scroll.VerticalOffset / _surface.Height, 0, 1);
        _visible.Width = Math.Min(_miniRect.Width * (1 - left), _miniRect.Width * _scroll.ViewportWidth / _surface.Width);
        _visible.Height = Math.Min(_miniRect.Height * (1 - top), _miniRect.Height * _scroll.ViewportHeight / _surface.Height);
        SetLeft(_visible, _miniRect.X + left * _miniRect.Width); SetTop(_visible, _miniRect.Y + top * _miniRect.Height);
    }
}
