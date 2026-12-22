using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace YtDownloader.App;

/// <summary>
/// Shows a Windows notification when the window isn't the one in use. Windows ties it to an icon
/// beside the clock, which stays until the window is opened again, so it can't be missed.
/// </summary>
sealed class Notifier : IDisposable
{
    const int Message = 0x8001, LeftClick = 0x0202, BalloonClick = 0x0405;
    const int Add = 0, Modify = 1, Delete = 2;
    const int HasMessage = 1, HasIcon = 2, HasTip = 4, HasInfo = 0x10;
    const int UserIcon = 4, LargeIcon = 0x20;

    readonly Window _window;
    IntPtr _handle, _large, _small;
    bool _shown;

    public Notifier(Window window)
    {
        _window = window;
        window.SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(window).Handle;
            HwndSource.FromHwnd(_handle).AddHook(OnMessage);
        };
        window.Activated += (_, _) => Remove();
    }

    public void Show(string heading, string text)
    {
        if (_window.IsActive || _handle == IntPtr.Zero) return;
        // Without an icon the notification still shows, with a plain one.
        if (_large == IntPtr.Zero) _ = ExtractIconExW(Environment.ProcessPath ?? "", 0, out _large, out _small, 1);
        var data = Data(HasMessage | HasIcon | HasTip | HasInfo);
        data.Icon = _small;
        data.Tip = Fit($"YT Downloader: {heading}", 127);
        data.InfoTitle = Fit(heading, 63);
        data.Info = Fit(text, 255);
        data.InfoFlags = UserIcon | LargeIcon;
        data.BalloonIcon = _large;
        _shown = Shell_NotifyIconW(_shown ? Modify : Add, ref data);
    }

    void Remove()
    {
        if (!_shown) return;
        var data = Data(0);
        _ = Shell_NotifyIconW(Delete, ref data);
        _shown = false;
    }

    public void Dispose()
    {
        Remove();
        if (_large != IntPtr.Zero) _ = DestroyIcon(_large);
        if (_small != IntPtr.Zero) _ = DestroyIcon(_small);
        _large = _small = IntPtr.Zero;
    }

    IntPtr OnMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Message && (lParam.ToInt64() & 0xFFFF) is LeftClick or BalloonClick)
        {
            handled = true;
            if (_window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(_window);
            _window.Activate();
            Remove();
        }
        return IntPtr.Zero;
    }

    static string Fit(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    NotifyIconData Data(int flags) => new()
    {
        Size = Marshal.SizeOf<NotifyIconData>(), Window = _handle, Id = 1, Flags = flags, CallbackMessage = Message, Tip = "", Info = "", InfoTitle = "",
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public int Id, Flags, CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public int InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconExW(string file, int index, out IntPtr large, out IntPtr small, uint count);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(IntPtr icon);
}
