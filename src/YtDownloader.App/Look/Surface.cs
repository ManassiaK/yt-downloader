using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace YtDownloader.App;

/// <summary>
/// The shape behind everything that can be pressed. It tints under the pointer, sends a soft ripple out from
/// where it was pressed, turns squarer while it is held down, and fades from one colour to the next.
/// The strengths and times are those of Google's own ripple (material-web, ripple.ts).
/// </summary>
public sealed class Surface : Decorator
{
    const double HoverTint = 0.08, PressTint = 0.10;
    const int Grow = 450, FadeIn = 105, FadeOut = 375, LeastPress = 225;

    public static readonly DependencyProperty FillProperty = Register<Brush?>(nameof(Fill), null, (o, e) => ((Surface)o).OnFillChanged((Brush?)e.OldValue));
    public static readonly DependencyProperty StrokeProperty = Register<Brush?>(nameof(Stroke), null);
    public static readonly DependencyProperty StrokeWidthProperty = Register(nameof(StrokeWidth), 1.0);
    public static readonly DependencyProperty CornerProperty = Register(nameof(Corner), new CornerRadius(999), (o, e) => ((Surface)o).OnCornerChanged((CornerRadius)e.OldValue));
    /// <summary>Every corner while it is held down. Not set, it follows from the height, as it does for buttons.</summary>
    public static readonly DependencyProperty PressedCornerProperty = Register(nameof(PressedCorner), double.NaN);
    /// <summary>The least a corner is rounded under the pointer. Only rows have it, and only they swing: a button must not.</summary>
    public static readonly DependencyProperty HoverCornerProperty = Register(nameof(HoverCorner), double.NaN);
    public static readonly DependencyProperty IsPressedProperty = Register(nameof(IsPressed), false, (o, e) => ((Surface)o).OnPressedChanged((bool)e.NewValue));
    /// <summary>
    /// True for the line of a menu that the arrow keys are on, which looks as if the pointer were on it, and for a button
    /// under the pointer: while it is held down the pointer counts as being on the button, and not on this.
    /// </summary>
    public static readonly DependencyProperty IsLitProperty = Register(nameof(IsLit), false);
    /// <summary>False for something that can't be pressed itself, and so shouldn't look as if it could.</summary>
    public static readonly DependencyProperty ReactsProperty = Register(nameof(Reacts), true);

    // These run from 0 to 1 and are what moves.
    static readonly DependencyProperty NearProperty = Register("Near", 0.0);
    static readonly DependencyProperty SquareProperty = Register("Square", 0.0);
    static readonly DependencyProperty TurnProperty = Register("Turn", 1.0);
    static readonly DependencyProperty FadeProperty = Register("Fade", 1.0);
    static readonly DependencyProperty RippleProperty = Register("Ripple", 0.0);
    static readonly DependencyProperty RippleTintProperty = Register("RippleTint", 0.0);

    readonly DispatcherTimer _letGo = new();
    CornerRadius _before, _drawn;
    Brush? _fillBefore;
    Point _pressedAt;
    long _pressedWhen;
    bool _isShown;

    public Surface()
    {
        // What it looks like at first is no change to be seen.
        Loaded += (_, _) => _isShown = true;
        Unloaded += (_, _) => _isShown = false;
        _letGo.Tick += (_, _) => EndRipple();
    }

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush? Stroke { get => (Brush?)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public double StrokeWidth { get => (double)GetValue(StrokeWidthProperty); set => SetValue(StrokeWidthProperty, value); }
    public CornerRadius Corner { get => (CornerRadius)GetValue(CornerProperty); set => SetValue(CornerProperty, value); }
    public double PressedCorner { get => (double)GetValue(PressedCornerProperty); set => SetValue(PressedCornerProperty, value); }
    public double HoverCorner { get => (double)GetValue(HoverCornerProperty); set => SetValue(HoverCornerProperty, value); }
    public bool IsPressed { get => (bool)GetValue(IsPressedProperty); set => SetValue(IsPressedProperty, value); }
    public bool IsLit { get => (bool)GetValue(IsLitProperty); set => SetValue(IsLitProperty, value); }
    public bool Reacts { get => (bool)GetValue(ReactsProperty); set => SetValue(ReactsProperty, value); }

    double Value(DependencyProperty property) => (double)GetValue(property);

    bool IsRow => !double.IsNaN(HoverCorner);

    /// <summary>Google keeps the shape of a button from bouncing, and lets a row's.</summary>
    Spring ShapeSpring => IsRow ? Spring.FastSpatial : Spring.DefaultEffects;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if ((e.Property != IsMouseOverProperty && e.Property != IsLitProperty) || !Reacts) return;
        InvalidateVisual();
        if (IsRow) Motion.Go(this, NearProperty, IsMouseOver || IsLit ? 1 : 0, ShapeSpring);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (TemplatedParent is not ButtonBase) SetCurrentValue(IsPressedProperty, false);
    }

    // A button says itself when it is pressed, also from the keyboard. A list's row doesn't, and
    // isn't pressed when a button or a box in it is.
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPreviewMouseLeftButtonDown(e);
        if (TemplatedParent is ButtonBase) return;
        for (var at = e.OriginalSource as DependencyObject; at is Visual && at != this; at = VisualTreeHelper.GetParent(at))
            if (at is TextBoxBase or ButtonBase) return;
        SetCurrentValue(IsPressedProperty, true);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (TemplatedParent is not ButtonBase) SetCurrentValue(IsPressedProperty, false);
    }

    void OnPressedChanged(bool pressed)
    {
        if (!Reacts) return;
        Motion.Go(this, SquareProperty, pressed ? 1 : 0, ShapeSpring);
        _letGo.Stop();
        if (pressed)
        {
            // From the keyboard it starts in the middle.
            _pressedAt = Mouse.LeftButton == MouseButtonState.Pressed ? Mouse.GetPosition(this) : new Point(ActualWidth / 2, ActualHeight / 2);
            _pressedWhen = Environment.TickCount64;
            Motion.Curve(this, RippleProperty, 0, 1, Grow, Motion.Standard);
            Motion.Curve(this, RippleTintProperty, null, 1, FadeIn, Motion.Linear);
            return;
        }
        // The ripple of the quickest click is still there long enough to be seen.
        long left = LeastPress - (Environment.TickCount64 - _pressedWhen);
        if (left <= 0) EndRipple();
        else
        {
            _letGo.Interval = TimeSpan.FromMilliseconds(left);
            _letGo.Start();
        }
    }

    void EndRipple()
    {
        _letGo.Stop();
        Motion.Curve(this, RippleTintProperty, null, 0, FadeOut, Motion.Linear);
    }

    void OnCornerChanged(CornerRadius before)
    {
        if (!_isShown) return;
        _before = Value(TurnProperty) == 1 ? before : _drawn;
        Motion.Go(this, TurnProperty, 1, ShapeSpring, from: 0);
    }

    void OnFillChanged(Brush? before)
    {
        // Light and dark change places everywhere at once.
        _fillBefore = Motion.Mix(_fillBefore, before, Value(FadeProperty));
        Motion.Go(this, FadeProperty, 1, Spring.DefaultEffects, jump: !_isShown || Theme.IsChanging, from: 0);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var stroke = Stroke;
        double edge = stroke is null ? 0 : StrokeWidth;
        if (ActualWidth <= edge || ActualHeight <= edge) return;
        var area = new Rect(edge / 2, edge / 2, ActualWidth - edge, ActualHeight - edge);
        var shape = Outline(area);
        // Something always has to be drawn for the pointer to find.
        drawingContext.DrawGeometry(Motion.Mix(_fillBefore, Fill, Value(FadeProperty)) ?? Brushes.Transparent, stroke is null ? null : new Pen(stroke, edge), shape);

        double hover = Reacts && (IsMouseOver || IsLit) ? HoverTint : 0, ripple = Value(RippleTintProperty) * PressTint;
        if (hover <= 0 && ripple <= 0) return;
        var tint = TextElement.GetForeground(this);
        drawingContext.PushClip(shape);
        if (hover > 0)
        {
            drawingContext.PushOpacity(hover);
            drawingContext.DrawRectangle(tint, null, area);
            drawingContext.Pop();
        }
        if (ripple > 0 && tint is SolidColorBrush { Color: var color })
        {
            // It grows until its solid part fills the shape, and drifts to the middle on its way.
            double longest = Math.Max(ActualWidth, ActualHeight), grown = Value(RippleProperty), first = longest * 0.2;
            double last = Math.Sqrt(ActualWidth * ActualWidth + ActualHeight * ActualHeight) + 10 + Math.Max(0.35 * longest, 75);
            double radius = (first + (last - first) * grown) / 2;
            var middle = new Point(_pressedAt.X + (ActualWidth / 2 - _pressedAt.X) * grown, _pressedAt.Y + (ActualHeight / 2 - _pressedAt.Y) * grown);
            var soft = new RadialGradientBrush([new(color, 0), new(color, 0.65), new(Color.FromArgb(0, color.R, color.G, color.B), 1)]);
            soft.Freeze();
            drawingContext.PushOpacity(ripple);
            drawingContext.DrawEllipse(soft, null, middle, radius, radius);
            drawingContext.Pop();
        }
        drawingContext.Pop();
    }

    StreamGeometry Outline(Rect area)
    {
        double largest = Math.Min(area.Width, area.Height) / 2, square = Value(SquareProperty), turn = Value(TurnProperty), near = Value(NearProperty);
        double pressed = Math.Min(double.IsNaN(PressedCorner) ? (ActualHeight < 48 ? 8 : 12) : PressedCorner, largest);
        double Turned(double before, double now) => Math.Max(0, Math.Min(before, largest) * (1 - turn) + Math.Min(now, largest) * turn);
        double Round(double radius)
        {
            if (near != 0) radius += (Math.Max(radius, Math.Min(HoverCorner, largest)) - radius) * near;
            return Math.Clamp(radius + (pressed - radius) * square, 0, largest);
        }
        CornerRadius b = _before, c = Corner;
        _drawn = new CornerRadius(Turned(b.TopLeft, c.TopLeft), Turned(b.TopRight, c.TopRight), Turned(b.BottomRight, c.BottomRight), Turned(b.BottomLeft, c.BottomLeft));
        double topLeft = Round(_drawn.TopLeft), topRight = Round(_drawn.TopRight), bottomRight = Round(_drawn.BottomRight), bottomLeft = Round(_drawn.BottomLeft);
        var shape = new StreamGeometry();
        using (var draw = shape.Open())
        {
            void Corner(double radius, double x, double y) => draw.ArcTo(new Point(x, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            draw.BeginFigure(new Point(area.Left + topLeft, area.Top), true, true);
            draw.LineTo(new Point(area.Right - topRight, area.Top), true, false);
            Corner(topRight, area.Right, area.Top + topRight);
            draw.LineTo(new Point(area.Right, area.Bottom - bottomRight), true, false);
            Corner(bottomRight, area.Right - bottomRight, area.Bottom);
            draw.LineTo(new Point(area.Left + bottomLeft, area.Bottom), true, false);
            Corner(bottomLeft, area.Left, area.Bottom - bottomLeft);
            draw.LineTo(new Point(area.Left, area.Top + topLeft), true, false);
            Corner(topLeft, area.Left + topLeft, area.Top);
        }
        shape.Freeze();
        return shape;
    }

    static DependencyProperty Register<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(Surface), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender, changed));
}
