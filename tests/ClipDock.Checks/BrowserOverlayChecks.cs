using ClipDock.App;
using static CheckAssert;

internal static class BrowserOverlayChecks
{
    internal static void Run(Action<string, Action> check)
    {
        check("browser URL candidates preserve explicit web schemes and require review for an added scheme", () =>
        {
            foreach (var source in new[] { "https://example.com/watch?v=123#part", "http://example.com/video.mp4", "https://例え.jp/動画" })
                Assert(BrowserUrlCandidate.TryParse(source, out var url, out var added) && url == source && !added);
            foreach (var source in new[] { "example.com/watch?v=123", "www.example.com:8443/video", "[::1]:8443/video" })
                Assert(BrowserUrlCandidate.TryParse(source, out var url, out var added) && url == "https://" + source && added);
        });
        check("browser URL candidates reject search text, internal schemes, credentials and control characters", () =>
        {
            foreach (var source in new string?[] { null, "", "search words", "example.com some title", "example.com\n/private", "example.com\t/private", "https://example.com/\0bad", "https://user:secret@example.com/v", "user@example.com/v", "example.com\\secret", "chrome://settings", "edge://downloads", "file:///C:/private", "javascript:alert(document.cookie)", "data:text/html,hello", "blob:https://example.com/id", "ftp://example.com/video", "https://", "just-search-words", "https://" + new string('a', 8192) })
                Assert(!BrowserUrlCandidate.TryParse(source, out _, out _));
        });
        check("a window larger than its screen opens whole on it, with its title bar in reach", () =>
        {
            // The main window (980 x 820) centered on a 1920 x 1080 screen at 150% with a taskbar, as WPF places it.
            var laptop = new NativeRect(0, 0, 1920, 1008);
            Assert(BrowserWindow.Fit(new NativeRect(225, -111, 1695, 1119), laptop) == new NativeRect(225, 0, 1695, 1008));
            var roomy = new NativeRect(470, 100, 1450, 920);
            Assert(BrowserWindow.Fit(roomy, new NativeRect(0, 0, 1920, 1040)) == roomy);
            // A second screen to the left and above.
            Assert(BrowserWindow.Fit(new NativeRect(-1400, -900, 100, -100), new NativeRect(-1280, -720, 0, 0)) == new NativeRect(-1280, -720, 0, 0));
        });
        check("the browser tab rests at the top center of the browser, opens under the pointer and stays on the screen", () =>
        {
            static BrowserFrame Browser(int left, int top, int right, int bottom, double scale = 1, NativeRect? area = null) =>
                new(1, left, top, right, bottom, scale, area ?? new NativeRect { Right = 1920, Bottom = 1040 });
            var browser = Browser(200, 100, 1400, 900);
            var resting = BrowserTabLayout.Place(browser, open: false);
            var opened = BrowserTabLayout.Place(browser, open: true);
            foreach (var tab in new[] { resting, opened })
                Assert(tab.Top == browser.Top && Math.Abs(tab.Left + tab.Width / 2 - 800) <= 1);
            // Small enough at rest for the page tabs under it, and the pointer opens it only there.
            Assert(resting.Height <= 16 && resting.Width < opened.Width && resting.Height < opened.Height);
            Assert(BrowserTabLayout.Hovers(browser, open: false, 800, 105));
            Assert(!BrowserTabLayout.Hovers(browser, open: false, 800, 100 + opened.Height) && !BrowserTabLayout.Hovers(browser, open: false, opened.Left + 2, 105));
            Assert(BrowserTabLayout.Hovers(browser, open: true, opened.Left + 2, 100 + opened.Height) && !BrowserTabLayout.Hovers(browser, open: true, 800, 300));
            // Scaled with the display, and never outside the part of it that windows may use (a taskbar at the top, a browser half off screen).
            var scaled = BrowserTabLayout.Place(Browser(0, 0, 2880, 1560, 1.5, new NativeRect { Right = 2880, Bottom = 1560 }), open: true);
            Assert(scaled.Width == opened.Width * 1.5 && scaled.Height == opened.Height * 1.5);
            var edge = BrowserTabLayout.Place(Browser(1700, -8, 2900, 900, area: new NativeRect { Top = 48, Right = 1920, Bottom = 1080 }), open: true);
            Assert(edge.Top == 48 && edge.Left + edge.Width == 1920);
            Assert(BrowserTabLayout.Fits(browser) && !BrowserTabLayout.Fits(Browser(0, 0, 500, 600, 1.5)));
        });
    }
}
