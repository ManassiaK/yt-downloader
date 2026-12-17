using System.Windows;

namespace YtDownloader.App;

/// <summary>A yes-or-no question in the app's own theme. Windows' message box is always light. ShowDialog gives true only for Yes.</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string question)
    {
        InitializeComponent();
        QuestionText.Text = question;
        Loaded += (_, _) => NoButton.Focus();
    }

    void Yes_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
