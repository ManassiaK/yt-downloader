using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>What the user sets once: light or dark, and the sign-in in the menu.</summary>
public partial class MainWindow
{
    // ---- Sign-in ----

    /// <summary>Gives what downloads the programs to do it with, and the sign-in if it is on. What is running already keeps its own.</summary>
    void ApplyTools()
    {
        if (_tools is null) return;
        // Without Firefox every download would fail, so then it counts as off.
        _tools = _tools with { FirefoxSignIn = _settings.SignIn == Firefox.Name && Firefox.HasCookies() };
        _client = new YtDlpClient(_tools);
        _downloader = new Downloader(_tools, Http);
        _recorder = new LiveRecorder(_tools, Http);
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        // Firefox may have been installed or removed since the last time.
        bool there = Firefox.HasCookies();
        FirefoxChoice.IsEnabled = there;
        FirefoxChoice.IsChecked = there && _settings.SignIn == Firefox.Name;
        var about = "For private, members-only and age-restricted videos. " + (there
            ? "Uses the YouTube account you're signed in to in Firefox."
            : "Install Firefox and sign in to YouTube there first.");
        Ui.SetSupport(FirefoxChoice, about);
        AutomationProperties.SetHelpText(FirefoxChoice, about); // A screen reader doesn't see the second line.
        MoreMenu.PlacementTarget = MoreButton;
        MoreMenu.IsOpen = true;
        MoreButton.IsHitTestVisible = false;
    }

    /// <summary>The press that closes the menu also reaches the button when it is on it, which would open the menu again.</summary>
    void MoreMenu_Closed(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => MoreButton.IsHitTestVisible = true);

    /// <summary>Puts the menu under its button, with the right sides of the two in line.</summary>
    CustomPopupPlacement[] PlaceMoreMenu(Size menu, Size button, Point offset)
    {
        // The sizes are in the screen's pixels. The menu has room around it for its shadow.
        double shadow = 12 * button.Width / MoreButton.ActualWidth;
        return [new(new Point(button.Width - menu.Width + shadow, button.Height), PopupPrimaryAxis.Horizontal)];
    }

    void Firefox_Click(object sender, RoutedEventArgs e)
    {
        _settings = _settings with { SignIn = FirefoxChoice.IsChecked ? Firefox.Name : null };
        _settings.Save();
        ApplyTools();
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
}
