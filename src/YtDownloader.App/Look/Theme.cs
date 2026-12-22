using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace YtDownloader.App;

/// <summary>
/// Light or dark. The app follows Windows, also when Windows changes while it is open, until the
/// other one is chosen in the window. In high contrast the colours are always those chosen in Windows.
/// </summary>
static class Theme
{
    const int DarkTitleBar = 20, TitleBarColor = 35, TitleTextColor = 36;
    /// <summary>The choice made in the window: "light", "dark", or null to follow Windows.</summary>
    static string? _choice;

    public static bool IsDark { get; private set; }

    /// <summary>True while Windows is in high contrast, where shapes need an outline to be seen.</summary>
    public static bool IsContrast { get; private set; }

    /// <summary>True while the colours are being replaced, which happens at once and not by fading.</summary>
    public static bool IsChanging { get; private set; }

    /// <summary>Raised after the colours changed.</summary>
    public static event Action? Changed;

    static bool WindowsIsDark =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    public static void Start(string? choice)
    {
        _choice = choice;
        Show(choice is null ? WindowsIsDark : choice == "dark");
        // Windows says what kind of setting changed, and not which. WPF has to have heard of it as well, so this comes after.
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color)
                Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, FollowWindows);
        };
    }

    static void FollowWindows()
    {
        bool dark = _choice is null ? WindowsIsDark : IsDark;
        // Which colours high contrast has can change as well.
        if (dark != IsDark || IsContrast || SystemParameters.HighContrast) Show(dark);
    }

    /// <summary>Changes to the other one, and gives the choice to remember: null when that is what Windows uses anyway.</summary>
    public static string? Switch()
    {
        Show(!IsDark);
        return _choice = IsDark == WindowsIsDark ? null : IsDark ? "dark" : "light";
    }

    static void Show(bool dark)
    {
        IsDark = dark;
        IsContrast = SystemParameters.HighContrast;
        IsChanging = true;
        // The colours are the first of the app's resources; everything else looks them up there.
        Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/YtDownloader.App;component/Look/{(IsContrast ? "Contrast" : dark ? "Dark" : "Light")}.xaml", UriKind.Relative),
        };
        IsChanging = false;
        foreach (Window window in Application.Current.Windows) ColorTitleBar(window);
        Changed?.Invoke();
    }

    /// <summary>Gives the title bar the colour of the window below it. Before Windows 11 it only turns light or dark.</summary>
    public static void ColorTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        Set(handle, DarkTitleBar, IsDark ? 1 : 0);
        Set(handle, TitleBarColor, ColorRef("Page"));
        Set(handle, TitleTextColor, ColorRef("Text"));
    }

    static int ColorRef(string key)
    {
        var color = ((SolidColorBrush)Application.Current.FindResource(key)).Color;
        return color.R | color.G << 8 | color.B << 16;
    }

    static void Set(IntPtr window, int attribute, int value) => _ = DwmSetWindowAttribute(window, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
