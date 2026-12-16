using Avalonia.Controls;

namespace ClipDock.Mac;

// A window opens whole above the Dock: the main window is taller than what a 13-inch display leaves between the two bars.
internal static class ScreenFit
{
    private const double TitleBar = 28;

    internal static void KeepOnScreen(Window window)
    {
        if (window.Screens.Primary is not { Scaling: > 0 } screen) return;
        var (width, height) = (screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling - TitleBar);
        if (width < 600 || height < 400) return; // Not a screen to lay a window out on.
        window.MinWidth = Math.Min(window.MinWidth, width);
        window.MinHeight = Math.Min(window.MinHeight, height);
        window.Width = Math.Min(window.Width, width);
        window.Height = Math.Min(window.Height, height);
    }
}
