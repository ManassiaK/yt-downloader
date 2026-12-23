using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace YtDownloader.App;

/// <summary>
/// Holds what comes up over the window: a menu, a tip, the offer of a new version. It grows out of the side it belongs to
/// while it fades in, and goes back the same way.
/// </summary>
public sealed class Unfold : Decorator
{
    const double Folded = 0.8;

    public static readonly DependencyProperty IsShownProperty = DependencyProperty.Register(nameof(IsShown), typeof(bool), typeof(Unfold),
        new FrameworkPropertyMetadata(false, (o, e) => ((Unfold)o).OnShownChanged((bool)e.NewValue)));
    /// <summary>True until it has gone away completely. A popup that holds one stays open for as long.</summary>
    public static readonly DependencyProperty IsOutProperty = DependencyProperty.Register(nameof(IsOut), typeof(bool), typeof(Unfold), new FrameworkPropertyMetadata(false));
    static readonly DependencyProperty GrownProperty = DependencyProperty.Register("Grown", typeof(double), typeof(Unfold),
        new FrameworkPropertyMetadata(0.0, (o, e) => ((Unfold)o).Resize((double)e.NewValue)));

    readonly ScaleTransform _size = new(Folded, Folded);

    public Unfold()
    {
        RenderTransform = _size;
        Opacity = 0;
        // A popup has no place yet when what is in it is loaded.
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsShown || !IsLoaded) return;
            FindSide();
            Move();
        });
        Unloaded += (_, _) =>
        {
            Motion.Go(this, GrownProperty, 0, Spring.FastSpatial, jump: true);
            Motion.Go(this, OpacityProperty, 0, Spring.FastEffects, jump: true);
        };
    }

    public bool IsShown { get => (bool)GetValue(IsShownProperty); set => SetValue(IsShownProperty, value); }
    public bool IsOut { get => (bool)GetValue(IsOutProperty); set => SetValue(IsOutProperty, value); }

    void OnShownChanged(bool shown)
    {
        if (shown) SetCurrentValue(IsOutProperty, true);
        if (IsLoaded) Move();
        else if (!shown) SetCurrentValue(IsOutProperty, false);
    }

    void Move()
    {
        bool shown = IsShown;
        IsHitTestVisible = shown;
        Motion.Go(this, GrownProperty, shown ? 1 : 0, Spring.FastSpatial);
        Motion.Go(this, OpacityProperty, shown ? 1 : 0, Spring.FastEffects, done: () => { if (!IsShown) SetCurrentValue(IsOutProperty, false); });
    }

    /// <summary>A menu that had no room below what it belongs to stands above it, and then grows upwards.</summary>
    void FindSide()
    {
        if (TemplatedParent is not ComboBox { IsVisible: true } owner) return;
        bool above = PointToScreen(new Point(0, ActualHeight / 2)).Y < owner.PointToScreen(new Point(0, owner.ActualHeight / 2)).Y;
        RenderTransformOrigin = new Point(RenderTransformOrigin.X, above ? 1 : 0);
    }

    void Resize(double grown) => _size.ScaleX = _size.ScaleY = Folded + (1 - Folded) * grown;
}

/// <summary>Holds something that isn't always there, and makes room for it and takes the room back without a jump.</summary>
public sealed class Reveal : Decorator
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(Reveal),
        new FrameworkPropertyMetadata(false, (o, _) => ((Reveal)o).Move()));
    static readonly DependencyProperty RoomProperty = DependencyProperty.Register("Room", typeof(double), typeof(Reveal),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public Reveal()
    {
        Visibility = Visibility.Collapsed;
        Opacity = 0;
    }

    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    /// <summary>Whether it is its width that grows, and not its height.</summary>
    public bool IsSideways { get; set; }

    double Room => Math.Clamp((double)GetValue(RoomProperty), 0, 1);

    void Move()
    {
        bool open = IsOpen, jump = !IsLoaded;
        if (open) Visibility = Visibility.Visible;
        Motion.Go(this, OpacityProperty, open ? 1 : 0, Spring.DefaultEffects, jump);
        Motion.Go(this, RoomProperty, open ? 1 : 0, Spring.DefaultEffects, jump, done: () => { if (!IsOpen) Visibility = Visibility.Collapsed; });
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var size = base.MeasureOverride(constraint);
        ClipToBounds = Room < 1;
        return IsSideways ? new Size(size.Width * Room, size.Height) : new Size(size.Width, size.Height * Room);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is { } child)
            child.Arrange(new Rect(0, 0, Math.Max(arrangeSize.Width, IsSideways ? child.DesiredSize.Width : 0), Math.Max(arrangeSize.Height, IsSideways ? 0 : child.DesiredSize.Height)));
        return arrangeSize;
    }
}
