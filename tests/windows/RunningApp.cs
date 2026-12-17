#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false
#:project ../../src/ClipDock.App/ClipDock.App.csproj

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using ClipDock.App;
using ClipDock.Core;
using Localization = ClipDock.Core.Localization;

// The running app with the installed Chrome and Edge: the save tab is on the browser without pointing at it, importing
// works in every display language, and the app's own update waits and recovers as it should. A browser that renames its
// address bar (Chrome 159 did) fails here. The notification icon and the question about unfinished work are used as a
// person in a hurry would. --without-browsers leaves out what needs the foreground. Brings windows to the front for about a minute; changes nothing outside
// --data-dir and a temporary folder.
internal static class RunningApp
{
    private delegate bool WindowCallback(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nint extra);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private const string PageTitle = "ClipDock tab check";
    private static int failures;

    [STAThread]
    private static int Main()
    {
        if (!Environment.GetCommandLineArgs().Contains("--data-dir")) throw new InvalidOperationException("Pass --data-dir <folder>: this check must not use the real settings.");
        // Why an address could not be read, without any address; shown with a failure.
        Environment.SetEnvironmentVariable("CLIPDOCK_BROWSER_DIAGNOSTICS", "1");
        var app = new App();
        app.InitializeComponent();
        app.Startup += (_, _) => app.Dispatcher.InvokeAsync(async () =>
        {
            try { await RunAsync((MainWindow)app.MainWindow); }
            catch (Exception e) { Console.Error.WriteLine(e); failures++; }
            app.Shutdown(failures == 0 ? 0 : 1);
        }, DispatcherPriority.Loaded);
        return app.Run();
    }

    private static async Task RunAsync(MainWindow main)
    {
        var profiles = Path.Combine(Path.GetTempPath(), "clipdock-tab-" + Guid.NewGuid().ToString("N"));
        using var site = new HttpListener();
        var port = Random.Shared.Next(20000, 60000);
        site.Prefixes.Add($"http://127.0.0.1:{port}/");
        site.Start();
        _ = Task.Run(() => ServeAsync(site));
        SetCursorPos(5, 5); // Away from every tab: it has to show without the pointer.
        try
        {
            await CheckLifetimeAsync(main);
            await CheckSessionAsync(main);
            if (Environment.GetCommandLineArgs().Contains("--without-browsers")) { await CheckUpdateAsync(main); return; }
            var programs = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }.Select(Environment.GetFolderPath).ToArray();
            string? Find(string path) => programs.Select(folder => Path.Combine(folder, path)).FirstOrDefault(File.Exists);
            var browsers = new[] { ("Chrome", Find(@"Google\Chrome\Application\chrome.exe")), ("Edge", Find(@"Microsoft\Edge\Application\msedge.exe")) };
            Check("Chrome or Edge is installed", browsers.Any(b => b.Item2 is not null));
            foreach (var (name, path) in browsers)
            {
                if (path is null) continue;
                foreach (var language in new[] { "ja", "de" })
                    await CheckBrowserAsync(main, name, path, language, $"http://127.0.0.1:{port}/watch?v={name}-{language}", Path.Combine(profiles, name + language));
            }
            await CheckUpdateAsync(main);
        }
        finally
        {
            site.Stop();
            for (var i = 0; i < 20 && Directory.Exists(profiles); i++)
                try { Directory.Delete(profiles, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(250); }
        }
    }

    private static async Task CheckBrowserAsync(MainWindow main, string name, string path, string language, string url, string profile)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (var argument in new[] { "--user-data-dir=" + profile, "--lang=" + language, "--no-first-run", "--no-default-browser-check",
            "--disable-features=Translate", "--window-position=60,60", "--window-size=1000,640", url }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        try
        {
            nint browser = 0;
            await Until(() => (browser = FindWindow(url, name)) != 0, 60);
            if (browser == 0) { Check($"{name} ({language}) opens its window", false); return; }
            await Task.Delay(1500);
            static Window tab() => Application.Current.Windows.Cast<Window>().Single(w => w.Title == Localization.Text("ClipDock 保存タブ"));
            main.Activate();
            await Bring(new System.Windows.Interop.WindowInteropHelper(main).Handle);
            Check($"{name} ({language}): the tab shows on the browser behind ClipDock", await Until(() => tab().IsVisible, 5));
            await Bring(browser);
            Check($"{name} ({language}): the tab stays while the browser is in front", await Until(() => tab().IsVisible, 5));

            var input = (TextBox)main.FindName("UrlInput");
            // Browsers leave the scheme out of the address they show; ClipDock completes it with https.
            var imported = url.Replace("http://", "https://", StringComparison.Ordinal);
            input.Clear();
            async Task<bool> PressAsync()
            {
                await Bring(browser);
                await Until(() => tab().IsVisible, 5);
                ((Button)tab().Content).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                return await Until(() => input.Text == imported, 15);
            }
            // A browser that has no time to answer is asked again, as a person would.
            Check($"{name} ({language}): pressing it imports the page", await PressAsync() || await PressAsync(), $"got \"{input.Text}\", {Reads()}");

            // With the main window closed to the notification area, the import opens it again.
            main.Hide();
            input.Clear();
            await Bring(browser);
            await Until(() => tab().IsVisible, 5);
            ((Button)tab().Content).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check($"{name} ({language}): an import opens a hidden ClipDock", await Until(() => input.Text == imported && main.IsVisible, 15), Reads());

            await Bring(browser);
            await Until(() => tab().IsVisible, 5);
            Press(0x7A); // F11
            Check($"{name} ({language}): nothing covers a full screen page", await Until(() => !tab().IsVisible, 5));
            Press(0x7A);
            Check($"{name} ({language}): the tab is back afterwards", await Until(() => tab().IsVisible, 5));
        }
        finally { try { process.Kill(true); } catch (InvalidOperationException) { } }
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task CheckLifetimeAsync(MainWindow main)
    {
        object? Field(string name) => typeof(MainWindow).GetField(name, Private)!.GetValue(main);
        object? Call(string name) => typeof(MainWindow).GetMethod(name, Private)!.Invoke(main, []);
        var tray = Field("trayIcon")!;
        bool IconShown() => (bool)tray.GetType().GetProperty("IsVisible", Private)!.GetValue(tray)!;
        Check("the notification icon is there", await Until(IconShown, 70));
        // What Explorer sends after a restart, and Windows when the main display's scaling changes.
        var icon = ((System.Windows.Interop.HwndSource)tray.GetType().GetField("window", Private)!.GetValue(tray)!).Handle;
        SendMessage(icon, RegisterWindowMessage("TaskbarCreated"), 0, 0);
        Check("it is still there after the display's scaling changed", IconShown());
        (main.Left, main.Top, main.Width, main.Height) = (40, 30, 800, 640);
        await Task.Delay(300);
        main.Close();
        Check("closing the window hides it", !main.IsVisible);
        var saved = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText((string)Field("settingsFile")!), Json.Options)!.Window;
        var scale = System.Windows.Media.VisualTreeHelper.GetDpi(main).DpiScaleX;
        Check("its size and place are saved for the next launch", saved is { IsValid: true, Maximized: false } && saved.Right - saved.Left == (int)Math.Round(800 * scale), $"{saved}");

        ((CancellationTokenSource?)Field("installCancellation"))?.Cancel();
        await Until(() => !(bool)Field("installing")!, 30);
        var library = (DownloadLibrary)Field("library")!;
        var item = library.Add(new DownloadRequest { Url = "https://example.com/waiting.mp4" }, Path.GetTempPath())!;
        Call("RequestExit");
        Check("quitting with unfinished work asks first", await Until(() => Field("quitQuestion") is Window { IsVisible: true }, 5) && main.IsVisible);
        var question = (Window)Field("quitQuestion")!;
        Call("ShowFromTray");
        Call("RequestExit");
        main.Close();
        await Task.Delay(500);
        Check("the icon, a second Quit and the close button leave the one question open",
            ReferenceEquals(Field("quitQuestion"), question) && Application.Current.Windows.OfType<ConfirmDialog>().Count() == 1);
        question.Close();
        await Until(() => Field("quitQuestion") is null, 5);
        main.Close();
        await Task.Delay(500);
        Check("after going on, the close button hides the window again", !main.IsVisible && !(bool)Field("shuttingDown")! && item.CanCancel);
        library.Cancel(item);
        library.Remove(item);
        Call("ShowFromTray");
        Check("and the icon opens it", main.IsVisible);

        // The page behind the settings is dimmed: the Tab key must not wander off to it.
        var layer = (FrameworkElement)main.FindName("SettingsLayer");
        typeof(MainWindow).GetMethod("OpenSettings_Click", Private)!.Invoke(main, [main, new RoutedEventArgs()]);
        await Task.Delay(200);
        var strayed = "";
        for (var i = 0; i < 12 && strayed.Length == 0; i++)
        {
            var focused = System.Windows.Input.FocusManager.GetFocusedElement(main) as FrameworkElement;
            if (focused is null || !layer.IsAncestorOf(focused)) strayed = $"{focused?.Name ?? "nothing"} after {i}";
            else focused.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
        }
        Check("the Tab key stays in the open settings", strayed.Length == 0, strayed);
        Call("CloseSettings");
    }

    // The browser behind the sign-in session ends when it is not needed, unless that would sign the user out of a site.
    private static async Task CheckSessionAsync(MainWindow main)
    {
        var session = typeof(MainWindow).GetField("browserSession", Private)!.GetValue(main)!;
        object? Field(string name) => session.GetType().GetField(name, Private)!.GetValue(session);
        async Task ReadAsync() => await (Task<SessionCookieFile?>)session.GetType().GetMethod("CreateCookieFileAsync", Private)!
            .Invoke(session, [new DownloadRequest { Url = "https://example.com/video" }, CancellationToken.None])!;
        Directory.CreateDirectory((string)Field("profileDirectory")!);
        ((DispatcherTimer)Field("idle")!).Interval = TimeSpan.FromSeconds(1);
        await ReadAsync();
        var clock = Stopwatch.StartNew();
        if (Field("controller") is not Task<Microsoft.Web.WebView2.Core.CoreWebView2Controller> { IsCompletedSuccessfully: true } first) { Check("the sign-in session can be read", false); return; }
        using var browser = Process.GetProcessById((int)first.Result.CoreWebView2.BrowserProcessId);
        Check("the sign-in browser is let go when it is not needed", await Until(() => Field("controller") is null, 30));
        // How long it then takes is its own affair: a second or two, and minutes on a busy build machine.
        Console.WriteLine($"     it {(await Until(() => browser.HasExited, 30) ? "ended" : "still runs")} after {clock.Elapsed.TotalSeconds:0} s");
        await ReadAsync();
        var cookies = ((Task<Microsoft.Web.WebView2.Core.CoreWebView2Controller>)Field("controller")!).Result.CoreWebView2.CookieManager;
        cookies.AddOrUpdateCookie(cookies.CreateCookie("signed-in", "1", "example.com", "/"));
        await ReadAsync();
        await Task.Delay(3000);
        Check("it is started again, and stays while a sign-in would be lost with it", Field("controller") is not null && (await cookies.GetCookiesAsync("https://example.com/")).Count == 1);
        cookies.DeleteAllCookies();
    }

    // ClipDock's own update with a stand-in installer that cannot start.
    private static async Task CheckUpdateAsync(MainWindow main)
    {
        object? Field(string name) => typeof(MainWindow).GetField(name, Private)!.GetValue(main);
        object? Call(string name, params object[] arguments) => typeof(MainWindow).GetMethod(name, Private)!.Invoke(main, arguments);
        // The engine's first download only delays this.
        ((CancellationTokenSource?)Field("installCancellation"))?.Cancel();
        Check("the engine download stops when asked", await Until(() => !(bool)Field("installing")!, 30));
        var library = (DownloadLibrary)Field("library")!;
        var button = (Button)main.FindName("UpdateButton");
        var offer = new UpdateOffer(new Version(99, 0, 0), new Uri("https://example.com/ClipDock-99.0.0.exe"), new string('0', 64), 1);
        void Offer() => Call("OfferUpdate", offer, Path.Combine(Path.GetTempPath(), "clipdock-no-such-installer.exe"));
        void Click() => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        main.Show();
        Offer();
        Check("an update is offered with a button", button.IsVisible && button.IsEnabled);
        var item = library.Add(new DownloadRequest { Url = "https://example.com/video.mp4" }, Path.GetTempPath())!;
        Click();
        Check("pressed while a video waits, it says it will follow", button.IsVisible && !button.IsEnabled);
        library.Cancel(item);
        library.Remove(item);
        Check("an installer that cannot start is reported and withdrawn", !(bool)Call("TryApplyUpdate", true)! && !button.IsVisible && ((Border)main.FindName("AlertBar")).IsVisible);
        Offer();
        Check("the next update can be pressed again", button.IsVisible && button.IsEnabled);

        // Nothing restarts ClipDock by itself while someone is signing in, or right after an update that failed.
        main.Hide();
        var session = Field("browserSession")!;
        session.GetType().GetMethod("Show", Private)!.Invoke(session, ["", () => false, (string _) => { }]);
        Check("an automatic update waits for the sign-in window", !(bool)Call("TryApplyUpdate", false)! && button.IsEnabled && Field("updateFile") is not null);
        Application.Current.Windows.OfType<SessionBrowserWindow>().Single().Close();
        File.WriteAllText((string)Field("updateMarker")!, "99.0.0");
        Call("ReportFinishedUpdate");
        Check("a failed update is not started again by itself", !(bool)Call("TryApplyUpdate", false)! && Field("updateFile") is not null);
    }

    private static string Reads()
    {
        var log = Path.Combine(AppPaths.Data, "browser-diagnostic.log");
        return File.Exists(log) ? string.Join(" | ", File.ReadAllLines(log).TakeLast(3)) : "no read was tried";
    }

    private static async Task ServeAsync(HttpListener site)
    {
        while (site.IsListening)
        {
            try
            {
                var context = await site.GetContextAsync();
                var body = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>{PageTitle} {context.Request.QueryString["v"]}</title><p>ClipDock");
                context.Response.ContentType = "text/html";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private static nint FindWindow(string url, string browser)
    {
        nint found = 0;
        var title = $"{PageTitle} {url[(url.IndexOf("v=", StringComparison.Ordinal) + 2)..]}";
        EnumWindows((window, _) =>
        {
            var text = new StringBuilder(300);
            GetWindowText(window, text, text.Capacity);
            if (!IsWindowVisible(window) || !text.ToString().StartsWith(title, StringComparison.Ordinal)) return true;
            found = window;
            return false;
        }, 0);
        return found;
    }

    private static async Task Bring(nint window)
    {
        for (var i = 0; i < 12 && GetForegroundWindow() != window; i++)
        {
            // Windows lets the process in front, or else the one with the last input (Alt), change the foreground window.
            if (i % 3 == 2) Press(0x12);
            SetForegroundWindow(window);
            await Task.Delay(300);
        }
        if (GetForegroundWindow() != window) throw new InvalidOperationException("A window could not be brought to the front.");
    }

    private static void Press(byte key) { keybd_event(key, 0, 0, 0); keybd_event(key, 0, 2, 0); }

    private static async Task<bool> Until(Func<bool> condition, int seconds)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(100)) if (condition()) return true;
        return condition();
    }

    private static void Check(string name, bool passed, string detail = "")
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}{(passed || detail.Length == 0 ? "" : ": " + detail)}");
        if (!passed) failures++;
    }
}
