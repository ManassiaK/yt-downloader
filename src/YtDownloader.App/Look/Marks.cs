using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace YtDownloader.App;

/// <summary>What shows whether something is on: the part of a switch, a tick box or a choice that moves.</summary>
public abstract class Mark : FrameworkElement
{
    public static readonly DependencyProperty IsOnProperty = Register(nameof(IsOn), false, (o, _) => ((Mark)o).Change());
    public static readonly DependencyProperty IsPressedProperty = Register(nameof(IsPressed), false, (o, _) => ((Mark)o).Change());
    /// <summary>The colour of its outline while it is off.</summary>
    public static readonly DependencyProperty LineProperty = Register<Brush?>(nameof(Line), null);
    /// <summary>What it is filled with while it is off.</summary>
    public static readonly DependencyProperty BackProperty = Register<Brush?>(nameof(Back), null);
    /// <summary>Its colour while it is on, and the colour of what lies on that.</summary>
    public static readonly DependencyProperty MainProperty = Register<Brush?>(nameof(Main), null);
    public static readonly DependencyProperty OnMainProperty = Register<Brush?>(nameof(OnMain), null);

    /// <summary>How far the colours have changed, from 0 for off to 1 for on.</summary>
    protected static readonly DependencyProperty ToneProperty = Register("Tone", 0.0);
    /// <summary>How far the part that moves has come, from 0 to 1.</summary>
    protected static readonly DependencyProperty PlaceProperty = Register("Place", 0.0);
    bool _isShown;

    protected Mark()
    {
        // One that comes up switched on doesn't switch itself on before your eyes.
        Loaded += (_, _) => _isShown = true;
        Unloaded += (_, _) => _isShown = false;
        SnapsToDevicePixels = true;
    }

    public bool IsOn { get => (bool)GetValue(IsOnProperty); set => SetValue(IsOnProperty, value); }
    public bool IsPressed { get => (bool)GetValue(IsPressedProperty); set => SetValue(IsPressedProperty, value); }
    public Brush? Line { get => (Brush?)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public Brush? Back { get => (Brush?)GetValue(BackProperty); set => SetValue(BackProperty, value); }
    public Brush? Main { get => (Brush?)GetValue(MainProperty); set => SetValue(MainProperty, value); }
    public Brush? OnMain { get => (Brush?)GetValue(OnMainProperty); set => SetValue(OnMainProperty, value); }

    protected double Tone => Math.Clamp((double)GetValue(ToneProperty), 0, 1);
    protected double Place => (double)GetValue(PlaceProperty);

    protected abstract void Change();

    private protected void Go(DependencyProperty property, double to, Spring how, Action? done = null) => Motion.Go(this, property, to, how, jump: !_isShown, done: done);

    /// <summary>Draws something at part of its strength.</summary>
    protected static void At(double strength, DrawingContext on, Action draw)
    {
        ArgumentNullException.ThrowIfNull(on);
        ArgumentNullException.ThrowIfNull(draw);
        if (strength <= 0) return;
        on.PushOpacity(strength);
        draw();
        on.Pop();
    }

    protected static DependencyProperty Register<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(Mark), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender, changed));
}

/// <summary>A switch. Its handle grows when it is pressed and when it is on, and swings a little as it arrives.</summary>
public sealed class SwitchMark : Mark
{
    const double Off = 16, On = 24, Pressed = 28;
    static readonly DependencyProperty GirthProperty = Register("Girth", Off);

    protected override Size MeasureOverride(Size availableSize) => new(52, 32);

    protected override void Change()
    {
        Go(ToneProperty, IsOn ? 1 : 0, Spring.DefaultEffects);
        Go(PlaceProperty, IsOn ? 1 : 0, Spring.FastSpatial);
        Go(GirthProperty, IsPressed ? Pressed : IsOn ? On : Off, Spring.FastSpatial);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        if (Tone < 1) drawingContext.DrawRoundedRectangle(Back, new Pen(Line, 2), new Rect(1, 1, 50, 30), 15, 15);
        At(Tone, drawingContext, () => drawingContext.DrawRoundedRectangle(Main, null, new Rect(0, 0, 52, 32), 16, 16));
        double radius = Math.Max(0, (double)GetValue(GirthProperty)) / 2;
        var middle = new Point(16 + 20 * Place, 16);
        if (Tone < 1) drawingContext.DrawEllipse(Line, null, middle, radius, radius);
        At(Tone, drawingContext, () =>
        {
            drawingContext.DrawEllipse(OnMain, null, middle, radius, radius);
            double size = 16 * radius * 2 / On, scale = size / 960;
            drawingContext.PushTransform(new MatrixTransform(scale, 0, 0, scale, middle.X - size / 2, middle.Y + size / 2));
            drawingContext.DrawGeometry(Main, null, Ui.Icon("Check"));
            drawingContext.Pop();
        });
    }
}

/// <summary>A tick box, whose tick is drawn as if by hand.</summary>
public sealed class TickMark : Mark
{
    static readonly Point Start = new(4.5, 9), Turn = new(7.4, 11.9), End = new(13.6, 5.6);

    protected override Size MeasureOverride(Size availableSize) => new(18, 18);

    protected override void Change()
    {
        if (IsOn)
        {
            Go(ToneProperty, 1, Spring.DefaultEffects);
            Go(PlaceProperty, 1, Spring.DefaultSpatial);
        }
        // The tick goes away with the colour below it, and is only then taken back.
        else Go(ToneProperty, 0, Spring.FastEffects, () => { if (!IsOn) Motion.Go(this, PlaceProperty, 0, Spring.FastEffects, jump: true); });
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        if (Tone < 1) drawingContext.DrawRoundedRectangle(Brushes.Transparent, new Pen(Line, 2), new Rect(1, 1, 16, 16), 1.5, 1.5);
        At(Tone, drawingContext, () =>
        {
            drawingContext.DrawRoundedRectangle(Main, null, new Rect(0, 0, 18, 18), 2.5, 2.5);
            double first = (Turn - Start).Length, second = (End - Turn).Length, drawn = Math.Clamp(Place, 0, 1) * (first + second);
            if (drawn <= 0) return;
            var tick = new StreamGeometry();
            using (var draw = tick.Open())
            {
                draw.BeginFigure(Start, false, false);
                draw.LineTo(Start + (Turn - Start) * Math.Min(1, drawn / first), true, false);
                if (drawn > first) draw.LineTo(Turn + (End - Turn) * ((drawn - first) / second), true, false);
            }
            tick.Freeze();
            drawingContext.DrawGeometry(null, new Pen(OnMain, 2) { StartLineCap = PenLineCap.Square, EndLineCap = PenLineCap.Square }, tick);
        });
    }
}

/// <summary>One choice of several: a ring whose dot springs up.</summary>
public sealed class DotMark : Mark
{
    protected override Size MeasureOverride(Size availableSize) => new(20, 20);

    protected override void Change()
    {
        Go(ToneProperty, IsOn ? 1 : 0, Spring.DefaultEffects);
        Go(PlaceProperty, IsOn ? 1 : 0, Spring.FastSpatial);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        var middle = new Point(10, 10);
        if (Tone < 1) drawingContext.DrawEllipse(null, new Pen(Line, 2), middle, 9, 9);
        At(Tone, drawingContext, () => drawingContext.DrawEllipse(null, new Pen(Main, 2), middle, 9, 9));
        double radius = Math.Max(0, 5 * Place);
        drawingContext.DrawEllipse(Main, null, middle, radius, radius);
    }
}

/// <summary>The handle of a slider. It gets thinner while it is held, and has a ring while the keyboard is on it.</summary>
public sealed class Handle : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = Register<Brush?>(nameof(Fill), null);
    public static readonly DependencyProperty IsHeldProperty = Register(nameof(IsHeld), false, (o, _) => ((Handle)o).Change());
    static readonly DependencyProperty GirthProperty = Register("Girth", 4.0);
    static readonly DependencyProperty RingProperty = Register("Ring", 0.0);
    bool _hasKeyboard;

    public Handle()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            DependencyObject? at = this;
            while (at is not null and not Slider) at = VisualTreeHelper.GetParent(at);
            if (at is not Slider slider) return;
            // After a click the slider has the keyboard too, but nobody is using it.
            slider.GotKeyboardFocus += (_, _) => Focus(InputManager.Current.MostRecentInputDevice is KeyboardDevice);
            slider.PreviewKeyDown += (_, _) => Focus(slider.IsKeyboardFocused);
            slider.LostKeyboardFocus += (_, _) => Focus(false);
            slider.PreviewMouseDown += (_, _) => Focus(false);
        };
    }

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public bool IsHeld { get => (bool)GetValue(IsHeldProperty); set => SetValue(IsHeldProperty, value); }

    void Focus(bool has)
    {
        _hasKeyboard = has;
        Change();
    }

    void Change()
    {
        Motion.Go(this, GirthProperty, IsHeld || _hasKeyboard ? 2 : 4, Spring.FastEffects);
        Motion.Go(this, RingProperty, _hasKeyboard ? 1 : 0, Spring.FastEffects);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        double girth = (double)GetValue(GirthProperty), ring = Math.Clamp((double)GetValue(RingProperty), 0, 1), x = ActualWidth / 2;
        if (ring > 0)
        {
            drawingContext.PushOpacity(ring);
            drawingContext.DrawRoundedRectangle(null, new Pen(Fill, 2), new Rect(x - 6, 1, 12, ActualHeight - 2), 6, 6);
            drawingContext.Pop();
        }
        double inset = 5 * ring;
        drawingContext.DrawRoundedRectangle(Fill, null, new Rect(x - girth / 2, inset, girth, ActualHeight - 2 * inset), girth / 2, girth / 2);
    }

    static DependencyProperty Register<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(Handle), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender, changed));
}
