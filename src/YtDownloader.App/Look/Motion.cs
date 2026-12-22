using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace YtDownloader.App;

/// <summary>
/// A spring that pulls something to its place. The numbers are those of Google's own apps
/// (m3.material.io/styles/motion, and the token files of Jetpack Compose).
/// </summary>
/// <param name="Damping">1 stops exactly at the end; less swings past it a little first.</param>
/// <param name="Stiffness">How hard it pulls: more is faster.</param>
sealed record Spring(double Damping, double Stiffness)
{
    /// <summary>For small parts that move or change their shape, such as a switch, a row or a menu.</summary>
    public static readonly Spring FastSpatial = new(0.6, 800);
    /// <summary>For larger parts that move.</summary>
    public static readonly Spring DefaultSpatial = new(0.8, 380);
    /// <summary>For colour and transparency, which never swing.</summary>
    public static readonly Spring FastEffects = new(1, 3800);
    /// <inheritdoc cref="FastEffects"/>
    public static readonly Spring DefaultEffects = new(1, 1600);
    /// <summary>For a whole page or what darkens it.</summary>
    public static readonly Spring SlowEffects = new(1, 800);
    /// <summary>For the loading shape, from one form to the next.</summary>
    public static readonly Spring Morph = new(0.6, 200);
    /// <summary>For a page after the mouse wheel. This one is by eye: about as quick as in Chrome.</summary>
    public static readonly Spring Scroll = new(1, 600);

    /// <summary>How far from the end something is after a time, and how fast it goes, given how far and how fast it was.</summary>
    public (double Distance, double Speed) After(double distance, double speed, double seconds)
    {
        double pull = Math.Sqrt(Stiffness);
        if (Damping >= 1)
        {
            double slope = speed + pull * distance, left = Math.Exp(-pull * seconds);
            return ((distance + slope * seconds) * left, (speed - pull * slope * seconds) * left);
        }
        double swing = pull * Math.Sqrt(1 - Damping * Damping), fade = Damping * pull;
        double other = (speed + fade * distance) / swing, rest = Math.Exp(-fade * seconds);
        double cos = Math.Cos(swing * seconds), sin = Math.Sin(swing * seconds);
        return (rest * (distance * cos + other * sin), rest * ((other * swing - fade * distance) * cos - (distance * swing + fade * other) * sin));
    }
}

/// <summary>
/// Moves the parts of the window. A part that gets a new place while it is still on its way keeps its
/// speed, so that a quick second press never makes it jerk.
/// </summary>
static class Motion
{
    sealed class Move(DependencyObject part, DependencyProperty property)
    {
        public DependencyObject Part => part;
        public DependencyProperty Property => property;
        public double At, Speed, To;
        public Spring How = Spring.DefaultEffects;
        public Action? Done;
    }

    static readonly List<Move> Moves = [];
    static TimeSpan? _last;
    static bool _running;

    /// <summary>False when animations are turned off in Windows.</summary>
    public static bool IsOn => SystemParameters.ClientAreaAnimation;

    /// <summary>
    /// Brings a value to where it belongs: with a spring, or at once when it should jump or Windows' animations are off.
    /// With a place to start from it begins there, at rest.
    /// </summary>
    public static void Go(DependencyObject part, DependencyProperty property, double to, Spring how, bool jump = false, double? from = null, Action? done = null)
    {
        var move = Moves.Find(m => m.Part == part && m.Property == property);
        if (jump || !IsOn)
        {
            if (move is not null) Moves.Remove(move);
            part.SetValue(property, to);
            done?.Invoke();
            return;
        }
        if (move is null)
        {
            move = new Move(part, property) { At = (double)part.GetValue(property) };
            Moves.Add(move);
            if (!_running) CompositionTarget.Rendering += Step;
            _running = true;
        }
        if (from is double start)
        {
            (move.At, move.Speed) = (start, 0);
            part.SetValue(property, start);
        }
        (move.To, move.How, move.Done) = (to, how, done);
    }

    /// <summary>Where a value is going, or null when it isn't moving.</summary>
    public static double? Goal(DependencyObject part, DependencyProperty property) => Moves.Find(m => m.Part == part && m.Property == property)?.To;

    static void Step(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _last) return; // It can be raised twice for one picture.
        // After a long pause it goes on from where it was and doesn't skip what would have been seen.
        double seconds = _last is { } last ? Math.Clamp((now - last).TotalSeconds, 0, 0.04) : 1 / 120.0;
        _last = now;
        foreach (var move in Moves.ToArray())
        {
            // An earlier one may have ended this one.
            if (!Moves.Contains(move)) continue;
            var (distance, speed) = move.How.After(move.At - move.To, move.Speed, seconds);
            bool there = Math.Abs(distance) < 0.002 && Math.Abs(speed) < 0.05;
            (move.At, move.Speed) = there ? (move.To, 0) : (move.To + distance, speed);
            if (there) Moves.Remove(move);
            move.Part.SetValue(move.Property, move.At);
            if (there) move.Done?.Invoke();
        }
        if (Moves.Count > 0) return;
        CompositionTarget.Rendering -= Step;
        _running = false;
        _last = null;
    }

    /// <summary>Changes a value along one of Google's curves in a fixed time.</summary>
    public static void Curve(UIElement part, DependencyProperty property, double? from, double to, int milliseconds, KeySpline curve)
    {
        if (!IsOn || milliseconds == 0)
        {
            part.BeginAnimation(property, null);
            part.SetValue(property, to);
            return;
        }
        var frames = new DoubleAnimationUsingKeyFrames();
        if (from is double start) frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, TimeSpan.Zero));
        frames.KeyFrames.Add(new SplineDoubleKeyFrame(to, TimeSpan.FromMilliseconds(milliseconds), curve));
        part.BeginAnimation(property, frames);
    }

    public static KeySpline Linear { get; } = Frozen(0, 0, 1, 1);
    public static KeySpline Standard { get; } = Frozen(0.2, 0, 0, 1);
    /// <summary>For what comes over the whole window.</summary>
    public static KeySpline Emphasized { get; } = Frozen(0.3, 0, 0, 1);
    public static KeySpline Accelerate { get; } = Frozen(0.3, 0, 0.8, 0.15);

    /// <summary>A clock in seconds that runs until it is stopped, for motion that repeats.</summary>
    public static DoubleAnimation Clock() => new(0, 86400, TimeSpan.FromSeconds(86400)) { RepeatBehavior = RepeatBehavior.Forever };

    /// <summary>A colour on the way from one to another. No colour at all counts as the other one, seen through.</summary>
    public static Brush? Mix(Brush? from, Brush? to, double part)
    {
        if (part >= 1 || (from ?? to) is not SolidColorBrush || (to ?? from) is not SolidColorBrush) return to;
        Color Of(Brush? brush, Brush? other) => brush is SolidColorBrush { Color: var color } ? color : ((SolidColorBrush)other!).Color with { A = 0 };
        Color a = Of(from, to), b = Of(to, from);
        byte Between(byte x, byte y) => (byte)Math.Round(x + (y - x) * Math.Max(part, 0));
        var mixed = new SolidColorBrush(Color.FromArgb(Between(a.A, b.A), Between(a.R, b.R), Between(a.G, b.G), Between(a.B, b.B)));
        mixed.Freeze();
        return mixed;
    }

    static KeySpline Frozen(double x1, double y1, double x2, double y2)
    {
        var curve = new KeySpline(x1, y1, x2, y2);
        curve.Freeze();
        return curve;
    }
}
