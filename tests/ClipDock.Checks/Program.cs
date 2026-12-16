

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ClipDock.App;
using ClipDock.Core;
using static CheckAssert;

if (args is ["--download-smoke", var tools, var server, var output])
    return await DownloadSmokeChecks.RunAsync(tools, server, output);
// --filter <text>: run only the checks whose name contains the text (case-insensitive).
var filter = args is ["--filter", var text] ? text : null;
var passed = 0;
var failed = 0;
var skipped = 0;
var clock = Stopwatch.StartNew();
var notes = new List<string>();
void Check(string name, Action check)
{
    if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
    try { check(); passed++; Console.WriteLine("PASS " + name); }
    catch (SkipCheckException ex) { skipped++; Console.WriteLine("SKIP " + name + ": " + ex.Message); notes.Add($"- SKIP {name}: {ex.Message}"); }
    catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL " + name + ": " + ex.Message); notes.Insert(0, $"- **FAIL** {name}: `{ex.Message.ReplaceLineEndings(" ").Replace('`', '\'')}`"); }
}

Check("a language chosen in the app survives restart and wins; without one (first launch, older or unreadable settings) the system's applies", () =>
{
    var directory = Path.Combine(Path.GetTempPath(), "clipdock-language-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, "settings.json");
    try
    {
        // First launch: no settings yet, so the system's display language decides.
        Assert(Localization.ReadPreference(file) is null);
        Localization.Initialize(file, ["es-MX"]);
        Assert(Localization.Language == "es");
        foreach (var language in Localization.Languages)
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new AppSettings("videos", "1080", Language: language), Json.Options));
            Assert(Localization.ReadPreference(file) == language);
            Assert(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Json.Options)!.Language == language);
            // The saved choice wins over every system language, one ClipDock has or not.
            foreach (var system in new[] { "ja-JP", "en-US", "zh-Hans-CN", "es-ES", "fr-FR" })
            {
                Localization.Initialize(file, [system]);
                Assert(Localization.Language == language, system);
            }
        }
        // Settings from before the language menu, and unreadable ones, hold no choice.
        foreach (var json in new[] { "{}", "{\"outputDirectory\":\"videos\",\"quality\":\"720\"}", "{\"language\":\"unknown\"}",
            "{\"language\":null}", "{\"language\":42}", "null", "broken" })
        {
            File.WriteAllText(file, json);
            Assert(Localization.ReadPreference(file) is null, json);
            Localization.Initialize(file, ["zh-CN"]);
            Assert(Localization.Language == "zh-CN", json);
        }
        Assert(JsonSerializer.Deserialize<AppSettings>("{\"outputDirectory\":\"videos\",\"quality\":\"720\"}", Json.Options)!.Language is null);
        Assert(Localization.Normalize("zh-cn") == "zh-CN");
        // An unknown code stays in the current display language rather than switching to Japanese.
        Localization.Initialize("en");
        Assert(Localization.Normalize("fr") == "en" && Localization.Normalize(null) == "en");
    }
    finally { Directory.Delete(directory, true); Localization.Initialize("ja"); }
});
Check("without a saved choice the first system language ClipDock has wins; any other, Traditional Chinese included, gets English", () =>
{
    // Windows passes its display language; macOS its preferred languages, most preferred first. LANG-style names too.
    foreach (var (system, expected) in new (string?[], string)[]
    {
        (["ja-JP"], "ja"), (["ja"], "ja"), (["en-US"], "en"), (["en-GB"], "en"), (["en-JP"], "en"),
        (["zh-CN"], "zh-CN"), (["zh-SG"], "zh-CN"), (["zh-Hans"], "zh-CN"), (["zh-Hans-JP"], "zh-CN"), (["zh-Hans-HK"], "zh-CN"), (["zh"], "zh-CN"),
        (["es-ES"], "es"), (["es-MX"], "es"), (["es-419"], "es"),
        (["zh-TW"], "en"), (["zh-HK"], "en"), (["zh-MO"], "en"), (["zh-Hant"], "en"), (["zh-Hant-TW"], "en"),
        (["fr-FR"], "en"), (["ko-KR"], "en"), (["pt-BR"], "en"), ([""], "en"), ([null], "en"), ([], "en"),
        (["fr-FR", "ja-JP", "en-US"], "ja"), (["zh-Hant-TW", "zh-Hans-CN"], "zh-CN"), (["de-DE", "es-ES", "en-US"], "es"),
        (["ja_JP.UTF-8"], "ja"), (["zh_TW.UTF-8"], "en"), (["zh_CN.UTF-8"], "zh-CN")
    })
        Assert(Localization.FromSystem(system) == expected, string.Join(", ", system));
});
Check("translations retain all format arguments and every XAML resource has a value", () =>
{
    using var stream = typeof(Localization).Assembly.GetManifestResourceStream("ClipDock.Core.Localization.strings.json")!;
    var catalog = JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)!;
    string[] Arguments(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"\{[0-9]+[^}]*\}")
        .Select(m => m.Value).Order().ToArray();
    foreach (var (source, translations) in catalog)
    {
        Assert(translations.Length == 3);
        foreach (var text in translations)
        {
            Assert(!string.IsNullOrWhiteSpace(text));
            Assert(CompositeFormat.Parse(source).MinimumArgumentCount == CompositeFormat.Parse(text).MinimumArgumentCount);
            Assert(Arguments(source).SequenceEqual(Arguments(text)));
        }
    }
    try
    {
        foreach (var language in Localization.Languages)
        {
            Localization.Initialize(language);
            var resources = Localization.Resources.ToDictionary();
            Assert(resources.Count == catalog.Count && resources.Values.All(v => v.Length > 0));
            var item = new DownloadItem { Request = new DownloadRequest { Format = "mp3" }, State = "converting", Title = "日本語の動画" };
            Assert(item.StateLabel.Contains("MP3") && item.Title == "日本語の動画" && item.State == "converting");
            Assert(Localization.Format($"  ·  残り約 {DownloadEngine.Clock(93690)}").Contains("26:01:30") && DownloadEngine.Clock(5) == "00:00:05");
            if (language != "ja") Assert(!item.StateLabel.Contains("仕上げ"));
        }
        Localization.Initialize("en");
        Assert(Localization.Text("保存先") == "Destination");
        Assert(Localization.Text("external error") == "external error");
        Assert(Localization.Format($"保存中 {2} 件  ·  待機 {3} 件") == "2 active  ·  3 queued");
        Assert(Localization.Text("保存先", "es") == "Destino" && Localization.Language == "en");
    }
    finally { Localization.Initialize("ja"); }
});

Check("sign-in startup points at this copy, follows a move and respects Windows' Startup apps switch", () =>
{
    if (!OperatingSystem.IsWindows()) throw new SkipCheckException("the Run key exists only on Windows.");
    CheckStartup();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void CheckStartup()
    {
        var root = @"Software\ClipDock-check-" + Guid.NewGuid().ToString("N");
        var startup = new StartupRegistration(root + @"\Run", root + @"\StartupApproved");
        var installed = @"C:\Users\Test User\AppData\Local\Programs\ClipDock\ClipDock.exe";
        var moved = @"D:\Portable ClipDock\ClipDock.exe";
        try
        {
            Assert(!startup.IsEnabled(installed) && !startup.DisabledByWindows());
            startup.Enable(installed, clearWindowsSwitch: false);
            using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root + @"\Run")!)
                Assert((string)run.GetValue(StartupRegistration.ValueName)! == "\"" + installed + "\" --background");
            Assert(startup.IsEnabled(installed) && startup.Targets(installed.ToUpperInvariant()) && !startup.Targets(moved));
            startup.Enable(moved, clearWindowsSwitch: false);
            Assert(startup.IsEnabled(moved) && !startup.Targets(installed));

            // Turned off in Settings > Apps > Startup: launch keeps it off, the app's own switch turns it back on.
            using (var approval = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root + @"\StartupApproved"))
                approval.SetValue(StartupRegistration.ValueName, new byte[] { 3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, Microsoft.Win32.RegistryValueKind.Binary);
            startup.Enable(moved, clearWindowsSwitch: false);
            Assert(startup.DisabledByWindows() && !startup.IsEnabled(moved) && startup.Targets(moved));
            startup.Enable(moved, clearWindowsSwitch: true);
            Assert(!startup.DisabledByWindows() && startup.IsEnabled(moved));
            using (var approval = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root + @"\StartupApproved"))
                approval.SetValue(StartupRegistration.ValueName, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
            Assert(!startup.DisabledByWindows() && startup.IsEnabled(moved));

            startup.Disable();
            Assert(!startup.Targets(moved));
            startup.Disable();
            foreach (var command in new string?[] { null, "", "\"", "\"\"", "C:\\ClipDock.exe", "\"C:\\ClipDock.exe", "\"\0\" --background" })
                Assert(StartupRegistration.Target(command) is null);
            Assert(StartupRegistration.Target(StartupRegistration.Command(moved)) == moved);
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, false); }
    }
});
Check("the Mac login item starts this bundle hidden, follows a move and is never written from a disk image", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "clipdock-agents-" + Guid.NewGuid().ToString("N"));
    var item = new ClipDock.Mac.LoginItem(Path.Combine(folder, "LaunchAgents"));
    var installed = "/Applications/ClipDock.app/Contents/MacOS/ClipDock";
    var moved = "/Users/test user/Apps & Tools/ClipDock <新>.app/Contents/MacOS/ClipDock";
    try
    {
        Assert(ClipDock.Mac.LoginItem.BundleExecutable(installed) == installed && ClipDock.Mac.LoginItem.BundleExecutable(moved) == moved);
        foreach (var path in new string?[] { null, "", "ClipDock.app/Contents/MacOS/ClipDock", "/usr/local/bin/ClipDock", "/x/ClipDock/Contents/MacOS/ClipDock", "/x/ClipDock.app/MacOS/ClipDock" })
            Assert(ClipDock.Mac.LoginItem.BundleExecutable(path) is null);
        Assert(ClipDock.Mac.LoginItem.IsTemporary("/Volumes/ClipDock/ClipDock.app/Contents/MacOS/ClipDock") &&
            ClipDock.Mac.LoginItem.IsTemporary("/private/var/folders/x/AppTranslocation/1234/d/ClipDock.app/Contents/MacOS/ClipDock") &&
            !ClipDock.Mac.LoginItem.IsTemporary(installed) && !ClipDock.Mac.LoginItem.IsTemporary(moved));

        Assert(!item.Targets(installed));
        item.Enable(installed);
        var plist = File.ReadAllText(item.AgentFile);
        Assert(Path.GetFileName(item.AgentFile) == "app.clipdock.ClipDock.plist" && item.Targets(installed) && !item.Targets(moved));
        Assert(plist.Contains("<string>" + installed + "</string>") && plist.Contains("<string>--background</string>") &&
            plist.Contains("<key>RunAtLoad</key>") && plist.Contains("<string>Aqua</string>") && plist.Contains("<string>Interactive</string>"));
        if (!OperatingSystem.IsWindows())
            Assert(File.GetUnixFileMode(item.AgentFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead));
        // Unchanged files are left alone (macOS announces every new background item); a moved copy rewrites the target.
        var written = File.GetLastWriteTimeUtc(item.AgentFile);
        File.SetLastWriteTimeUtc(item.AgentFile, written.AddHours(-1));
        item.Enable(installed);
        Assert(File.GetLastWriteTimeUtc(item.AgentFile) == written.AddHours(-1));
        item.Enable(moved);
        Assert(item.Targets(moved) && !item.Targets(installed) && File.ReadAllText(item.AgentFile).Contains("Apps &amp; Tools/ClipDock &lt;新&gt;.app"));
        Assert(ClipDock.Mac.LoginItem.Target(ClipDock.Mac.LoginItem.Plist(moved)) == moved);

        foreach (var other in new string?[] { null, "", "not xml", "<plist><dict/></plist>",
            ClipDock.Mac.LoginItem.Plist(installed).Replace("app.clipdock.ClipDock</string>\n    <key>ProgramArguments", "com.example.Other</string>\n    <key>ProgramArguments"),
            ClipDock.Mac.LoginItem.Plist(installed).Replace("<string>--background</string>", ""),
            ClipDock.Mac.LoginItem.Plist("relative/ClipDock") })
            Assert(ClipDock.Mac.LoginItem.Target(other) is null);

        item.Disable();
        Assert(!File.Exists(item.AgentFile) && !item.Targets(moved));
        item.Disable();
    }
    finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
});
Check("only absolute HTTP(S) URLs are accepted", () =>
{
    foreach (var url in new[] { "file:///C:/secret", "javascript:alert(1)", "ftp://a.com/file", "--exec=calc", "https://u:p@example.com/v", "https://example.com/\n--exec", "", "https://" })
        Assert(!DownloadRequest.IsWebUrl(url));
    Assert(DownloadRequest.IsWebUrl("https://example.com/video?id=a&token=b"));
});
Check("unsupported qualities and formats cannot become downloader arguments", () =>
{

    Throws<ArgumentException>(() => new DownloadRequest { Url = "https://example.com", Quality = "1080 --exec calc" }.Validated());
    foreach (var format in new string?[] { "avi", "MP3", "mp3 --exec calc", "", null })
        Throws<ArgumentException>(() => new DownloadRequest { Url = "https://example.com", Format = format! }.Validated());
});
Check("legacy requests, history and settings default to MP4 with the browser tab on", () =>
{
    var request = JsonSerializer.Deserialize<DownloadRequest>("{\"url\":\"https://example.com/video\"}", Json.Options)!.Validated();
    var settings = JsonSerializer.Deserialize<AppSettings>("{\"outputDirectory\":\"videos\",\"quality\":\"720\"}", Json.Options)!;
    Assert(request.Format == "mp4" && settings.Format == "mp4" && settings.BrowserOverlayEnabled && request.UseLogin && settings.UseLogin);
    // Settings written before the notification-area version start at sign-in and explain the icon once.
    Assert(settings.StartAtLogin && !settings.TrayNoticeShown);
    var saved = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings with { StartAtLogin = false, TrayNoticeShown = true }, Json.Options), Json.Options)!;
    Assert(!saved.StartAtLogin && saved.TrayNoticeShown);
    var item = new DownloadItem { Request = request with { Format = "mp3" }, State = "converting" };
    Assert(item.FormatLabel == "MP3" && item.StateLabel.Contains("MP3") && item.Meta.Contains("音声のみ"));
    Assert(item.Save().Request.Format == "mp3");
});
Check("the browser tab is turned on once for settings from 1.0.7 and earlier, then stays as chosen", () =>
{
    // 1.0.7 always saved the tab, off unless the user had turned it on, and no version.
    var old = JsonSerializer.Deserialize<AppSettings>("{\"outputDirectory\":\"videos\",\"quality\":\"720\",\"browserOverlayEnabled\":false,\"startAtLogin\":false}", Json.Options)!;
    Assert(old.Version == 0 && !old.BrowserOverlayEnabled);
    var upgraded = old.Upgraded();
    Assert(upgraded.BrowserOverlayEnabled && upgraded.Version == AppSettings.CurrentVersion);
    Assert(!upgraded.StartAtLogin && upgraded.Quality == "720", "nothing else changes");
    // Turned off after the upgrade: saved with the current version, so the choice survives the next launch.
    var off = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(upgraded with { BrowserOverlayEnabled = false }, Json.Options), Json.Options)!;
    Assert(off.Version == AppSettings.CurrentVersion && !off.Upgraded().BrowserOverlayEnabled);
});
Check("legacy history keeps download fields and drops retired browser credentials", () =>
{
    var request = JsonSerializer.Deserialize<DownloadRequest>("{\"url\":\"https://example.com/video\",\"quality\":\"720\",\"cookies\":[{\"value\":\"old-secret\"}],\"restrictYouTube\":true}", Json.Options)!.Validated();
    var saved = JsonSerializer.Serialize(new DownloadItem { Request = request }.Save(), Json.Options);
    Assert(request.Quality == "720" && request.Format == "mp4" && !saved.Contains("old-secret") && !saved.Contains("cookies") && !saved.Contains("restrictYouTube"));
});
Check("X missing-video errors explain authentication limits and preserve diagnostics", () =>
{
    const string error = "[twitter] Downloading GraphQL JSON\nERROR: [twitter] 123: No video could be found in this tweet\nURL: https://x.com/example/status/123 [Cookie]";
    foreach (var url in new[] { "https://x.com/example/status/123", "https://twitter.com/example/status/123", "https://mobile.twitter.com/example/status/123", "https://WWW.X.COM/example/status/123" })
    {
        var detail = DownloadFailure.Describe(url, error);
        Assert(detail.StartsWith("Xの動画情報を取得できませんでした。", StringComparison.Ordinal));
        Assert(detail.Contains("場合があります。") && detail.Contains("ClipDock内でXにログイン") && detail.Contains("ONにして再試行"));
        Assert(detail.EndsWith("\n" + error, StringComparison.Ordinal));
        Assert(DownloadFailure.Describe(url, detail) == detail);
    }
});
Check("X failure guidance leaves other errors and unrelated or malformed URLs unchanged", () =>
{
    const string error = "ERROR: No video could be found in this tweet";
    foreach (var url in new string?[] { "https://example.com/video", "https://x.com.example.com/video", "https://nottwitter.com/video", "file://x.com/video", "not a URL", "", null })
        Assert(DownloadFailure.Describe(url, error) == error);
    foreach (var detail in new[] { "一時ログイン情報を削除できませんでした。", "", "ERROR: Requested tweet is unavailable" })
        Assert(DownloadFailure.Describe("https://x.com/example/status/123", detail) == detail);
    Assert(DownloadFailure.Describe("https://x.com/example/status/123", null) == "");
});
Check("a failed save says what to do in the display language, above the engine's own words and once only", () =>
{
    const string cookies = " Use --cookies-from-browser or --cookies for the authentication. See  https://github.com/yt-dlp/yt-dlp/wiki/FAQ  for how to manually pass cookies";
    // Messages of yt-dlp 2026.12.12, as the engine leaves them (URL queries removed).
    var cases = new (string Hint, string Error, string Shown)[]
    {
        ("ログインが必要な動画です。", "WARNING: [youtube] a: This video is age-restricted\nERROR: [youtube] a: Sign in to confirm your age. This video may be inappropriate for some users." + cookies,
            "ERROR: [youtube] a: Sign in to confirm your age. This video may be inappropriate for some users."),
        ("ログインが必要な動画です。", "ERROR: [youtube] a: Sign in to confirm you’re not a bot." + cookies, "ERROR: [youtube] a: Sign in to confirm you’re not a bot."),
        ("ログインが必要な動画です。", "ERROR: [youtube] a: Private video. Sign in if you've been granted access to this video", "ERROR: [youtube] a: Private video. Sign in if you've been granted access to this video"),
        ("お住まいの地域からは", "ERROR: [youtube] a: Video unavailable. The uploader has not made this video available in your country", "ERROR: [youtube] a: Video unavailable. The uploader has not made this video available in your country"),
        ("動画が見つかりません。", "ERROR: [youtube] a: This video is unavailable", "ERROR: [youtube] a: This video is unavailable"),
        ("動画が見つかりません。", "ERROR: [vimeo] 1: Unable to download webpage: HTTP Error 404: Not Found (caused by <HTTPError 404: Not Found>)", "ERROR: [vimeo] 1: Unable to download webpage: HTTP Error 404: Not Found"),
        ("動画が見つかりません。", "ERROR: [dailymotion] x1: Not found.", "ERROR: [dailymotion] x1: Not found."),
        ("ログインが必要な動画です。", "ERROR: [vimeo] 1: The web client only works when logged-in. Use --cookies, --cookies-from-browser, --username and --password, --netrc-cmd, or --netrc (vimeo) to provide account credentials.", "ERROR: [vimeo] 1: The web client only works when logged-in."),
        ("サイトに接続を拒否されました。", "ERROR: [generic] a: Unable to download webpage: HTTP Error 403: Forbidden (caused by <HTTPError 403: Forbidden>)", "ERROR: [generic] a: Unable to download webpage: HTTP Error 403: Forbidden"),
        ("サイトに接続を拒否されました。", "ERROR: [TikTok] 1: Your IP address is blocked from accessing this post", "ERROR: [TikTok] 1: Your IP address is blocked from accessing this post"),
        ("短い間にアクセスが集中した", "ERROR: [generic] a: Unable to download webpage: HTTP Error 429: Too Many Requests", "ERROR: [generic] a: Unable to download webpage: HTTP Error 429: Too Many Requests"),
        ("このページからの保存には対応していません。", "WARNING: [generic] Falling back on generic information extractor\nERROR: Unsupported URL: https://example.com/", "ERROR: Unsupported URL: https://example.com/"),
        ("サイトに接続できませんでした。", "ERROR: [generic] a: Unable to download webpage: Failed to resolve 'a.example' ([Errno 11001] getaddrinfo failed) (caused by TransportError(\"Failed to resolve\"))", "ERROR: [generic] a: Unable to download webpage: Failed to resolve 'a.example' ([Errno 11001] getaddrinfo failed)"),
        ("動画の情報を読み取れませんでした。", "ERROR: [Instagram] a: No video formats found!; please report this issue on  https://github.com/yt-dlp/yt-dlp/issues , filling out the appropriate issue template.", "ERROR: [Instagram] a: No video formats found!"),
        ("保存先の空き容量が足りません。", "ERROR: unable to write data: [Errno 28] No space left on device", "ERROR: unable to write data: [Errno 28] No space left on device"),
        ("保存先のフォルダーに書き込めません。", "ERROR: unable to open for writing: [Errno 13] Permission denied: 'E:\\videos\\a.mp4.part'", "ERROR: unable to open for writing: [Errno 13] Permission denied: 'E:\\videos\\a.mp4.part'"),
        ("DRM（コピー防止）で保護された", "ERROR: [a] b: This video is DRM protected", "ERROR: [a] b: This video is DRM protected"),
        ("まだ始まっていない配信", "ERROR: [youtube] a: This live event will begin in 3 hours.", "ERROR: [youtube] a: This live event will begin in 3 hours."),
        ("お住まいの地域からは", "ERROR: [a] b: This content is not available in your region", "ERROR: [a] b: This content is not available in your region"),
        // The advice is the only thing that tells the cause here: what the history keeps no longer says it.
        ("ログインが必要な動画です。", "ERROR: [a] b: Please sign in. Use --cookies, --cookies-from-browser, --username and --password or --netrc to provide account credentials", "ERROR: [a] b: Please sign in."),
        ("ログインが必要な動画です。", "ERROR: [Instagram] a: Instagram sent an empty media response. Check if this post is accessible in your browser without being logged-in. If it is not, then use --cookies-from-browser or --cookies for the authentication.", "ERROR: [Instagram] a: Instagram sent an empty media response. Check if this post is accessible in your browser without being logged-in."),
        ("動画の情報を読み取れませんでした。", "ERROR: [a] b: An extractor error has occurred. (caused by KeyError('data')); please report this issue on  https://github.com/yt-dlp/yt-dlp/issues , filling out the appropriate issue template.", "ERROR: [a] b: An extractor error has occurred.")
    };
    try
    {
        foreach (var (hint, error, shown) in cases)
        {
            var detail = DownloadFailure.Describe("https://example.com/v", error);
            Assert(detail.StartsWith(hint, StringComparison.Ordinal) && detail.EndsWith("\n" + shown, StringComparison.Ordinal) && detail.Count(c => c == '\n') == 1, detail);
            Assert(DownloadFailure.Describe("https://example.com/v", detail) == detail);
            // Saved history opened in another display language.
            Localization.Initialize("en");
            var english = DownloadFailure.Describe("https://example.com/v", detail);
            Assert(!english.Contains(hint) && english.EndsWith("\n" + shown, StringComparison.Ordinal) && english.Count(c => c == '\n') == 1, english);
            Localization.Initialize("ja");
            Assert(DownloadFailure.Describe("https://example.com/v", english) == detail);
        }
    }
    finally { Localization.Initialize("ja"); }
    // ClipDock's own messages and unknown engine errors are shown as they are.
    foreach (var detail in new[] { "このURLから保存できる動画が見つかりませんでした。動画そのもののページのURLを入力してください。", "ERROR: [a] b: Something new happened" })
        Assert(DownloadFailure.Describe("https://example.com/v", detail) == detail);
});
Check("a destination that cannot be used is named as the reason before anything is fetched", () =>
{
    var root = Path.Combine(Path.GetTempPath(), "clipdock-destination-" + Guid.NewGuid().ToString("N"));
    File.WriteAllText(root, "a file where the folder should be");
    try
    {
        var item = new DownloadItem { OutputDirectory = Path.Combine(root, "videos"), Request = new DownloadRequest { Url = "https://example.com/v" }.Validated() };
        DownloadEngine.RunAsync(item, Path.Combine(root, "tools"), action => action(), default).GetAwaiter().GetResult();
        Assert(item.State == "failed" && item.Detail.StartsWith("保存先のフォルダーに書き込めません。") && item.Detail.Split('\n').Length == 2, item.Detail);
        Assert(DownloadFailure.Describe(item.Request.Url, item.Detail) == item.Detail);
    }
    finally { File.Delete(root); }
});
Check("invalid referer and header controls are removed", () =>
{
    var r = new DownloadRequest { Url = "https://example.com/v", Referer = "https://evil.test/\r\nX: y", UserAgent = "Chrome\r\nBad", Title = new string('a', 500) }.Validated();
    Assert(r.Referer == "" && r.UserAgent == "ChromeBad" && r.Title.Length == 200);
});
Check("a settings or history file that cannot be read is kept beside its replacement", () =>
{
    var file = Path.Combine(Path.GetTempPath(), "clipdock-aside-" + Guid.NewGuid().ToString("N"));
    try
    {
        AppPaths.SetAside(file);
        Assert(!File.Exists(file + ".unreadable"));
        foreach (var damaged in new[] { "{half", "other" })
        {
            File.WriteAllText(file, damaged);
            AppPaths.SetAside(file);
            Assert(File.ReadAllText(file + ".unreadable") == damaged && File.Exists(file));
        }
    }
    finally { File.Delete(file); File.Delete(file + ".unreadable"); }
});
Check("the window's place survives in the settings, and an impossible one is ignored", () =>
{
    var place = new WindowPlace(-1200, 40, -200, 860, true);
    var saved = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(new AppSettings("videos", "1080", Window: place), Json.Options), Json.Options)!;
    Assert(saved.Window == place && place.IsValid && saved.Upgraded().Window == place);
    Assert(JsonSerializer.Deserialize<AppSettings>("{\"outputDirectory\":\"videos\",\"quality\":\"720\"}", Json.Options)!.Window is null);
    foreach (var wrong in new[] { new WindowPlace(0, 0, 0, 0, false), new WindowPlace(0, 0, 100, 900, false), new WindowPlace(int.MinValue, 0, int.MaxValue, 900, false) }) Assert(!wrong.IsValid);
});
Check("text limits never keep half of a surrogate pair", () =>
{
    Assert(DownloadRequest.CleanText("ab🎬", 3) == "ab");
    Assert(DownloadRequest.CleanText("ab🎬", 4) == "ab🎬");
    Assert(DownloadRequest.CleanText(null, 4) == "" && DownloadRequest.CleanText("a\tb", 0) == "");
});
Check("progress parses download percentages, speed and ETA", () =>
{
    var p = DownloadProgress.Parse("CLIPDOCK_PROGRESS {\"downloaded_bytes\":512,\"total_bytes\":1024,\"speed\":128,\"eta\":4,\"status\":\"downloading\"}");
    Assert(p is { Percent: 50, BytesPerSecond: 128, SecondsRemaining: 4, Finished: false });
});
Check("unknown sizes and malformed progress do not break the queue", () =>
{
    Assert(DownloadProgress.Parse("CLIPDOCK_PROGRESS {\"status\":\"finished\",\"speed\":null,\"eta\":null}") is { Percent: 0, Finished: true });
    Assert(DownloadProgress.Parse("CLIPDOCK_PROGRESS {bad}") is null);
    Assert(DownloadProgress.Parse("CLIPDOCK_PROGRESS []") is null);
    Assert(DownloadProgress.Parse("normal log") is null);
});
Check("estimated progress is clamped", () => Assert(DownloadProgress.Parse("CLIPDOCK_PROGRESS {\"downloaded_bytes\":200,\"total_bytes_estimate\":100}")?.Percent == 100));
Check("separate video and audio keep one increasing progress bar until the completed file is ready", () =>
{
    var tracker = new DownloadProgressTracker(); tracker.SetParts("[\"137\",\"140\"]");
    Assert(tracker.Apply(new(50, 100, 2, false, "video")).Percent == 23.75);
    var video = tracker.Apply(new(100, 100, 0, true, "video"));
    Assert(video.Percent == 47.5 && !video.Finished);
    Assert(tracker.Apply(new(100, 100, 0, true, "video")).Percent == 47.5);
    Assert(tracker.Apply(new(0, 100, 2, false, "audio")).Percent == 47.5);
    var audio = tracker.Apply(new(100, 100, 0, true, "audio"));
    Assert(audio.Percent == 95 && audio.Finished);
    Assert(tracker.Apply(new(10, 100, 2, false, "audio")).Percent == 95);
});
Check("several videos of one page share one rising progress bar", () =>
{
    var tracker = new DownloadProgressTracker();
    Assert(tracker is { Entry: 1, Entries: 1 });
    var shown = new List<double>();
    for (var entry = 1; entry <= 2; entry++)
    {
        tracker.StartEntry($"{{\"playlist_index\": {entry}, \"n_entries\": 2, \"playlist_title\": \"A post\"}}"); tracker.SetParts("[\"137\",\"140\"]");
        Assert(tracker.Entry == entry && tracker.Entries == 2 && tracker.EntriesTitle == "A post");
        foreach (var part in new[] { "video", "audio" })
        {
            var half = tracker.Apply(new(50, 100, 7, false, part));
            Assert(!half.Finished && half.SecondsRemaining == 7);
            shown.Add(half.Percent);
            var done = tracker.Apply(new(100, 100, 0, true, part));
            Assert(done.Finished == (part == "audio") && done.SecondsRemaining is null);
            shown.Add(done.Percent);
        }
    }
    Assert(shown.SequenceEqual([11.875, 23.75, 35.625, 47.5, 59.375, 71.25, 83.125, 95]), string.Join(", ", shown));
    // One video reports no list at all; anything unreadable leaves the position as it was.
    foreach (var json in new[] { "{}", "{\"playlist_index\":null,\"n_entries\":null}" }) { tracker.StartEntry(json); Assert(tracker is { Entry: 1, Entries: 1, EntriesTitle: "" }); }
    tracker.StartEntry("{\"playlist_index\":2,\"n_entries\":3,\"playlist_title\":\"cut \\ud83c\"}");
    Assert(tracker is { Entry: 2, Entries: 3, EntriesTitle: "" }, "a title cut inside an emoji keeps the position");
    tracker.StartEntry("{}");
    foreach (var json in new[] { "[]", "{bad" }) { tracker.StartEntry(json); Assert(tracker is { Entry: 1, Entries: 1 }); }
});
// Engine arguments and output checks use one absolute folder that is valid on every OS.
var videos = Rooted("videos");
Check("CLI uses discrete arguments and URL terminator, ignores external configs", () =>
{
    var url = "https://example.com/v?x=\" & calc & echo \"";
    var start = DownloadPlan.Create(new DownloadRequest { Url = url, Title = "--exec calc" }, Rooted("tool space"), Rooted("video space"), new string('a', 32));
    Assert(!start.UseShellExecute && start.CreateNoWindow);
    Assert(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
    Assert(start.ArgumentList[^2] == "--" && start.ArgumentList[^1] == url);
    Assert(start.ArgumentList.Contains("--ignore-config") && start.ArgumentList.Contains("--no-playlist"));
    Assert(start.ArgumentList[start.ArgumentList.IndexOf("--playlist-end") + 1] == "20");
    // Longest possible name: 90 + " [" + 50 + "]-" + 8 + "-1000" characters, within what is never trimmed.
    Assert(start.ArgumentList[start.ArgumentList.IndexOf("--output") + 1] == "%(title).90B [%(id).50B]-aaaaaaaa%(playlist_index&-{}|)s.%(ext)s");
    // In a deep folder on Windows the title is shortened, so the engine's longest file stays below 260 characters.
    if (OperatingSystem.IsWindows())
        foreach (var (folder, title) in new[] { (@"C:\Users\user\Downloads\ClipDock", 81), (@"D:\" + new string('d', 60) + @"\" + new string('e', 40), 20) })
        {
            var name = DownloadPlan.Create(new DownloadRequest { Url = url }, Rooted("tools"), folder, new string('a', 32)).ArgumentList is var deep ? deep[deep.IndexOf("--output") + 1] : "";
            Assert(name.StartsWith($"%(title).{title}B "), name);
        }
    Assert(90 + 2 + 50 + 2 + 8 + 5 <= int.Parse(start.ArgumentList[start.ArgumentList.IndexOf("--trim-filenames") + 1]));
    Assert(start.ArgumentList.Contains("bv*+ba/b"));
    Assert(start.ArgumentList.Contains("--recode-video") && start.ArgumentList.Contains("--abort-on-unavailable-fragments"));
    Assert(start.ArgumentList[start.ArgumentList.IndexOf("--concurrent-fragments") + 1] == "4");
    Assert(!start.ArgumentList.Contains("--cookies") && !start.ArgumentList.Contains("--cookies-from-browser"));
    Assert(!start.ArgumentList.Contains("--exec"));
});
Check("a chosen quality comes before every other preference and never rules a video out", () =>
{
    foreach (var quality in new[] { "best", "480", "720", "1080", "2160" })
    {
        var args = DownloadPlan.Create(new DownloadRequest { Url = "https://a.test", Quality = quality }, Rooted("tools"), videos, new string('b', 32)).ArgumentList;
        var fields = args[args.IndexOf("--format-sort") + 1].Split(',').ToList();
        // A filter would fail where only larger pictures exist, and one on the height would take upright videos for wide ones.
        Assert(args[args.IndexOf("--format") + 1] == "bv*+ba/b" && !args.Any(a => a.Contains("height")));
        Assert(fields[0] == "lang" && (quality == "best" ? fields[1] == "quality" && fields[2] == "res" : fields[1] == "res:" + quality && fields[2] == "quality"));
    }
});
Check("format sort ranks resolution above the H.264/AAC preference", () =>
{
    var args = DownloadPlan.Create(new DownloadRequest { Url = "https://a.test", Quality = "2160" }, Rooted("tools"), videos, new string('c', 32)).ArgumentList;
    var fields = args[args.IndexOf("--format-sort") + 1].Split(',').ToList();
    Assert(fields.IndexOf("res:2160") >= 0 && fields.IndexOf("res:2160") < fields.IndexOf("vcodec:h264") && fields.IndexOf("vcodec:h264") < fields.IndexOf("acodec:aac"));
});
Check("MP3 extracts best available audio without a video height cap or video recoding", () =>
{
    var args = DownloadPlan.Create(new DownloadRequest { Url = "https://a.test", Quality = "480", Format = "mp3" }, Rooted("tools"), videos, new string('c', 32)).ArgumentList;
    Assert(args[args.IndexOf("--format") + 1] == "ba/b");
    Assert(args.Contains("--extract-audio") && args[args.IndexOf("--audio-format") + 1] == "mp3");
    Assert(args.Contains("--embed-metadata") && new[] { "comment", "purl", "description", "synopsis" }.All(tag => args.Contains($":(?P<meta_{tag}>)")), "the page's address stays out of the file");
    Assert(!args.Contains("--recode-video") && !args.Contains("--merge-output-format") && !args.Any(a => a.Contains("height")));
    Assert(DownloadPlan.IsOutputFile(Path.Combine(videos, "audio.MP3"), videos, "mp3"));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "audio.mp4"), videos, "mp3"));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "audio.mp3"), videos, "mp4"));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "..", "audio.mp3"), videos, "mp3"));
});
Check("a retry builds only on files known to be whole or a true beginning, and deletes the rest", () =>
{
    var output = Path.Combine(Path.GetTempPath(), "clipdock-resume-" + Guid.NewGuid().ToString("N"));
    var job = new string('a', 32);
    var work = DownloadPlan.WorkDirectory(output, job);
    WorkFolder Open(bool fromScratch = false) => WorkFolder.OpenAsync(work, fromScratch).GetAwaiter().GetResult();
    void Put(string name, int length) => File.WriteAllBytes(Path.Combine(work, name), new byte[length]);
    string Left() => string.Join(" ", Directory.GetFileSystemEntries(work).Select(path => $"{Path.GetFileName(path)}:{(File.Exists(path) ? new FileInfo(path).Length : -1)}").Where(n => !n.StartsWith("clipdock.json")).Order(StringComparer.Ordinal));
    static DownloadProgress Says(string file, long total, bool pieces = false, bool finished = false) => new(0, 0, null, finished, Path.Combine("temp", file), total, pieces);
    try
    {
        DownloadPlan.PrepareWorkDirectory(output, job);
        // Left by a version that took no notes: nothing can be told about it.
        Put("Old.mp4.part", 10); Put("Old.mp3", 5); Directory.CreateDirectory(Path.Combine(work, "folder"));
        var first = Open();
        Assert(Left() == "" && !first.Continues);

        Assert(first.Accepts(Says("V.f137.mp4", 100)) && first.Accepts(Says("A.f140.m4a", 50)) && first.Accepts(Says("Done.mp4", 30)) && first.Accepts(Says("Unknown.mp4", 0)));
        // A file in pieces stays one, although its last word gives a size.
        Assert(first.Accepts(Says("Pieces.mp4", 0, pieces: true)) && first.Accepts(Says("Pieces.mp4", 70, finished: true)));
        Put("V.f137.mp4.part", 40); Put("A.f140.m4a", 50); Put("Done.mp4.part", 30); Put("Unknown.mp4.part", 9);
        Put("Pieces.mp4", 70); Put("Pieces.mp4.part", 20); Put("Pieces.mp4.ytdl", 3); Put("Pieces.mp4.part-Frag7", 4); Put("Pieces.mp4.part-Frag8.part", 2);
        Put("V.mp4", 12); Put("V.temp.mp4", 8); Put("A.mp3", 6);
        var second = Open();
        // The finished track, the beginning of the other one, and the file that only lacked its name.
        Assert(Left() == "A.f140.m4a:50 Done.mp4:30 V.f137.mp4.part:40" && second.Continues, Left());
        Assert(second.Accepts(Says("A.f140.m4a", 50, finished: true)) && second.Accepts(Says("V.f137.mp4", 100)) && second.Mismatch is null);

        // The site has another file under that name now: what was made of it goes, and nothing else does.
        var third = Open();
        Assert(third.Continues && !third.Accepts(Says("V.f137.mp4", 101)) && third.Mismatch == "V.f137.mp4");
        foreach (var name in new[] { "V.mp4", "V.mp3", "V2.mp4", "Other.mp4" }) File.WriteAllText(Path.Combine(output, name), name);
        third.DeleteMismatchAsync(output).GetAwaiter().GetResult();
        Assert(Directory.GetFiles(output).Select(Path.GetFileName).Order().SequenceEqual(["Other.mp4", "V2.mp4"]));
        Assert(!Open(fromScratch: true).Continues && Left() == "");

        // A beginning longer than the file, a changed finished file, and unreadable notes are worth nothing.
        Assert(Open().Accepts(Says("B.mp4", 10)) && Open().Accepts(Says("C.mp4", 10)));
        Put("B.mp4.part", 11); Put("C.mp4", 9);
        Assert(!Open().Continues && Left() == "", Left());
        Assert(Open().Accepts(Says("D.mp4", 10)));
        Put("D.mp4.part", 5); File.WriteAllText(Path.Combine(work, "clipdock.json"), "{half");
        Assert(!Open().Continues && Left() == "");
    }
    finally { if (Directory.Exists(output)) Directory.Delete(output, true); }
});
Check("output verification tolerates missing or malformed paths", () =>
{
    Assert(!DownloadPlan.IsOutputFile(null, videos) && !DownloadPlan.IsOutputFile("", videos));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "clip.mp4"), null) && !DownloadPlan.IsOutputFile(Path.Combine(videos, "clip.mp4"), "  "));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "cl\0ip.mp4"), videos));
    Assert(DownloadPlan.IsOutputFile(Rooted("clip.MP4"), Rooted()));
});
Check("output verification rejects sibling path escapes and non-MP4", () =>
{
    Assert(DownloadPlan.IsOutputFile(Path.Combine(videos, "clip.mp4"), videos));
    Assert(!DownloadPlan.IsOutputFile(Rooted("videos-other", "clip.mp4"), videos));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "..", "secret.mp4"), videos));
    Assert(!DownloadPlan.IsOutputFile(Path.Combine(videos, "app.exe"), videos));
});
Check("DPAPI encrypts data at rest and rejects tampering", () =>
{
    if (!OperatingSystem.IsWindows()) throw new SkipCheckException("DPAPI exists only on Windows.");
    CheckProtection();
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void CheckProtection()
    {
        var bytes = Encoding.UTF8.GetBytes("private-download-history");
        var encrypted = WindowsProtection.Protect(bytes);
        Assert(!encrypted.AsSpan().SequenceEqual(bytes));
        Assert(WindowsProtection.Unprotect(encrypted).AsSpan().SequenceEqual(bytes));
        encrypted[^1] ^= 0x20;
        try { WindowsProtection.Unprotect(encrypted); throw new Exception("Tampered history was decrypted."); }
        catch (System.ComponentModel.Win32Exception) { }
    }
});
Check("engine update replaces executables, licenses and version metadata together", () =>
{
    WithToolPackage((destination, staging, names) =>
    {
        ToolInstaller.PromoteStagedPackage(staging, destination);
        foreach (var name in names) Assert(File.ReadAllText(Path.Combine(destination, name)) == "new");
        Assert(!Directory.EnumerateDirectories(destination, ".backup-*").Any());
    });
});
Check("a locked engine rolls back all earlier moves without losing the old package", () =>
{
    // Only Windows refuses to move a file that another handle has open.
    if (!OperatingSystem.IsWindows()) throw new SkipCheckException("needs Windows file locking.");
    WithToolPackage((destination, staging, names) =>
    {
        using var locked = new FileStream(Path.Combine(destination, AppPaths.Executable("ffprobe")), FileMode.Open, FileAccess.Read, FileShare.Read);
        Throws<IOException>(() => ToolInstaller.PromoteStagedPackage(staging, destination));
        foreach (var name in names) Assert(File.ReadAllText(Path.Combine(destination, name)) == "old");
        foreach (var name in names) Assert(File.ReadAllText(Path.Combine(staging, name)) == "new");
        Assert(!Directory.EnumerateDirectories(destination, ".backup-*").Any());
    });
});
Check("concurrent installers cannot remove each other's staging directories", () =>
{
    WithToolPackage((destination, staging, _) =>
    {
        using var held = ToolInstaller.AcquireInstallLock(destination);
        Throws<IOException>(() => ToolInstaller.InstallAsync(destination).GetAwaiter().GetResult());
        Assert(File.Exists(Path.Combine(staging, AppPaths.Executable("yt-dlp"))));
    });
});
Check("an incomplete engine package leaves the current installation untouched", () =>
{
    WithToolPackage((destination, staging, names) =>
    {
        File.Delete(Path.Combine(staging, "versions.json"));
        Throws<IOException>(() => ToolInstaller.PromoteStagedPackage(staging, destination));
        foreach (var name in names) Assert(File.ReadAllText(Path.Combine(destination, name)) == "old");
    });
});

void WithToolPackage(Action<string, string, string[]> check)
{
    var directory = Path.Combine(Path.GetTempPath(), "ClipDock-check-" + Guid.NewGuid().ToString("N"));
    var staging = Path.Combine(directory, ".staging-test");
    string[] names = [.. new[] { "yt-dlp", "ffmpeg", "ffprobe", "deno" }.Select(AppPaths.Executable), "versions.json", "licenses/NOTICE"];
    try
    {
        foreach (var (path, value) in new[] { (directory, "old"), (staging, "new") })
        {
            Directory.CreateDirectory(Path.Combine(path, "licenses"));
            foreach (var name in names) File.WriteAllText(Path.Combine(path, name), value);
        }
        check(directory, staging, names);
    }
    finally { Directory.Delete(directory, true); }
}


QueueChecks.Run(Check);
LibraryChecks.Run(Check);
EngineChecks.Run(Check);
BrowserOverlayChecks.Run(Check);
ToolInstallerChecks.Run(Check);
SessionChecks.Run(Check);
UpdateChecks.Run(Check);
var platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "this OS";
var result = $"{passed} passed; {failed} failed; {skipped} skipped on {platform} in {clock.Elapsed.TotalSeconds:0.0}s.";
Console.WriteLine(result);
// On GitHub Actions the run page lists failures and skips per OS without opening the log.
if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
    File.AppendAllText(summary, $"### {(failed == 0 ? "✅" : "❌")} App checks on {platform}\n\n{result}\n\n" +
        (notes.Count > 0 ? $"<details{(failed > 0 ? " open" : "")}><summary>Failed and skipped checks</summary>\n\n{string.Join("\n", notes)}\n\n</details>\n\n" : ""));
if (filter is not null && passed + failed + skipped == 0) { Console.Error.WriteLine($"No check matches \"{filter}\"."); return 1; }
return failed == 0 ? 0 : 1;
