using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipDock.Core;
using Microsoft.Web.WebView2.Core;

namespace ClipDock.App;

internal sealed class BrowserSession : IDisposable
{
    private readonly Window owner;
    private readonly string profileDirectory = Path.Combine(AppPaths.Data, "browser-profile");
    private Task<CoreWebView2Environment>? environment;
    private Task<CoreWebView2Controller>? controller;
    private SessionBrowserWindow? browser;
    private bool disposed;
    // A question asked just as the browser process ends is never answered.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private string? currentUrl;
    // See RestAsync.
    private readonly DispatcherTimer idle = new() { Interval = TimeSpan.FromMinutes(1) };
    private int uses;

    internal BrowserSession(Window owner)
    {
        this.owner = owner;
        idle.Tick += (_, _) => _ = RestAsync();
    }
    // The sign-in window outlives a main window that was closed to the notification area.
    internal bool IsOpen => browser is not null;
    public event Action<string>? StatusChanged;

    internal Task<CoreWebView2Environment> EnvironmentAsync() => environment ??= CreateEnvironmentAsync();
    private async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        try
        {
            var created = await CoreWebView2Environment.CreateAsync(null, profileDirectory);
            // The browser process can end at any time while ClipDock waits for weeks: the next use starts a new one.
            created.BrowserProcessExited += (_, _) => { if (environment is { IsCompletedSuccessfully: true } current && current.Result == created) (environment, controller) = (null, null); };
            return created;
        }
        catch { environment = null; throw new InvalidOperationException(ClipDock.Core.Localization.Text("ログイン画面にはMicrosoft Edge WebView2 Runtimeが必要です。Microsoft公式サイトからインストールしてください。")); }
    }
    private async Task<CoreWebView2Controller> CreateControllerAsync()
    {
        try
        {
            var env = await EnvironmentAsync();
            var result = await env.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(owner).EnsureHandle());
            result.IsVisible = false;
            if (disposed) { result.Close(); throw new ObjectDisposedException(nameof(BrowserSession)); }
            return result;
        }
        catch { controller = null; throw; }
    }
    private async Task<CoreWebView2> CoreAsync() => (await (controller ??= CreateControllerAsync())).CoreWebView2;
    private async Task<T> WithCoreAsync<T>(Func<CoreWebView2, Task<T>> use)
    {
        uses++;
        idle.Stop();
        try { return await AskAsync(use); }
        finally { uses--; if (!disposed) idle.Start(); }
    }
    // The browser behind the session takes more memory than ClipDock itself, which waits in the notification area for
    // weeks. Once it has not been needed for a while it ends; the next use starts it again within a second. Some sites'
    // sign-ins last only as long as the browser does: with one of those it stays.
    private async Task RestAsync()
    {
        idle.Stop();
        bool Needed() => disposed || uses > 0 || IsOpen;
        if (Needed() || controller is not { IsCompletedSuccessfully: true } unused) return;
        try
        {
            // An empty address asks for the cookies of all sites.
            var cookies = await unused.Result.CoreWebView2.CookieManager.GetCookiesAsync("");
            if (cookies.Any(c => c.IsSession) || Needed() || controller != unused) return;
            (environment, controller) = (null, null);
            unused.Result.Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { /* It has ended already. */ }
    }
    private async Task<T> AskAsync<T>(Func<CoreWebView2, Task<T>> use)
    {
        async Task<T> UseAsync() => await use(await CoreAsync());
        try { return await UseAsync().WaitAsync(Patience); }
        catch (Exception ex) when (!disposed && ex is InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException)
        {
            // The session behind this object is gone, which may be noticed here before the event says so.
            environment = null; controller = null;
        }
        try { return await UseAsync().WaitAsync(Patience); }
        catch (TimeoutException) { throw new InvalidOperationException(ClipDock.Core.Localization.Text("ログイン情報を読み込めませんでした。アプリを開き直して再試行してください。")); }
    }
    private Task<List<SessionCookie>> CookiesAsync(string url) => WithCoreAsync(core => CookiesAsync(core, url));
    private static async Task<List<SessionCookie>> CookiesAsync(CoreWebView2 core, string url)
    {
        var result = new List<SessionCookie>();
        foreach (var origin in SiteSessionScope.CookieOrigins(url))
        {
            var cookies = await core.CookieManager.GetCookiesAsync(origin);
            result.AddRange(cookies.Select(c => new SessionCookie(c.Domain, c.Path, c.Name, c.Value, c.IsSecure, c.IsHttpOnly,
                c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds())));
        }
        return result;
    }
    internal async Task<SessionCookieFile?> CreateCookieFileAsync(DownloadRequest request, CancellationToken ct)
    {
        if (!request.UseLogin || SiteSessionScope.CookieOrigins(request.Url).Length == 0 || !Directory.Exists(profileDirectory)) return null;
        ct.ThrowIfCancellationRequested();
        List<SessionCookie> cookies;
        // Most videos need no login: without a readable session the save goes on, and a site that does ask for one says so.
        try { cookies = await CookiesAsync(request.Url); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
        ct.ThrowIfCancellationRequested();
        return HasLogin(request.Url, cookies) ? SessionCookieFile.Create(request.Url, cookies, Path.Combine(AppPaths.Data, "sessions")) : null;
    }
    private static bool HasLogin(string url, IEnumerable<SessionCookie> cookies) => cookies.Any(c =>
        c.Value.Length > 0 && (c.Expires == 0 || c.Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) &&
        (SiteSessionScope.Site(url) switch { "x" => c.Name == "auth_token", "youtube" => c.Name is "SAPISID" or "__Secure-3PAPISID" or "__Secure-1PAPISID", _ => true }));

    internal async Task<string> RefreshStatusAsync(string? url = null)
    {
        if (url is not null && SiteSessionScope.AllowsNavigation(url)) currentUrl = url;
        var status = currentUrl is null || !Directory.Exists(profileDirectory) ? ClipDock.Core.Localization.Text("ログインが必要なサイトは「ログイン」から接続できます。") :
            $"{new Uri(currentUrl).Host}: {(HasLogin(currentUrl, await CookiesAsync(currentUrl)) ? SiteSessionScope.Site(currentUrl) is null ? ClipDock.Core.Localization.Text("サイト情報を利用できます") : ClipDock.Core.Localization.Text("ログイン情報あり") : ClipDock.Core.Localization.Text("未接続"))}";
        StatusChanged?.Invoke(status);
        return status;
    }
    internal void Show(string? url, Func<bool> hasActiveDownloads, Action<string> receiveUrl)
    {
        if (browser is null)
        {
            browser = new SessionBrowserWindow(this, hasActiveDownloads, receiveUrl) { Owner = owner };
            browser.Closed += (_, _) => { browser = null; if (!disposed) idle.Start(); };
        }
        browser.Show(); browser.Activate();
        browser.Open(SiteSessionScope.AllowsNavigation(url ?? "") ? url! : "");
    }
    internal async Task ClearAsync()
    {
        await WithCoreAsync(async core => { await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile); return true; });
        await RefreshStatusAsync();
    }
    public void Dispose()
    {
        disposed = true;
        idle.Stop();
        browser?.Close();
        if (controller?.IsCompletedSuccessfully == true) controller.Result.Close();
    }
}
