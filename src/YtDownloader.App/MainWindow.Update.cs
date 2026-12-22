using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>New versions of the app: the card that offers one, and updating to it.</summary>
public partial class MainWindow
{
    NewVersion? _update;
    /// <summary>Set while the new version is being downloaded.</summary>
    CancellationTokenSource? _updateCts;

    static bool WasOpenedWith(string argument) => Environment.GetCommandLineArgs().Contains(argument);

    static Version CurrentVersion => typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0);

    async Task CheckForUpdateAsync()
    {
        _update = await UpdateCheck.FindAsync(Http, CurrentVersion);
        if (_update is null)
        {
            AppUpdate.CleanUp();
            return;
        }
        UpdateTitle.Text = $"Version {_update.Version} is here";
        UpdateButton.ToolTip = $"Version {_update.Version} is here";
        UpdateButton.Visibility = Visibility.Visible;
        ShowOffer();
        if (_settings.PutOff != _update.Version.ToString() || WasOpenedWith(AppUpdate.Failed)) UpdateCard.IsShown = true;
    }

    /// <summary>Says how updating went, when the app was opened again after it.</summary>
    void ShowUpdateResult()
    {
        if (WasOpenedWith(AppUpdate.Failed))
            ShowMessage($"The update couldn't be installed, so this is still version {CurrentVersion.ToString(3)}. Try again, or press \"What's new\" and download it from the page.", error: true);
        // What became of the queue matters more.
        else if (WasOpenedWith(AppUpdate.Worked) && !MessageRoom.IsOpen)
            ShowMessage($"Updated to version {CurrentVersion.ToString(3)}.");
    }

    bool CanUpdateItself => _update?.Installer is not null && AppUpdate.CanReplace(Environment.ProcessPath);

    /// <summary>Shows the offer, or why updating didn't go on.</summary>
    void ShowOffer(string? problem = null)
    {
        UpdateText.Text = problem ?? (CanUpdateItself
            ? "The app closes, updates and opens again by itself. That takes less than a minute, and unfinished downloads go on afterwards."
            : "This copy of the app can't update itself. Download the new version from its page.");
        UpdateNowButton.Content = CanUpdateItself ? "Update now" : "Open the page";
        UpdateNowButton.Visibility = UpdateLaterButton.Visibility = Visibility.Visible;
        UpdateNewsButton.Visibility = CanUpdateItself ? Visibility.Visible : Visibility.Collapsed;
        UpdateLaterButton.Content = "Later";
        UpdateProgress.Visibility = Visibility.Collapsed;
    }

    void Update_Click(object sender, RoutedEventArgs e)
    {
        UpdateCard.IsShown = !UpdateCard.IsShown;
        if (UpdateCard.IsShown) Dispatcher.BeginInvoke(() => (UpdateNowButton.IsVisible ? UpdateNowButton : UpdateLaterButton).Focus());
    }

    void UpdateNews_Click(object sender, RoutedEventArgs e) => OpenUpdatePage();

    void OpenUpdatePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_update!.Page) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception)
        {
            ShowOffer($"Couldn't open a browser. The new version is at {_update!.Page}");
        }
    }

    /// <summary>Cancels the download, or puts the offer off. The button at the top of the window brings it back.</summary>
    void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCts is not null)
        {
            _updateCts.Cancel();
            return;
        }
        UpdateCard.IsShown = false;
        UpdateButton.Focus();
        _settings = _settings with { PutOff = _update!.Version.ToString() };
        _settings.Save();
    }

    void UpdateCard_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        UpdateLater_Click(sender, e);
        e.Handled = true;
    }

    /// <summary>What has to end before the app may close for an update, or null.</summary>
    string? KeepsOpen() =>
        _recording ? "A live stream is being recorded. Update when it has finished."
        : QueueSlot.AnotherIsOpen(_slot) ? "YT Downloader is open in another window. Close that one, then press Update now again."
        : null;

    async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUpdateItself)
        {
            OpenUpdatePage();
            return;
        }
        if (KeepsOpen() is { } reason)
        {
            ShowOffer(reason);
            return;
        }
        string? problem = null;
        using var cts = _updateCts = new CancellationTokenSource();
        try
        {
            UpdateText.Text = "Downloading…";
            UpdateProgress.Value = 0;
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateLaterButton.Content = "Cancel";
            UpdateLaterButton.Focus();
            UpdateNowButton.Visibility = UpdateNewsButton.Visibility = Visibility.Collapsed;
            // The last report can arrive after the download has ended.
            var percent = new Progress<int>(p =>
            {
                if (_updateCts != cts) return;
                UpdateText.Text = $"Downloading… {p}%";
                UpdateProgress.Value = p / 100.0;
            });
            var wizard = await AppUpdate.FetchAsync(Http, _update!, percent, ct: cts.Token);
            // A question that is open is answered first.
            while (ComponentDispatcher.IsThreadModal) await Task.Delay(300, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            problem = KeepsOpen();
            if (problem is null)
            {
                Process.Start(AppUpdate.Start(wizard, Environment.ProcessPath!))?.Dispose();
                UpdateText.Text = "Installing… The app opens again in a moment.";
                UpdateLaterButton.Visibility = Visibility.Collapsed;
                _closeWhenStopped = true;
                if (_running > 0) StopRunning(keep: true);
                else Close();
                return;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancel was pressed, or the window was closed.
        }
        catch (Win32Exception)
        {
            problem = "Windows didn't let the installer start. Press \"What's new\" and download it from the page.";
        }
        catch (Exception ex)
        {
            problem = Explain(ex);
        }
        finally
        {
            _updateCts = null;
        }
        ShowOffer(problem);
    }
}
