using System.Windows;
using System.Windows.Threading;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>
/// The app. Whatever goes wrong without being caught where it happened is written to the error log
/// and shown in the window, which stays open, so that the queue and its downloads aren't lost.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        // These can't be recovered from, but what they were is kept for finding the cause.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) ErrorLog.Write(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ErrorLog.Write(args.Exception);
            args.SetObserved();
        };
        AppSettings.DeleteOldSignIn();
        Theme.Start(AppSettings.Load().Theme);
        base.OnStartup(e);
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ErrorLog.Write(e.Exception);
        e.Handled = true;
        var text = $"Something unexpected went wrong: {e.Exception.Message} The details are saved in {ErrorLog.DefaultPath}";
        if (MainWindow is MainWindow { IsLoaded: true } window) window.ShowError(text);
        else MessageBox.Show(text, "YT Downloader", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
