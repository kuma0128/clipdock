using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ClipDock.App;

internal readonly record struct BrowserFrame(int ProcessId, int Left, int Top, int Right, int Bottom, double Scale, NativeRect WorkArea);

[StructLayout(LayoutKind.Sequential)]
internal record struct NativeRect(int Left, int Top, int Right, int Bottom);

internal static class BrowserWindow
{
    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_CAPTION = 0x00C00000, WS_EX_TOPMOST = 0x00000008;
    private const uint GW_HWNDNEXT = 2, GW_HWNDPREV = 3, GW_OWNER = 4;
    private const uint SWP_NOSIZE = 0x01, SWP_NOMOVE = 0x02, SWP_NOZORDER = 0x04, SWP_NOACTIVATE = 0x10;

    // A browser window with its title bar and tabs. Not its bubbles and menus (owned by the browser), and not a page
    // or video in full screen or picture in picture (no title bar): nothing may cover those.
    internal static bool TryGet(nint window, out BrowserFrame frame)
    {
        frame = default;
        if (window == 0 || IsIconic(window) || !IsWindowVisible(window) || GetWindow(window, GW_OWNER) != 0 ||
            ((int)GetWindowLongPtr(window, GWL_STYLE) & WS_CAPTION) != WS_CAPTION) return false;
        var className = new StringBuilder(128);
        if (GetClassName(window, className, className.Capacity) == 0 || className.ToString() != "Chrome_WidgetWin_1") return false;
        GetWindowThreadProcessId(window, out var processId);
        try
        {
            using var process = Process.GetProcessById((int)processId);
            if (process.ProcessName is not ("chrome" or "msedge")) return false;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
        // Cloaked: on another virtual desktop.
        if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        if (DwmGetWindowAttribute(window, 9, out NativeRect bounds, Marshal.SizeOf<NativeRect>()) != 0 || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top) return false;
        if (!TryGetScreen(window, out var area, out var scale)) return false;
        frame = new((int)processId, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, scale, area);
        return true;
    }

    // The part of the window's screen that windows may use, and the display scale.
    private static bool TryGetScreen(nint window, out NativeRect area, out double scale)
    {
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var found = GetMonitorInfo(MonitorFromWindow(window, 2), ref monitor);
        area = monitor.Work;
        var dpi = GetDpiForWindow(window);
        scale = dpi == 0 ? 1 : dpi / 96d;
        return found;
    }

    internal static bool TryGetBounds(nint window, out NativeRect bounds, out NativeRect area, out double scale) =>
        TryGetScreen(window, out area, out scale) & GetWindowRect(window, out bounds);

    // The window moved into the area, and made smaller only where it is larger than the area.
    internal static NativeRect Fit(NativeRect window, NativeRect area)
    {
        var width = Math.Min(window.Right - window.Left, area.Right - area.Left);
        var height = Math.Min(window.Bottom - window.Top, area.Bottom - area.Top);
        var left = Math.Clamp(window.Left, area.Left, area.Right - width);
        var top = Math.Clamp(window.Top, area.Top, area.Bottom - height);
        return new(left, top, left + width, top + height);
    }

    // The window's size and position when it is neither maximized nor minimized, also while it is hidden.
    internal static NativeRect? GetPlace(nint window)
    {
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        return window != 0 && GetWindowPlacement(window, ref placement) ? placement.Normal : null;
    }

    // Leaves the window hidden. Windows itself moves a place from a screen that is gone onto one that is there.
    internal static void SetPlace(nint window, NativeRect place)
    {
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>(), Normal = place }; // ShowCommand 0: SW_HIDE
        SetWindowPlacement(window, ref placement);
        // Moved onto a screen with another scaling, the window was enlarged or reduced for it; the size is the one it had there.
        SetWindowPos(window, 0, 0, 0, place.Right - place.Left, place.Bottom - place.Top, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    internal static void Move(nint window, NativeRect bounds) =>
        SetWindowPos(window, 0, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, SWP_NOZORDER | SWP_NOACTIVATE);

    internal static bool IsOwn(nint window)
    {
        if (window == 0) return false;
        GetWindowThreadProcessId(window, out var processId);
        return processId == Environment.ProcessId;
    }

    // The nearest browser behind a window, or 0. Bounded, as windows can change places while they are walked.
    internal static nint FindBehind(nint window, out BrowserFrame frame)
    {
        for (var i = 0; i < 1000 && (window = GetWindow(window, GW_HWNDNEXT)) != 0; i++)
            if (TryGet(window, out frame)) return window;
        frame = default;
        return 0;
    }

    // Puts the tab on its browser without activating it: above everything while the browser is in front, otherwise
    // directly above the browser, so that a window covering the browser covers the tab as well.
    internal static void PlaceTab(nint tab, nint browser, TabBounds bounds, bool browserInFront)
    {
        nint after = -1; // HWND_TOPMOST
        var flags = SWP_NOACTIVATE;
        if (!browserInFront)
        {
            if (((int)GetWindowLongPtr(tab, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0)
                SetWindowPos(tab, -2, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); // HWND_NOTOPMOST
            after = GetWindow(browser, GW_HWNDPREV);
            if (after == tab) flags |= SWP_NOZORDER;
        }
        SetWindowPos(tab, after, bounds.Left, bounds.Top, bounds.Width, bounds.Height, flags);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement { public int Length, Flags, ShowCommand; public NativePoint Minimized, Maximized; public NativeRect Normal; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint relation);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder className, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] internal static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
