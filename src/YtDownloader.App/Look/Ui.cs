using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace YtDownloader.App;

/// <summary>What the app's styles need to know about a control beyond its own properties.</summary>
public static class Ui
{
    /// <summary>The icon in front of a button's text, or the button's only content.</summary>
    public static readonly DependencyProperty IconProperty = Attach<Geometry?>("Icon", null);
    /// <summary>A corner larger than half the height gives a pill.</summary>
    public static readonly DependencyProperty CornerProperty = Attach("Corner", new CornerRadius(999));
    /// <summary>The name above what is typed in a text box.</summary>
    public static readonly DependencyProperty LabelProperty = Attach<string?>("Label", null);
    /// <summary>Shown in a text box while it is empty.</summary>
    public static readonly DependencyProperty HintProperty = Attach<string?>("Hint", null);
    /// <summary>The smaller second line of a choice.</summary>
    public static readonly DependencyProperty SupportProperty = Attach<string?>("Support", null);
    /// <summary>True for a text box that holds something that can't be used, and for a message about a problem.</summary>
    public static readonly DependencyProperty IsWrongProperty = Attach("IsWrong", false);
    /// <summary>True for progress that has stopped for now: its line lies flat.</summary>
    public static readonly DependencyProperty IsStillProperty = Attach("IsStill", false);
    /// <summary>How large a button's icon is.</summary>
    public static readonly DependencyProperty IconSizeProperty = Attach("IconSize", 20.0);
    /// <summary>Fades something in and out. It starts out invisible.</summary>
    public static readonly DependencyProperty IsShownProperty = Attach("IsShown", false, OnShown);
    /// <summary>A width that changes smoothly.</summary>
    public static readonly DependencyProperty BreadthProperty = Attach("Breadth", double.NaN, OnBreadth);
    /// <summary>How far something is turned, which changes smoothly.</summary>
    public static readonly DependencyProperty AngleProperty = Attach("Angle", 0.0, OnAngle);
    /// <summary>Whether the mouse wheel moves a page smoothly.</summary>
    public static readonly DependencyProperty GlidesProperty = Attach("Glides", false, OnGlides);

    public static Geometry? GetIcon(DependencyObject o) => (Geometry?)Get(o, IconProperty);
    public static void SetIcon(DependencyObject o, Geometry? value) => Set(o, IconProperty, value);
    public static CornerRadius GetCorner(DependencyObject o) => (CornerRadius)Get(o, CornerProperty)!;
    public static void SetCorner(DependencyObject o, CornerRadius value) => Set(o, CornerProperty, value);
    public static string? GetLabel(DependencyObject o) => (string?)Get(o, LabelProperty);
    public static void SetLabel(DependencyObject o, string? value) => Set(o, LabelProperty, value);
    public static string? GetHint(DependencyObject o) => (string?)Get(o, HintProperty);
    public static void SetHint(DependencyObject o, string? value) => Set(o, HintProperty, value);
    public static string? GetSupport(DependencyObject o) => (string?)Get(o, SupportProperty);
    public static void SetSupport(DependencyObject o, string? value) => Set(o, SupportProperty, value);
    public static bool GetIsWrong(DependencyObject o) => (bool)Get(o, IsWrongProperty)!;
    public static void SetIsWrong(DependencyObject o, bool value) => Set(o, IsWrongProperty, value);
    public static bool GetIsStill(DependencyObject o) => (bool)Get(o, IsStillProperty)!;
    public static void SetIsStill(DependencyObject o, bool value) => Set(o, IsStillProperty, value);
    public static double GetIconSize(DependencyObject o) => (double)Get(o, IconSizeProperty)!;
    public static void SetIconSize(DependencyObject o, double value) => Set(o, IconSizeProperty, value);
    public static bool GetIsShown(DependencyObject o) => (bool)Get(o, IsShownProperty)!;
    public static void SetIsShown(DependencyObject o, bool value) => Set(o, IsShownProperty, value);
    public static double GetBreadth(DependencyObject o) => (double)Get(o, BreadthProperty)!;
    public static void SetBreadth(DependencyObject o, double value) => Set(o, BreadthProperty, value);
    public static double GetAngle(DependencyObject o) => (double)Get(o, AngleProperty)!;
    public static void SetAngle(DependencyObject o, double value) => Set(o, AngleProperty, value);
    public static bool GetGlides(DependencyObject o) => (bool)Get(o, GlidesProperty)!;
    public static void SetGlides(DependencyObject o, bool value) => Set(o, GlidesProperty, value);

    /// <summary>One of the app's icons by name, for controls made in code.</summary>
    internal static Geometry Icon(string name) => (Geometry)Application.Current.FindResource("Icon" + name);

    static void OnShown(DependencyObject o, DependencyPropertyChangedEventArgs e) =>
        Motion.Go(o, UIElement.OpacityProperty, (bool)e.NewValue ? 1 : 0, Spring.FastEffects, jump: o is not FrameworkElement { IsLoaded: true });

    static void OnBreadth(DependencyObject o, DependencyPropertyChangedEventArgs e) =>
        Motion.Go(o, FrameworkElement.WidthProperty, (double)e.NewValue, Spring.DefaultEffects, jump: o is not FrameworkElement { IsLoaded: true });

    static void OnAngle(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        var element = (UIElement)o;
        if (element.RenderTransform is not RotateTransform { IsFrozen: false } turn) element.RenderTransform = turn = new RotateTransform();
        Motion.Go(turn, RotateTransform.AngleProperty, (double)e.NewValue, Spring.FastSpatial, jump: o is not FrameworkElement { IsLoaded: true });
    }

    // ---- The mouse wheel ----

    /// <summary>How far Chrome scrolls for each of the three lines that Windows asks for by default.</summary>
    const double WheelLine = 100 / 3.0;
    static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached("Offset", typeof(double), typeof(Ui),
        new FrameworkPropertyMetadata(0.0, (o, e) => ((ScrollViewer)o).ScrollToVerticalOffset((double)e.NewValue)));

    static void OnGlides(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is ScrollViewer view && (bool)e.NewValue) view.PreviewMouseWheel += Scroll;
    }

    static void Scroll(object sender, MouseWheelEventArgs e)
    {
        var view = (ScrollViewer)sender;
        // A menu that hangs open over the page scrolls by itself.
        if (view.ScrollableHeight <= 0 || Mouse.Captured is not null || e.OriginalSource is not Visual at || !view.IsAncestorOf(at)) return;
        e.Handled = true;
        int lines = SystemParameters.WheelScrollLines;
        double step = lines < 0 ? view.ViewportHeight : lines * WheelLine;
        double now = view.VerticalOffset, going = Motion.Goal(view, OffsetProperty) ?? now;
        double to = Math.Clamp(going - e.Delta / 120.0 * step, 0, view.ScrollableHeight);
        // One that is already on its way keeps its speed.
        Motion.Go(view, OffsetProperty, to, Spring.Scroll, from: Motion.Goal(view, OffsetProperty) is null ? now : null);
    }

    static DependencyProperty Attach<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.RegisterAttached(name, typeof(T), typeof(Ui), new FrameworkPropertyMetadata(value, changed));

    static object? Get(DependencyObject o, DependencyProperty property)
    {
        ArgumentNullException.ThrowIfNull(o);
        return o.GetValue(property);
    }

    static void Set(DependencyObject o, DependencyProperty property, object? value)
    {
        ArgumentNullException.ThrowIfNull(o);
        o.SetValue(property, value);
    }
}

/// <summary>
/// The corners of a row in a list whose rows are separate pieces: round where the list begins and ends,
/// nearly square between two rows. Takes the row, its AlternationIndex and the number of rows.
/// </summary>
public sealed class SegmentCorner : IMultiValueConverter
{
    const double Outer = 16, Inner = 4;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values is not [DependencyObject row, int index, int count]) return new CornerRadius(Inner);
        // The AlternationIndex says when a row has moved, but in a long list it is wrong after a jump: WPF goes on
        // counting from the last row it made. So the place itself comes from the list.
        if (ItemsControl.ItemsControlFromItemContainer(row)?.ItemContainerGenerator.IndexFromContainer(row) is int place and >= 0) index = place;
        double top = index == 0 ? Outer : Inner, bottom = index == count - 1 ? Outer : Inner;
        return new CornerRadius(top, top, bottom, bottom);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
