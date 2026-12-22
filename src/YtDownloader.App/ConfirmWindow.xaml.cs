using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace YtDownloader.App;

/// <summary>
/// A question with two answers, in the app's own look. ShowDialog gives true only for yes. It comes down into place
/// and goes back up with the distance, times and curves of Google's dialogs (material-web, dialog/internal/animations.ts).
/// </summary>
public partial class ConfirmWindow : Window
{
    const double Distance = 50, Folded = 0.35;
    /// <summary>The answer, once there is one.</summary>
    bool? _answer;
    bool _isGone;

    public ConfirmWindow(string question, string detail, string yes, string no)
    {
        InitializeComponent();
        QuestionText.Text = question;
        DetailText.Text = detail;
        YesButton.Content = yes;
        NoButton.Content = no;
        Loaded += (_, _) =>
        {
            NoButton.Focus();
            (Owner as MainWindow)?.Darken(true);
            double height = Card.ActualHeight;
            // The window keeps its size while the card in it grows and shrinks.
            Whole.Height = height;
            Card.VerticalAlignment = VerticalAlignment.Top;
            Card.Height = height * Folded;
            Move(Card, HeightProperty, height, 500, Motion.Emphasized);
            Move(Slide, TranslateTransform.YProperty, 0, 500, Motion.Emphasized);
            Move(Card, OpacityProperty, 1, 50, Motion.Linear);
            Move(Words, OpacityProperty, 1, 200, Motion.Linear, wait: 50);
            Move(Answers, OpacityProperty, 1, 150, Motion.Linear, wait: 150);
        };
    }

    void Yes_Click(object sender, RoutedEventArgs e) => Answer(true);

    void No_Click(object sender, RoutedEventArgs e) => Answer(false);

    void Key_Down(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Answer(false);
    }

    void Answer(bool yes)
    {
        if (_answer is not null) return;
        _answer = yes;
        (Owner as MainWindow)?.Darken(false);
        Move(Slide, TranslateTransform.YProperty, -Distance, 150, Motion.Accelerate);
        Move(Card, HeightProperty, Card.ActualHeight * Folded, 150, Motion.Accelerate);
        Move(Words, OpacityProperty, 0, 100, Motion.Linear);
        Move(Answers, OpacityProperty, 0, 100, Motion.Linear);
        Move(Card, OpacityProperty, 0, 50, Motion.Linear, wait: 100, then: () =>
        {
            _isGone = true;
            // The whole app may have been closed meanwhile.
            if (IsLoaded) DialogResult = yes;
        });
    }

    /// <summary>Closing it any other way, such as with Alt+F4, is a no, and also takes the way out.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnClosing(e);
        if (_isGone) return;
        e.Cancel = true;
        Answer(false);
    }

    static void Move(IAnimatable part, DependencyProperty property, double to, int milliseconds, KeySpline curve, int wait = 0, Action? then = null)
    {
        var frames = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(Motion.IsOn ? wait : 0) };
        frames.KeyFrames.Add(new SplineDoubleKeyFrame(to, TimeSpan.FromMilliseconds(Motion.IsOn ? milliseconds : 0), curve));
        if (then is not null) frames.Completed += (_, _) => then();
        part.BeginAnimation(property, frames);
    }
}
