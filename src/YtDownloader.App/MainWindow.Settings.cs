using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>Settings and the outside world: signing in to YouTube, and new versions of the app.</summary>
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

    /// <summary>Shows the saved choice in the list without treating it as a new choice.</summary>
    void SelectSignIn(string? choice)
    {
        _selectingSignIn = true;
        var items = SignInBox.Items.Cast<ComboBoxItem>().ToList();
        var fileItem = items[^1];
        fileItem.Content = "Cookies file…";
        if (string.IsNullOrWhiteSpace(choice))
        {
            SignInBox.SelectedItem = items[0];
            SignInHint.Text = "Only needed for Premium quality, members-only or age-restricted videos.";
        }
        else if (items.FirstOrDefault(i => string.Equals((string)i.Tag, choice, StringComparison.OrdinalIgnoreCase)) is { } browser && browser != fileItem)
        {
            SignInBox.SelectedItem = browser;
            string name = SignIn.BrowserName(choice);
            SignInHint.Text = SignIn.IsChromium(choice)
                ? $"Windows often blocks reading {name}'s sign-in. If it doesn't work, use Firefox or a cookies file."
                : $"Uses the YouTube account you're signed in to in {name}. No password is asked for or stored.";
        }
        else
        {
            fileItem.Content = "Cookies file: " + Path.GetFileName(choice);
            SignInBox.SelectedItem = fileItem;
            SignInHint.Text = File.Exists(choice) ? "Uses the sign-in saved in that file." : "That cookies file is missing. Pick it again.";
        }
        _selectingSignIn = false;
    }

    void SignIn_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_selectingSignIn || SignInBox.SelectedItem is not ComboBoxItem item) return;
        string? choice = item.Tag as string;
        if (choice == "file")
        {
            var dialog = new OpenFileDialog
            {
                Title = "Choose a cookies file exported from your browser",
                Filter = "Cookies file (*.txt)|*.txt|All files|*.*",
            };
            if (dialog.ShowDialog(this) != true)
            {
                SelectSignIn(_settings.SignIn);
                return;
            }
            choice = dialog.FileName;
        }
        _settings = _settings with { SignIn = string.IsNullOrEmpty(choice) ? null : choice };
        _settings.Save();
        SelectSignIn(_settings.SignIn);
        ApplyTools();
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
