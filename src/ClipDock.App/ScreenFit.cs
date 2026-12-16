using System.Windows;
using System.Windows.Interop;

namespace ClipDock.App;

// A window opens whole on the screen it appears on. WPF centers one that is taller than the screen with its title bar
// above the top edge, where it can be neither moved nor closed: the main window on a 1920 × 1080 laptop at 150%.
internal static class ScreenFit
{
    internal static void KeepOnScreen(Window window) => window.SourceInitialized += (_, _) => Fit(window);

    internal static void Fit(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!BrowserWindow.TryGetBounds(handle, out var bounds, out var area, out var scale)) return;
        var fitted = BrowserWindow.Fit(bounds, area);
        if (fitted == bounds) return;
        // The smallest size is for comfort; a screen without room for it comes first.
        window.MinWidth = Math.Min(window.MinWidth, (fitted.Right - fitted.Left) / scale);
        window.MinHeight = Math.Min(window.MinHeight, (fitted.Bottom - fitted.Top) / scale);
        BrowserWindow.Move(handle, fitted);
    }
}
