using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>Settings and the outside world: signing in to YouTube, light or dark, and new versions of the app.</summary>
public partial class MainWindow
{
    // ---- Sign-in ----

    ToolPaths? ToolsWithSignIn => _tools is null ? null : _tools with { SignInChoice = _settings.SignIn };

    void ApplyTools()
    {
        if (ToolsWithSignIn is not { } tools) return;
        _client = new YtDlpClient(tools);
        _downloader = new Downloader(tools, Http);
        _recorder = new LiveRecorder(tools, Http);
    }

    /// <summary>What the last choice in the list stands for: a file with cookies that the user exported.</summary>
    const string CookiesFile = "file";
    /// <summary>True while the list is brought in line with the settings, which isn't a choice.</summary>
    bool _showingSignIn;

    void AddSignIns()
    {
        Add("Not signed in", "");
        foreach (var browser in SignIn.Browsers) Add(SignIn.BrowserName(browser), browser);
        Add("Cookies file…", CookiesFile);
        Ui.SetCorner((RadioButton)SignInList.Children[0], (CornerRadius)FindResource("FirstSegment"));
        Ui.SetCorner((RadioButton)SignInList.Children[^1], (CornerRadius)FindResource("LastSegment"));

        void Add(string name, string tag)
        {
            var choice = new RadioButton { Content = name, Tag = tag };
            bool chosen = false;
            // A screen reader can choose one without a click.
            choice.Checked += (_, _) =>
            {
                if (_showingSignIn) return;
                chosen = true;
                ChooseSignIn(tag);
                Dispatcher.BeginInvoke(() => chosen = false);
            };
            // A press on the file that is already chosen picks another. The click that chose it comes here too, and doesn't count.
            choice.Click += (_, _) => { if (tag == CookiesFile && !chosen) ChooseSignIn(tag); };
            SignInList.Children.Add(choice);
        }
    }

    /// <summary>Shows the choice that is in the settings.</summary>
    void ShowSignIn()
    {
        _showingSignIn = true;
        var choice = _settings.SignIn;
        var rows = SignInList.Children.Cast<RadioButton>().ToList();
        var file = rows[^1];
        file.Content = "Cookies file…";
        if (string.IsNullOrWhiteSpace(choice))
        {
            rows[0].IsChecked = true;
            AccountButton.Content = "Sign in";
            SignInHint.Text = "Only needed for Premium quality, members-only or age-restricted videos.";
        }
        else if (!SignIn.IsFile(choice))
        {
            string name = SignIn.BrowserName(choice);
            rows.First(row => string.Equals((string)row.Tag, choice, StringComparison.OrdinalIgnoreCase)).IsChecked = true;
            AccountButton.Content = $"Sign in: {name}";
            SignInHint.Text = SignIn.IsChromium(choice)
                ? $"Windows often blocks reading {name}'s sign-in. If it doesn't work, use Firefox or a cookies file."
                : $"Uses the YouTube account you're signed in to in {name}. No password is asked for or stored.";
        }
        else
        {
            file.IsChecked = true;
            file.Content = "Cookies file: " + Path.GetFileName(choice);
            AccountButton.Content = "Sign in: cookies file";
            SignInHint.Text = File.Exists(choice) ? "Uses the sign-in saved in that file." : "That cookies file is missing. Pick it again.";
        }
        _showingSignIn = false;
    }

    void ChooseSignIn(string choice)
    {
        if (choice == CookiesFile)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Choose a cookies file exported from your browser",
                Filter = "Cookies file (*.txt)|*.txt|All files|*.*",
            };
            if (dialog.ShowDialog(this) != true)
            {
                ShowSignIn();
                return;
            }
            choice = dialog.FileName;
        }
        _settings = _settings with { SignIn = choice.Length == 0 ? null : choice };
        _settings.Save();
        ShowSignIn();
        ApplyTools();
    }

    void Account_Click(object sender, RoutedEventArgs e)
    {
        SignInLayer.Visibility = Visibility.Visible;
        SignInCard.IsShown = true;
        Motion.Go(SignInScrim, OpacityProperty, 1, Spring.SlowEffects);
        SignInList.Children.Cast<RadioButton>().First(row => row.IsChecked == true).Focus();
    }

    void CloseSignIn()
    {
        AccountButton.Focus();
        SignInCard.IsShown = false;
        Motion.Go(SignInScrim, OpacityProperty, 0, Spring.DefaultEffects, done: () => { if (!SignInCard.IsShown) SignInLayer.Visibility = Visibility.Collapsed; });
    }

    void SignInClose_Click(object sender, RoutedEventArgs e) => CloseSignIn();

    void SignInLayer_MouseDown(object sender, MouseButtonEventArgs e) => CloseSignIn();

    void SignInLayer_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseSignIn();
        e.Handled = true;
    }

    // ---- Light or dark ----

    void Theme_Click(object sender, RoutedEventArgs e)
    {
        _settings = _settings with { Theme = Theme.Switch() };
        _settings.Save();
    }

    void ShowTheme()
    {
        // In high contrast the colours are the ones chosen in Windows.
        ThemeButton.Visibility = Theme.IsContrast ? Visibility.Collapsed : Visibility.Visible;
        var other = Theme.IsDark ? "Light" : "Dark";
        Ui.SetIcon(ThemeButton, Ui.Icon(other + "Mode"));
        ThemeButton.ToolTip = $"Change to {other.ToLowerInvariant()}";
        AutomationProperties.SetName(ThemeButton, (string)ThemeButton.ToolTip);
    }

    // ---- New versions ----

    async Task CheckForUpdateAsync()
    {
        var current = typeof(MainWindow).Assembly.GetName().Version;
        if (current is null || await UpdateCheck.FindAsync(Http, current) is not { } update) return;
        UpdateButton.Content = $"Get version {update.Version}";
        UpdateButton.Tag = update.Page;
        UpdateButton.Visibility = Visibility.Visible;
    }

    void Update_Click(object sender, RoutedEventArgs e)
    {
        if (UpdateButton.Tag is not string page) return;
        try
        {
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception)
        {
            ShowMessage($"Couldn't open a browser. The new version is at {page}", error: true);
        }
    }
}
