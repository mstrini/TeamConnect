using System.Runtime.InteropServices;

namespace TeamConnect.Client;

internal static class NativeWindowMethods
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public uint Length;
        public uint Flags;
        public uint ShowCommand;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    internal readonly record struct WindowBounds(int Left, int Top, int Width, int Height, bool IsMaximized);

    [DllImport("user32.dll")]
    internal static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    internal static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    internal static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsChild(IntPtr parent, IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(IntPtr window);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll")]
    internal static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    internal static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowPlacement", SetLastError = true)]
    private static extern bool GetWindowPlacementNative(IntPtr hWnd, ref WindowPlacement placement);

    [DllImport("user32.dll", EntryPoint = "SetWindowPlacement", SetLastError = true)]
    private static extern bool SetWindowPlacementNative(IntPtr hWnd, ref WindowPlacement placement);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool SetWindowPosition(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    internal static bool SetWindowBounds(IntPtr hWnd, int left, int top, int width, int height) =>
        SetWindowPosition(hWnd, IntPtr.Zero, left, top, width, height, 0x0014);

    internal static bool TryGetActualWindowBounds(IntPtr hWnd, out WindowBounds bounds)
    {
        if (!GetWindowRect(hWnd, out var rect))
        {
            bounds = default;
            return false;
        }

        bounds = new WindowBounds(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, false);
        return true;
    }

    internal static bool TryGetWindowBounds(IntPtr hWnd, out WindowBounds bounds)
    {
        var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacementNative(hWnd, ref placement))
        {
            bounds = default;
            return false;
        }

        bounds = new WindowBounds(
            placement.NormalPosition.Left,
            placement.NormalPosition.Top,
            placement.NormalPosition.Right - placement.NormalPosition.Left,
            placement.NormalPosition.Bottom - placement.NormalPosition.Top,
            placement.ShowCommand == 3);
        return true;
    }

    internal static bool SetNormalWindowBounds(IntPtr hWnd, int left, int top, int width, int height)
    {
        var placement = new WindowPlacement
        {
            Length = (uint)Marshal.SizeOf<WindowPlacement>(),
            ShowCommand = 1,
            NormalPosition = new NativeRect { Left = left, Top = top, Right = left + width, Bottom = top + height }
        };
        return SetWindowPlacementNative(hWnd, ref placement);
    }

    internal static IntPtr GetResizeHitTest(IntPtr hWnd, IntPtr lParam, int horizontalBorder, int verticalBorder)
    {
        if (!GetWindowRect(hWnd, out var rect)) return IntPtr.Zero;

        var packed = lParam.ToInt64();
        var x = unchecked((short)(packed & 0xFFFF));
        var y = unchecked((short)((packed >> 16) & 0xFFFF));
        var left = x < rect.Left + horizontalBorder;
        var right = x >= rect.Right - horizontalBorder;
        var top = y < rect.Top + verticalBorder;
        var bottom = y >= rect.Bottom - verticalBorder;

        var hitTest = (left, right, top, bottom) switch
        {
            (true, _, true, _) => 13,
            (_, true, true, _) => 14,
            (true, _, _, true) => 16,
            (_, true, _, true) => 17,
            (true, _, _, _) => 10,
            (_, true, _, _) => 11,
            (_, _, true, _) => 12,
            (_, _, _, true) => 15,
            _ => 0
        };
        return new IntPtr(hitTest);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>Time since the last keyboard or mouse input on this computer (any application).</summary>
    internal static TimeSpan GetLocalIdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

    /// <summary>
    /// Asks Windows 11 to round the window corners (and draw its thin border), or to keep them square, e.g. in full screen.
    /// The shadow comes from the 1 px DWM frame (WindowChrome.GlassFrameThickness). No effect on Windows 10.
    /// </summary>
    internal static void SetRoundedCorners(IntPtr hWnd, bool rounded)
    {
        const int DwmwaWindowCornerPreference = 33;
        var preference = rounded ? 2 /* DWMWCP_ROUND */ : 1 /* DWMWCP_DONOTROUND */;
        _ = DwmSetWindowAttribute(hWnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    internal static bool SetMaximizedBounds(IntPtr hWnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hWnd, 2);
        if (monitor == IntPtr.Zero) return false;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return false;

        var maxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        maxInfo.MaxPosition = new NativePoint
        {
            X = monitorInfo.Work.Left - monitorInfo.Monitor.Left,
            Y = monitorInfo.Work.Top - monitorInfo.Monitor.Top
        };
        maxInfo.MaxSize = new NativePoint
        {
            X = monitorInfo.Work.Right - monitorInfo.Work.Left,
            Y = monitorInfo.Work.Bottom - monitorInfo.Work.Top
        };
        Marshal.StructureToPtr(maxInfo, lParam, false);
        return true;
    }
}
