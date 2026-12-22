using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace YtDownloader.App;

/// <summary>One of the icons in Icons.xaml, in the colour of the text around it.</summary>
public sealed class Icon : FrameworkElement
{
    /// <summary>Material icons are drawn on a square of this size, above the line y = 0.</summary>
    const double Square = 960;

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(Icon),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        if (Data is null) return;
        double scale = Size / Square;
        drawingContext.PushTransform(new MatrixTransform(scale, 0, 0, scale, (ActualWidth - Size) / 2, (ActualHeight - Size) / 2 + Size));
        drawingContext.DrawGeometry(Foreground, null, Data);
        drawingContext.Pop();
    }
}

/// <summary>Cuts round corners into a picture.</summary>
public sealed class Rounded : Decorator
{
    public double Radius { get; set; } = 16;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Clip = new RectangleGeometry(new Rect(RenderSize), Radius, Radius);
    }
}

/// <summary>
/// The app's round shape with nine soft bumps. While it is busy it turns and goes from one shape to the next, as Google's
/// loading indicator does, with the same shapes, order and times (LoadingIndicator.kt and MaterialShapes.kt).
/// </summary>
public sealed class Cookie : FrameworkElement
{
    /// <summary>How many directions from the middle each shape is measured in.</summary>
    const int Points = 360;
    /// <summary>Seconds from one shape to the next, and for a whole turn on top of the quarter turn that each brings.</summary>
    const double Step = 0.65, Turn = 4.666;
    /// <summary>Turned by this much, the shape with nine bumps looks the same.</summary>
    const double Bump = 360 / 9.0;

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(Cookie),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(nameof(IsBusy), typeof(bool), typeof(Cookie),
        new FrameworkPropertyMetadata(false, (o, _) => ((Cookie)o).Move()));
    static readonly DependencyProperty TimeProperty = DependencyProperty.Register("Time", typeof(double), typeof(Cookie),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>How far it has come back to its own shape, from 0 to 1.</summary>
    static readonly DependencyProperty RestProperty = DependencyProperty.Register("Rest", typeof(double), typeof(Cookie),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    static readonly double[][] Shapes = AllShapes();
    bool _moving;
    double[] _from = Shapes[0];
    double _fromAngle;

    public Cookie() => IsVisibleChanged += (_, _) => Move();

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

    void Move()
    {
        bool move = IsBusy && IsVisible && Motion.IsOn;
        if (move == _moving) return;
        if (!move)
        {
            // Goes back to its own shape from whatever it is just now, and on to where that stands straight.
            (_from, _fromAngle) = At((double)GetValue(TimeProperty));
            Motion.Go(this, RestProperty, 1, Spring.DefaultSpatial, jump: !IsVisible, from: 0);
        }
        _moving = move;
        BeginAnimation(TimeProperty, move ? Motion.Clock() : null);
    }

    /// <summary>The shape and how far it is turned, in degrees, after a time.</summary>
    static (double[] Shape, double Angle) At(double time)
    {
        int step = (int)(time / Step);
        double part = 1 + Spring.Morph.After(-1, 0, time - step * Step).Distance;
        return (Between(Shapes[step % Shapes.Length], Shapes[(step + 1) % Shapes.Length], part), 360 * time / Turn + 90 * (step + part));
    }

    static double[] Between(double[] from, double[] to, double part) => [.. from.Zip(to, (a, b) => a + (b - a) * part)];

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        double size = Math.Min(ActualWidth, ActualHeight) / 2, rest = (double)GetValue(RestProperty);
        if (size <= 0) return;
        var (shape, angle) = _moving ? At((double)GetValue(TimeProperty))
            : rest == 1 ? (Shapes[0], 0)
            : (Between(_from, Shapes[0], rest), _fromAngle + (Math.Ceiling(_fromAngle / Bump) * Bump - _fromAngle) * rest);
        Point Edge(int i)
        {
            double at = (i * 360.0 / Points + angle) * Math.PI / 180;
            return new Point(ActualWidth / 2 + size * shape[i] * Math.Sin(at), ActualHeight / 2 - size * shape[i] * Math.Cos(at));
        }
        var outline = new StreamGeometry();
        using (var draw = outline.Open())
        {
            draw.BeginFigure(Edge(0), true, true);
            draw.PolyLineTo([.. Enumerable.Range(1, Points - 1).Select(Edge)], true, true);
        }
        outline.Freeze();
        drawingContext.DrawGeometry(Fill, null, outline);
    }

    // ---- The shapes, as the distance of their edge from the middle in every direction ----

    static double[][] AllShapes()
    {
        double[][] shapes =
        [
            Star(9, 0.5),
            Polygon(1, true, (0.5, -0.009, 0.172), (1.030, 0.365, 0.164), (0.828, 0.970, 0.169)),
            Polygon(2, true, (0.961, 0.039, 0.426), (1.001, 0.428, 0), (1.000, 0.609, 1)),
            Star(8, 0.15),
            Polygon(4, false, (1.237, 1.236, 0.258), (0.5, 0.918, 0.233)),
            [.. Enumerable.Range(0, Points).Select(i => Oval((i * 360.0 / Points + 45) * Math.PI / 180))],
            Polygon(10, false, (0.193, 0.277, 0.053), (0.176, 0.055, 0.053)),
        ];
        // None sticks out while it turns, and the app's own shape fills its place at rest.
        double largest = shapes[0].Max();
        return [.. shapes.Select(shape => shape.Select(r => r / Math.Max(largest, shape.Max())).ToArray())];
    }

    static double Oval(double angle) => 0.64 / Math.Sqrt(Math.Pow(0.64 * Math.Sin(angle), 2) + Math.Pow(Math.Cos(angle), 2));

    static double[] Star(int bumps, double round) => Outline([.. Enumerable.Range(0, bumps * 2).Select(i =>
    {
        double angle = i * Math.PI / bumps, radius = i % 2 == 0 ? 1 : 0.8;
        return (new Point(radius * Math.Sin(angle), -radius * Math.Cos(angle)), round);
    })]);

    /// <summary>Repeats a few corners, measured on a square from 0 to 1, around its middle. Every second time they can be mirrored.</summary>
    static double[] Polygon(int times, bool mirrored, params (double X, double Y, double Round)[] corners)
    {
        var polar = corners.Select(c => (Angle: Math.Atan2(c.Y - 0.5, c.X - 0.5), Radius: Math.Sqrt(Math.Pow(c.X - 0.5, 2) + Math.Pow(c.Y - 0.5, 2)) * 2, Round: c.Round * 2)).ToList();
        var all = new List<(Point, double)>();
        int sections = mirrored ? times * 2 : times;
        double section = 2 * Math.PI / sections;
        for (int s = 0; s < sections; s++)
            for (int i = 0; i < polar.Count; i++)
            {
                bool back = mirrored && s % 2 == 1;
                var (angle, radius, round) = polar[back ? polar.Count - 1 - i : i];
                // The first corner lies on the line it is mirrored in, and is there once.
                if (back && i == polar.Count - 1) continue;
                double at = section * s + (back ? section - angle + 2 * polar[0].Angle : angle);
                all.Add((new Point(radius * Math.Cos(at), radius * Math.Sin(at)), round));
            }
        return Outline(all);
    }

    /// <summary>Rounds the corners of a polygon around 0,0 and measures it.</summary>
    static double[] Outline(List<(Point At, double Round)> corners)
    {
        int count = corners.Count;
        // How much of its two sides each corner would need, and what there is for it.
        var cuts = new double[count];
        for (int i = 0; i < count; i++)
        {
            Vector before = corners[(i + count - 1) % count].At - corners[i].At, after = corners[(i + 1) % count].At - corners[i].At;
            cuts[i] = corners[i].Round / Math.Tan(Math.Abs(Vector.AngleBetween(before, after)) * Math.PI / 360);
        }
        double Share(int i, int other) => Math.Min(1, (corners[other].At - corners[i].At).Length / Math.Max(1e-9, cuts[i] + cuts[other]));
        var edge = new List<Point>();
        for (int i = 0; i < count; i++)
        {
            int previous = (i + count - 1) % count, next = (i + 1) % count;
            Point at = corners[i].At;
            Vector before = corners[previous].At - at, after = corners[next].At - at;
            before.Normalize();
            after.Normalize();
            double cut = cuts[i] * Math.Min(Share(i, previous), Share(i, next));
            Point from = at + before * cut, to = at + after * cut;
            const int Pieces = 24;
            var middle = before + after;
            if (cut < 1e-6 || middle.Length < 1e-6)
            {
                edge.Add(at);
                continue;
            }
            // The round corner is part of a circle that touches both sides where they are cut.
            double half = Math.Abs(Vector.AngleBetween(before, after)) * Math.PI / 360;
            middle.Normalize();
            Point center = at + middle * (cut / Math.Cos(half));
            double start = Math.Atan2(from.Y - center.Y, from.X - center.X), turn = Math.IEEERemainder(Math.Atan2(to.Y - center.Y, to.X - center.X) - start, 2 * Math.PI);
            double radius = (from - center).Length;
            for (int p = 0; p <= Pieces; p++) edge.Add(new Point(center.X + radius * Math.Cos(start + turn * p / Pieces), center.Y + radius * Math.Sin(start + turn * p / Pieces)));
        }
        return [.. Enumerable.Range(0, Points).Select(i => Reach(edge, i * 2 * Math.PI / Points))];
    }

    /// <summary>How far the edge is from the middle in one direction: clockwise from the top.</summary>
    static double Reach(List<Point> edge, double angle)
    {
        var way = new Vector(Math.Sin(angle), -Math.Cos(angle));
        double reach = 0;
        for (int i = 0; i < edge.Count; i++)
        {
            Vector a = (Vector)edge[i], side = edge[(i + 1) % edge.Count] - edge[i];
            double cross = Vector.CrossProduct(way, side);
            if (Math.Abs(cross) < 1e-12) continue;
            double along = Vector.CrossProduct(a, way) / cross, distance = Vector.CrossProduct(a, side) / cross;
            if (along is >= -1e-9 and <= 1 + 1e-9) reach = Math.Max(reach, distance);
        }
        return reach;
    }
}

/// <summary>
/// Progress as a line that runs in waves up to where it has come, with the rest as a flat track behind it.
/// Its measures and times are those of Google's (WavyProgressIndicator.kt).
/// </summary>
public sealed class Wave : FrameworkElement
{
    /// <summary>The gap is between the middles of two round ends, so that 4 of it can be seen.</summary>
    const double Thickness = 4, Crest = 3, Gap = 8;
    /// <summary>How long a wave is while it is known how far it is, and while it isn't. It moves by one in a second.</summary>
    const double Length = 40, ShortLength = 20;
    const int Follows = 500;
    /// <summary>Seconds until the two pieces that show that something is going on start over.</summary>
    const double Round = 1.75;

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), 0.0, (o, _) => ((Wave)o).Follow());
    public static readonly DependencyProperty IsIndeterminateProperty = Register(nameof(IsIndeterminate), false, (o, _) => ((Wave)o).Move());
    public static readonly DependencyProperty IsStillProperty = Register(nameof(IsStill), false, (o, _) => ((Wave)o).Move());
    public static readonly DependencyProperty LineProperty = Register<Brush?>(nameof(Line), null);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);
    static readonly DependencyProperty ShownProperty = Register("Shown", 0.0);
    static readonly DependencyProperty TimeProperty = Register("Time", 0.0);
    /// <summary>How high the waves are, from 0 to 1.</summary>
    static readonly DependencyProperty SwellProperty = Register("Swell", 0.0, (o, e) => { if (e.NewValue is 0.0) ((Wave)o).Move(); });
    /// <summary>How often a second it is drawn, or 0 while it lies still.</summary>
    int _rate;
    bool _isHigh;
    Window? _window;

    public Wave()
    {
        IsVisibleChanged += (_, _) => Move();
        Loaded += (_, _) => Watch(Window.GetWindow(this));
        Unloaded += (_, _) => Watch(null);
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public bool IsIndeterminate { get => (bool)GetValue(IsIndeterminateProperty); set => SetValue(IsIndeterminateProperty, value); }
    public bool IsStill { get => (bool)GetValue(IsStillProperty); set => SetValue(IsStillProperty, value); }
    public Brush? Line { get => (Brush?)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    void Follow()
    {
        Motion.Curve(this, ShownProperty, null, Math.Clamp(Value, 0, 1), IsVisible ? Follows : 0, Motion.Linear);
        Move();
    }

    /// <summary>What is in a window still counts as visible while the window is minimised, which can be for a whole download.</summary>
    void Watch(Window? window)
    {
        if (_window is not null) _window.StateChanged -= Window_StateChanged;
        _window = window;
        if (window is not null) window.StateChanged += Window_StateChanged;
        Move();
    }

    void Window_StateChanged(object? sender, EventArgs e) => Move();

    /// <summary>The line lies flat near its beginning and its end.</summary>
    void Swell()
    {
        bool high = !IsStill && Value is > 0.1 and < 0.95;
        if (high == _isHigh) return;
        _isHigh = high;
        Motion.Curve(this, SwellProperty, null, high ? 1 : 0, IsVisible ? Follows : 0, high ? Motion.Standard : Motion.Accelerate);
    }

    void Move()
    {
        Swell();
        bool seen = IsVisible && _window is not { WindowState: WindowState.Minimized } && Motion.IsOn;
        // A wave runs for as long as a download does, and half the usual number of pictures looks no different.
        int rate = !seen ? 0 : IsIndeterminate ? (IsStill ? 0 : 60) : _isHigh || (double)GetValue(SwellProperty) > 0 ? 30 : 0;
        if (rate == _rate) return;
        _rate = rate;
        var clock = rate == 0 ? null : Motion.Clock();
        if (clock is not null) Timeline.SetDesiredFrameRate(clock, rate);
        BeginAnimation(TimeProperty, clock);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        double left = Thickness / 2, width = ActualWidth - Thickness, middle = ActualHeight / 2, time = (double)GetValue(TimeProperty);
        if (width <= 0) return;
        Pen line = RoundPen(Line), track = RoundPen(Track);
        // How far the flat track has been drawn. Every piece of the line pushes it on.
        double flat = left;
        void Piece(double from, double to, double length, double height)
        {
            double start = left + from * width, end = left + to * width;
            if (end - start < 0.5) return;
            if (start - Gap > flat) drawingContext.DrawLine(track, new Point(flat, middle), new Point(start - Gap, middle));
            flat = Math.Max(flat, end + Gap);
            var shape = new StreamGeometry();
            using (var draw = shape.Open())
            {
                Point At(double x) => new(x, middle + height * Math.Sin((x / length - time) * 2 * Math.PI));
                draw.BeginFigure(At(start), false, false);
                for (double x = start + 1.5; x < end; x += 1.5) draw.LineTo(At(x), true, true);
                draw.LineTo(At(end), true, true);
            }
            shape.Freeze();
            drawingContext.DrawGeometry(null, line, shape);
        }
        if (!IsIndeterminate) Piece(0, (double)GetValue(ShownProperty), Length, Crest * (double)GetValue(SwellProperty));
        else if (_rate == 0) Piece(0.35, 0.65, ShortLength, Crest);
        else
        {
            // Two pieces run through it one after the other, the front of each ahead of its back.
            double at = time % Round;
            double Reached(double begin, double lasts) => Motion.Accelerate.GetSplineProgress(Math.Clamp((at - begin) / lasts, 0, 1));
            Piece(Reached(0.9, 0.85), Reached(0.65, 0.85), ShortLength, Crest);
            Piece(Reached(0.25, 1), Reached(0, 1), ShortLength, Crest);
        }
        if (flat >= left + width) return;
        drawingContext.DrawLine(track, new Point(flat, middle), new Point(left + width, middle));
        // A dot marks where it will be done.
        if (!IsIndeterminate) drawingContext.DrawEllipse(Line, null, new Point(left + width, middle), Thickness / 2, Thickness / 2);
    }

    static Pen RoundPen(Brush? brush)
    {
        var pen = new Pen(brush, Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    static DependencyProperty Register<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(Wave), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender, changed));
}

/// <summary>
/// The thick line under the two range sliders, coloured between them. It leaves a gap around each handle,
/// and marks where chapters begin.
/// </summary>
public sealed class RangeTrack : FrameworkElement
{
    /// <summary>How far a handle's middle stays from the line's ends: half the width of the sliders' thumbs.</summary>
    const double Inset = 12;
    /// <summary>Where the line begins and ends: with the outer edge of a handle that stands there.</summary>
    const double Edge = Inset - 2;
    const double Thickness = 16, Gap = 8, Outer = 8, Inner = 2, Mark = 2;

    public static readonly DependencyProperty StartProperty = Register(nameof(Start), 0.0);
    public static readonly DependencyProperty EndProperty = Register(nameof(End), 1.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 1.0);
    public static readonly DependencyProperty MarksProperty = Register<IReadOnlyList<double>?>(nameof(Marks), null);
    public static readonly DependencyProperty ChosenProperty = Register<Brush?>(nameof(Chosen), null);
    public static readonly DependencyProperty OnChosenProperty = Register<Brush?>(nameof(OnChosen), null);
    public static readonly DependencyProperty RestProperty = Register<Brush?>(nameof(Rest), null);
    public static readonly DependencyProperty OnRestProperty = Register<Brush?>(nameof(OnRest), null);

    public double Start { get => (double)GetValue(StartProperty); set => SetValue(StartProperty, value); }
    public double End { get => (double)GetValue(EndProperty); set => SetValue(EndProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    /// <summary>Where the marks are, on the same scale as Start and End.</summary>
    public IReadOnlyList<double>? Marks { get => (IReadOnlyList<double>?)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }
    public Brush? Chosen { get => (Brush?)GetValue(ChosenProperty); set => SetValue(ChosenProperty, value); }
    public Brush? OnChosen { get => (Brush?)GetValue(OnChosenProperty); set => SetValue(OnChosenProperty, value); }
    public Brush? Rest { get => (Brush?)GetValue(RestProperty); set => SetValue(RestProperty, value); }
    public Brush? OnRest { get => (Brush?)GetValue(OnRestProperty); set => SetValue(OnRestProperty, value); }

    double Room => Math.Max(1, ActualWidth - 2 * Inset);

    double PositionOf(double value) => Inset + Room * Math.Clamp(value / Math.Max(Maximum, 0.001), 0, 1);

    /// <summary>The value at a point on the line.</summary>
    public double ValueAt(double x) => Math.Clamp((x - Inset) / Room, 0, 1) * Maximum;

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        // The whole height can be clicked, not only the line.
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double start = PositionOf(Start), end = PositionOf(End), top = (ActualHeight - Thickness) / 2;
        void Piece(double from, double to, Brush? brush, double left, double right)
        {
            // Beside a handle at the very end there is no room for a piece that looks like one.
            if (to - from < Outer) return;
            left = Math.Min(left, (to - from) / 2);
            right = Math.Min(right, (to - from) / 2);
            var shape = new StreamGeometry();
            using (var draw = shape.Open())
            {
                void Corner(double radius, double x, double y) => draw.ArcTo(new Point(x, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                double bottom = top + Thickness;
                draw.BeginFigure(new Point(from + left, top), true, true);
                draw.LineTo(new Point(to - right, top), true, false);
                Corner(right, to, top + right);
                draw.LineTo(new Point(to, bottom - right), true, false);
                Corner(right, to - right, bottom);
                draw.LineTo(new Point(from + left, bottom), true, false);
                Corner(left, from, bottom - left);
                draw.LineTo(new Point(from, top + left), true, false);
                Corner(left, from + left, top);
            }
            shape.Freeze();
            drawingContext.DrawGeometry(brush, null, shape);
        }
        Piece(Edge, start - Gap, Rest, Outer, Inner);
        Piece(start + Gap, end - Gap, Chosen, Inner, Inner);
        Piece(end + Gap, ActualWidth - Edge, Rest, Inner, Outer);
        foreach (var mark in Marks ?? [])
        {
            double x = PositionOf(mark);
            if (Math.Abs(x - start) < Gap + Mark * 2 || Math.Abs(x - end) < Gap + Mark * 2) continue;
            drawingContext.DrawEllipse(x > start && x < end ? OnChosen : OnRest, null, new Point(x, ActualHeight / 2), Mark, Mark);
        }
    }

    static DependencyProperty Register<T>(string name, T value) =>
        DependencyProperty.Register(name, typeof(T), typeof(RangeTrack), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));
}
