namespace ClipDock.App;

internal readonly record struct TabBounds(int Left, int Top, int Width, int Height)
{
    internal bool Contains(int x, int y, double margin) =>
        x >= Left - margin && x <= Left + Width + margin && y >= Top - margin && y <= Top + Height + margin;
}

// Where the save tab sits on a browser window, in physical pixels. It is always visible there: small at rest, so the
// page tabs under it stay readable and clickable, and opened to the full button while the pointer is on it.
internal static class BrowserTabLayout
{
    private const int RestingWidth = 112, RestingHeight = 16, OpenWidth = 220, OpenHeight = 36;

    // A narrow pop-up window has no room for the open tab beside its own buttons.
    internal static bool Fits(BrowserFrame browser) => browser.Right - browser.Left >= 360 * browser.Scale;

    internal static TabBounds Place(BrowserFrame browser, bool open)
    {
        var width = (int)Math.Round((open ? OpenWidth : RestingWidth) * browser.Scale);
        var height = (int)Math.Round((open ? OpenHeight : RestingHeight) * browser.Scale);
        var area = browser.WorkArea;
        return new(Math.Clamp(browser.Left + (browser.Right - browser.Left - width) / 2, area.Left, Math.Max(area.Left, area.Right - width)),
            Math.Clamp(browser.Top, area.Top, Math.Max(area.Top, area.Bottom - height)), width, height);
    }

    // The open tab stays open a little beyond its edges, so it does not flicker under a pointer on its border.
    internal static bool Hovers(BrowserFrame browser, bool open, int x, int y) =>
        Place(browser, open).Contains(x, y, (open ? 8 : 2) * browser.Scale);
}
