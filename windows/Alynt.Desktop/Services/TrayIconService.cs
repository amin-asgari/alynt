using System;
using System.Runtime.InteropServices;

namespace Alynt.Desktop.Services;

public sealed class TrayIconService : IDisposable
{
    private const uint WmApp = 0x8000;
    private const uint CallbackMessage = WmApp + 72;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDoubleClick = 0x0203;
    private const uint WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;

    private const uint MfString = 0x00000000;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCommand = 0x0100;
    private const int OpenCommand = 1;
    private const int QuitCommand = 2;
    private const int IdiApplication = 32_512;

    private static readonly nint MessageOnlyWindow = new(-3);

    private readonly WindowProcedure _windowProcedure;
    private readonly string _windowClassName = $"AlyntTrayWindow-{Guid.NewGuid():N}";
    private readonly nint _instance;
    private nint _window;
    private nint _icon;
    private bool _ownsIcon;
    private bool _disposed;

    public TrayIconService()
    {
        _windowProcedure = WindowCallback;
        _instance = GetModuleHandle(null);

        var windowClass = new WindowClassEx
        {
            Size = (uint)Marshal.SizeOf<WindowClassEx>(),
            Instance = _instance,
            ClassName = _windowClassName,
            WindowProcedure = Marshal.GetFunctionPointerForDelegate(_windowProcedure),
        };
        if (RegisterClassEx(ref windowClass) == 0)
        {
            throw new InvalidOperationException("Unable to register the Alynt tray window.");
        }

        _window = CreateWindowEx(
            0,
            _windowClassName,
            "Alynt",
            0,
            0,
            0,
            0,
            0,
            MessageOnlyWindow,
            0,
            _instance,
            0);
        if (_window == 0)
        {
            UnregisterClass(_windowClassName, _instance);
            throw new InvalidOperationException("Unable to create the Alynt tray window.");
        }

        _icon = LoadApplicationIcon(out _ownsIcon);
        var data = CreateNotifyIconData(NifMessage | NifIcon | NifTip);
        if (!ShellNotifyIcon(NimAdd, ref data))
        {
            var error = Marshal.GetLastWin32Error();
            Dispose();
            throw new InvalidOperationException($"Unable to add the Alynt system tray icon (Win32 error {error}).");
        }
    }

    public event EventHandler? OpenRequested;
    public event EventHandler? QuitRequested;

    public void ShowBackgroundNotice()
    {
        if (_disposed)
        {
            return;
        }
        var data = CreateNotifyIconData(NifInfo);
        data.InfoTitle = "Alynt is still connected";
        data.Info = "Use the tray icon to reopen Alynt or quit the background connection.";
        data.InfoFlags = NiifInfo;
        ShellNotifyIcon(NimModify, ref data);
    }

    private nint WindowCallback(nint window, uint message, nint wParam, nint lParam)
    {
        if (message == CallbackMessage)
        {
            var mouseMessage = unchecked((uint)lParam.ToInt64());
            if (mouseMessage is WmLButtonUp or WmLButtonDoubleClick)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
                return 0;
            }
            if (mouseMessage == WmRButtonUp)
            {
                ShowContextMenu();
                return 0;
            }
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0)
        {
            return;
        }
        try
        {
            AppendMenu(menu, MfString, OpenCommand, "Open Alynt");
            AppendMenu(menu, MfString, QuitCommand, "Quit");
            GetCursorPos(out var cursor);
            SetForegroundWindow(_window);
            var command = TrackPopupMenuEx(
                menu,
                TpmRightButton | TpmReturnCommand,
                cursor.X,
                cursor.Y,
                _window,
                0);
            if (command == OpenCommand)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (command == QuitCommand)
            {
                QuitRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private NotifyIconData CreateNotifyIconData(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = 1,
        Flags = flags,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tip = "Alynt",
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private static nint LoadApplicationIcon(out bool ownsIcon)
    {
        var path = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(path) &&
            ExtractIconEx(path, 0, out var largeIcon, out var smallIcon, 1) > 0)
        {
            if (largeIcon != 0)
            {
                DestroyIcon(largeIcon);
            }
            if (smallIcon != 0)
            {
                ownsIcon = true;
                return smallIcon;
            }
        }
        ownsIcon = false;
        return LoadIcon(0, new nint(IdiApplication));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_window != 0)
        {
            var data = CreateNotifyIconData(0);
            ShellNotifyIcon(NimDelete, ref data);
        }
        if (_icon != 0 && _ownsIcon)
        {
            DestroyIcon(_icon);
        }
        _icon = 0;
        if (_window != 0)
        {
            DestroyWindow(_window);
            _window = 0;
        }
        UnregisterClass(_windowClassName, _instance);
        GC.SuppressFinalize(this);
    }

    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public uint Size;
        public uint Style;
        public nint WindowProcedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid ItemGuid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClass(string className, nint instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        uint extendedStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        nint parent,
        nint menu,
        nint instance,
        nint parameter);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string file,
        int iconIndex,
        out nint largeIcon,
        out nint smallIcon,
        uint icons);

    [DllImport("user32.dll")]
    private static extern nint LoadIcon(nint instance, nint iconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, nint identifier, string text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(
        nint menu,
        uint flags,
        int x,
        int y,
        nint window,
        nint parameters);
}
