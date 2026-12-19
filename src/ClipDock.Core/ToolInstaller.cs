using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

[assembly: InternalsVisibleTo("ClipDock.Checks")]
// The app's own engine check (--engine-check) supplies its HTTP client.
[assembly: InternalsVisibleTo("ClipDock")]

namespace ClipDock.Core;

public static class ToolInstaller
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(15) };
    private static readonly string[] Executables = [.. new[] { "yt-dlp", "ffmpeg", "ffprobe", "deno" }.Select(AppPaths.Executable)];
    private static readonly Component[] Components = OperatingSystem.IsMacOS() ? MacComponents() :
    [
        new("yt-dlp/yt-dlp", "yt-dlp.exe", ["yt-dlp.exe"], ["LICENSE", "THIRD_PARTY_LICENSES.txt"]),
        new("yt-dlp/FFmpeg-Builds", "ffmpeg-master-latest-win64-gpl.zip", ["ffmpeg.exe", "ffprobe.exe"], [], KeepFor: TimeSpan.FromDays(30)),
        new("denoland/deno", "deno-x86_64-pc-windows-msvc.zip", ["deno.exe"], ["LICENSE.md"])
    ];
    // Folder: the license folder name when one repository supplies more than one component.
    // ReleaseLicenses: license files are assets of the same release instead of files in the tagged source tree.
    // KeepFor: how long an intact copy is kept although the release has a newer build. The FFmpeg release is rebuilt every
    // day (about 200 MB) without anything a save needs; yt-dlp, which follows changes of the sites, is always the latest.
    private sealed record Component(string Repository, string Asset, string[] Names, string[] Licenses, string? Folder = null, bool ReleaseLicenses = false,
        TimeSpan? KeepFor = null)
    {
        public bool Keeps(InstalledComponent installed, DateTimeOffset now) =>
            KeepFor is { } time && installed.InstalledAt is { } since && since <= now && now - since < time;
        public string LicenseFolder => "licenses/" + (Folder ?? Repository.Replace('/', '-'));
        public string LicenseUrl(string tag, string file) => ReleaseLicenses
            ? $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{file}"
            : $"https://raw.githubusercontent.com/{Repository}/{Uri.EscapeDataString(tag)}/{file}";
    }

    // yt-dlp/FFmpeg-Builds has no macOS builds; eugeneware/ffmpeg-static republishes the static GPL builds
    // per architecture as plain release assets with GitHub digests. Rosetta processes get the x64 set.
    private static Component[] MacComponents()
    {
        var arm = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        var arch = arm ? "arm64" : "x64";
        string[] ffmpegLicenses = [$"darwin-{arch}.LICENSE"];
        return
        [
            new("yt-dlp/yt-dlp", "yt-dlp_macos", ["yt-dlp"], ["LICENSE", "THIRD_PARTY_LICENSES.txt"]),
            new("eugeneware/ffmpeg-static", $"ffmpeg-darwin-{arch}", ["ffmpeg"], ffmpegLicenses, "eugeneware-ffmpeg-static-ffmpeg", true),
            new("eugeneware/ffmpeg-static", $"ffprobe-darwin-{arch}", ["ffprobe"], ffmpegLicenses, "eugeneware-ffmpeg-static-ffprobe", true),
            new("denoland/deno", $"deno-{(arm ? "aarch64" : "x86_64")}-apple-darwin.zip", ["deno"], ["LICENSE.md"])
        ];
    }
    private sealed record InstalledComponent(string Repository, string Tag, string Asset, string Url, string Sha256,
        Dictionary<string, string>? Files = null, DateTimeOffset? InstalledAt = null);
    static ToolInstaller() => Client.DefaultRequestHeaders.UserAgent.ParseAdd($"ClipDock/{typeof(ToolInstaller).Assembly.GetName().Version!.ToString(3)}");

    public static bool IsReady(string path) => Executables.All(name => File.Exists(Path.Combine(path, name)));
    public static string FindTools() => IsReady(AppPaths.Tools) ? AppPaths.Tools : Path.Combine(AppContext.BaseDirectory, "tools");

    public static Task InstallAsync(string destination, IProgress<string>? progress = null, CancellationToken ct = default)
        => InstallWithClientAsync(destination, Client, progress, ct);

    internal static async Task InstallWithClientAsync(string destination, HttpClient client, IProgress<string>? progress = null, CancellationToken ct = default, DateTimeOffset? clock = null)
    {
        var now = clock ?? DateTimeOffset.UtcNow;
        ct.ThrowIfCancellationRequested();
        destination = Path.GetFullPath(destination);
        Directory.CreateDirectory(destination);
        // This also protects staging cleanup from another installer process.
        using var installLock = AcquireInstallLock(destination);
        // A crash or power loss mid-install leaves hundreds of MB behind; nothing else uses these folders.
        foreach (var stale in Directory.EnumerateDirectories(destination, ".staging-*"))
            TryDelete(stale);
        RecoverBackup(destination);
        var installed = ReadInstalled(destination);
        // What is in place and intact, by component; null for one that is missing or damaged.
        var current = new List<InstalledComponent?>();
        foreach (var component in Components)
        {
            var previous = installed.Where(v => v.Repository == component.Repository && v.Asset == component.Asset).ToArray();
            current.Add(previous.Length == 1 && await VerifyInstalledAsync(destination, component, previous[0].Files, ct) ? previous[0] : null);
        }
        var working = current.All(component => component is not null);
        // The components come from different places. Trouble with one of them must not keep the others, above all yt-dlp, from
        // being updated; it is reported at the end, so that the next check comes soon.
        Exception? trouble = null;
        var plans = new List<(Component Component, InstalledComponent Release, bool Reuse)>();
        foreach (var (component, index) in Components.Select((component, index) => (component, index)))
        {
            progress?.Report(ClipDock.Core.Localization.Format($"{component.Repository} の配布情報を取得しています…"));
            InstalledComponent release;
            try { release = await ReadReleaseAsync(component, client, ct); }
            catch (Exception ex) when (working && IsTrouble(ex)) { trouble ??= ex; plans.Add((component, current[index]!, true)); continue; }
            var reusable = current[index] is { } previous && previous.Tag == release.Tag &&
                (release.Sha256.Equals(previous.Sha256, StringComparison.OrdinalIgnoreCase) || component.Keeps(previous, now));
            if (reusable)
            {
                release = current[index]!;
                progress?.Report(ClipDock.Core.Localization.Format($"{component.Asset} は最新版です。"));
            }
            plans.Add((component, release, reusable));
        }
        ct.ThrowIfCancellationRequested();
        var downloads = Path.Combine(destination, DownloadFolder);
        if (Directory.Exists(downloads))
            foreach (var file in Directory.EnumerateFiles(downloads).Where(file => !plans.Any(plan => !plan.Reuse && Path.GetFileName(file) == DownloadName(plan.Release))))
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (plans.All(plan => plan.Reuse))
        {
            if (trouble is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(trouble).Throw();
            CleanUp();
            progress?.Report(ClipDock.Core.Localization.Text("ダウンロードエンジンは最新版です。再ダウンロードは不要です。"));
            return;
        }

        // A working engine is updated one component at a time, the 200 MB of FFmpeg last: a slow line, or a save that cannot
        // wait, does not leave the old yt-dlp for another time. One that does not work yet is put in place all at once.
        if (working)
        {
            foreach (var index in Enumerable.Range(0, plans.Count).Where(index => !plans[index].Reuse).OrderBy(index => plans[index].Component.KeepFor is not null).ToArray())
                try
                {
                    var placed = await ReplaceAsync([.. plans.Select((plan, other) => other == index ? plan : (plan.Component, current[other]!, true))]);
                    current[index] = placed[index];
                }
                catch (Exception ex) when (IsTrouble(ex)) { trouble ??= ex; }
            if (trouble is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(trouble).Throw();
        }
        else await ReplaceAsync(plans);
        CleanUp();
        progress?.Report(ClipDock.Core.Localization.Text("ダウンロードエンジンの準備ができました。"));

        // Not a request to stop, which ends everything.
        bool IsTrouble(Exception ex) => !ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException;

        async Task<List<InstalledComponent>> ReplaceAsync(List<(Component Component, InstalledComponent Release, bool Reuse)> parts)
        {
            var staging = Path.Combine(destination, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var versions = new List<InstalledComponent>();
                foreach (var (component, release, reuse) in parts)
                    versions.Add(reuse
                        ? await CopyInstalledAsync(destination, staging, release, ct)
                        : await DownloadComponentAsync(downloads, staging, component, release, client, progress, ct) with { InstalledAt = now });
                await File.WriteAllTextAsync(Path.Combine(staging, "versions.json"), JsonSerializer.Serialize(versions, Json.Options), ct);
                ct.ThrowIfCancellationRequested();
                PromoteStagedPackage(staging, destination);
                return versions;
            }
            finally { TryDelete(staging); }
        }

        // With a complete engine in place, finished downloads and what an interrupted swap left are only taking space.
        void CleanUp()
        {
            TryDelete(downloads);
            foreach (var backup in Directory.EnumerateDirectories(destination, ".backup-*")) TryDelete(backup);
        }
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // The power went out, or a file was locked, between moving the old engine out and the new one in: what is missing comes
    // back from the old one, so saving works again even offline. Components that do not match are fetched as usual. The
    // newest backup first, so that one set is taken whole before anything of an older one.
    private static void RecoverBackup(string destination)
    {
        foreach (var backup in Directory.EnumerateDirectories(destination, ".backup-*").OrderByDescending(Directory.GetCreationTimeUtc))
        {
            if (IsReady(destination)) return;
            foreach (var source in Directory.EnumerateFileSystemEntries(backup))
            {
                var target = Path.Combine(destination, Path.GetFileName(source));
                if (File.Exists(target) || Directory.Exists(target)) continue;
                try { if (Directory.Exists(source)) Directory.Move(source, target); else File.Move(source, target); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // Downloads are kept by their checksum until the whole engine is installed: a slow or broken line continues where it
    // stopped, in this attempt and in the next, instead of starting 200 MB over again.
    private const string DownloadFolder = ".downloads";
    private static string DownloadName(InstalledComponent release) => release.Sha256.ToLowerInvariant();
    // There is no limit on the whole time, only on the time nothing arrives. Set shorter by the checks.
    internal static TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(60);
    internal static TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(2);

    private static async Task<string> DownloadArchiveAsync(string folder, Component component, InstalledComponent release, HttpClient client,
        IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, DownloadName(release));
        long Length() => File.Exists(file) ? new FileInfo(file).Length : 0;
        long furthest = Length();
        var whole = false;
        for (var failures = 0; ;)
        {
            var before = Length();
            try { await ReceiveAsync(whole ? 0 : before); break; }
            // Something on the way, such as a proxy, refuses to continue a file: ask for all of it. What is there is only
            // replaced once that is answered, as the refusal may be about something else, such as too many requests.
            catch (HttpRequestException ex) when (before > 0 && !whole && ex.StatusCode is >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError) { whole = true; }
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is IOException or OperationCanceledException ||
                ex is HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError }))
            {
                // Only getting further than ever before counts: a server that always starts over would go on for ever.
                failures = Length() > furthest ? 1 : failures + 1;
                furthest = Math.Max(furthest, Length());
                if (failures >= 5) throw;
                await Task.Delay(Pause * failures, ct);
            }
        }
        if (release.Sha256.Equals(await HashFileAsync(file, ct), StringComparison.OrdinalIgnoreCase)) return file;
        File.Delete(file);
        throw new IOException(ClipDock.Core.Localization.Format($"{component.Asset} の整合性確認に失敗しました。再実行してください。"));

        async Task ReceiveAsync(long have)
        {
            using var stall = StallLimit(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, release.Url);
            if (have > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            // Nothing follows what is there: it is complete, or not this file, which the checksum tells.
            if (have > 0 && response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable) return;
            response.EnsureSuccessStatusCode();
            var continues = response.StatusCode == System.Net.HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == have;
            await using var input = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var output = new FileStream(file, continues ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[128 * 1024];
            var received = continues ? have : 0;
            long reported = -1;
            while (true)
            {
                stall.CancelAfter(Stall);
                var count = await input.ReadAsync(buffer, stall.Token);
                if (count == 0) return;
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
                received += count;
                var mb = received / 1024 / 1024;
                if (mb != reported) { progress?.Report(ClipDock.Core.Localization.Format($"{component.Asset} を取得中 · {mb} MB")); reported = mb; }
            }
        }
    }

    private static List<InstalledComponent> ReadInstalled(string destination)
    {
        try { return JsonSerializer.Deserialize<List<InstalledComponent>>(File.ReadAllText(Path.Combine(destination, "versions.json")), Json.Options)?.Where(v => v is not null).ToList() ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static async Task<InstalledComponent> ReadReleaseAsync(Component component, HttpClient client, CancellationToken ct)
    {
        using var release = await GetReleaseAsync(component.Repository, client, ct);
        var asset = release.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array
            ? assets.EnumerateArray().FirstOrDefault(a => a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == component.Asset)
            : default;
        if (asset.ValueKind != JsonValueKind.Object)
            throw new IOException(ClipDock.Core.Localization.Format($"{component.Repository} の最新リリースに {component.Asset} が見つかりません。時間をおいて再実行してください。"));
        string? Text(string key) => asset.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var url = Text("browser_download_url");
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var location) || location.Scheme != Uri.UriSchemeHttps)
            throw new IOException(ClipDock.Core.Localization.Format($"{component.Asset} の取得先が正しくありません。"));
        var digest = Text("digest");
        if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !IsSha256(digest[7..]))
            throw new IOException(ClipDock.Core.Localization.Format($"{component.Asset} のSHA-256情報がありません。未検証のファイルはインストールしません。"));
        if (!release.RootElement.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(tag.GetString()))
            throw new IOException(ClipDock.Core.Localization.Format($"{component.Repository} のリリース識別情報がありません。"));
        return new(component.Repository, tag.GetString()!, component.Asset, url, digest[7..]);
    }

    private static bool IsSha256(string? hash) => hash?.Length == 64 && hash.All(char.IsAsciiHexDigit);

    private static bool HasExpectedFiles(Component component, Dictionary<string, string>? files)
    {
        if (files is null || !component.Names.All(files.ContainsKey) ||
            !component.Licenses.All(name => files.ContainsKey(component.LicenseFolder + "/" + name)) ||
            !files.Keys.Any(path => path.StartsWith(component.LicenseFolder + "/", StringComparison.Ordinal))) return false;
        foreach (var (path, hash) in files)
        {
            if (!IsSha256(hash)) return false;
            if (component.Names.Contains(path)) continue;
            if (!path.StartsWith(component.LicenseFolder + "/", StringComparison.Ordinal)) return false;
            var name = path[(component.LicenseFolder.Length + 1)..];
            if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/')) return false;
        }
        return true;
    }

    private static async Task<bool> VerifyInstalledAsync(string destination, Component component, Dictionary<string, string>? files, CancellationToken ct)
    {
        if (!HasExpectedFiles(component, files)) return false;
        try
        {
            foreach (var (path, hash) in files!)
                if (!hash.Equals(await HashFileAsync(Path.Combine(destination, path), ct), StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private static async Task<InstalledComponent> CopyInstalledAsync(string destination, string staging, InstalledComponent release, CancellationToken ct)
    {
        foreach (var (path, hash) in release.Files!)
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(staging, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(destination, path), target);
            if (!hash.Equals(await HashFileAsync(target, ct), StringComparison.OrdinalIgnoreCase))
                throw new IOException(ClipDock.Core.Localization.Text("更新中にエンジンが変更されました。再実行してください。"));
        }
        return release;
    }

    private static async Task<InstalledComponent> DownloadComponentAsync(string downloads, string staging, Component component, InstalledComponent release,
        HttpClient client, IProgress<string>? progress, CancellationToken ct)
    {
        var archive = await DownloadArchiveAsync(downloads, component, release, client, progress, ct);
        var folder = Path.Combine(staging, component.LicenseFolder);
        Directory.CreateDirectory(folder);
        if (component.Asset.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var name in component.Names)
            {
                var entry = zip.Entries.Single(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                entry.ExtractToFile(Path.Combine(staging, name));
            }
            foreach (var entry in zip.Entries.Where(e => e.Name.Contains("license", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("copying", StringComparison.OrdinalIgnoreCase)))
                if (entry.Name.Length > 0) entry.ExtractToFile(Path.Combine(folder, Path.GetFileName(entry.Name)), true);
        }
        // A release asset that is the executable itself is stored under the engine's own file name.
        else if (component.Names is [var executable])
            File.Copy(archive, Path.Combine(staging, executable));
        if (!OperatingSystem.IsWindows())
            foreach (var name in component.Names)
                File.SetUnixFileMode(Path.Combine(staging, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        foreach (var licenseFile in component.Licenses)
        {
            using var stall = StallLimit(ct);
            var text = await client.GetStringAsync(component.LicenseUrl(release.Tag, licenseFile), stall.Token);
            await File.WriteAllTextAsync(Path.Combine(folder, licenseFile), text, ct);
        }
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in component.Names.Concat(Directory.EnumerateFiles(folder).Select(path => component.LicenseFolder + "/" + Path.GetFileName(path))))
            files.Add(path, await HashFileAsync(Path.Combine(staging, path), ct));
        if (!HasExpectedFiles(component, files)) throw new IOException(ClipDock.Core.Localization.Format($"{component.Asset} のライセンス情報が不足しています。"));
        return release with { Files = files };
    }

    internal static FileStream AcquireInstallLock(string destination)
    {
        try { return new FileStream(Path.Combine(destination, ".install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException ex) { throw new IOException(ClipDock.Core.Localization.Text("別のエンジン更新が実行中です。完了してから再実行してください。"), ex); }
    }

    internal static void PromoteStagedPackage(string staging, string destination)
    {
        string[] entries = [.. Executables, "licenses", "versions.json"];
        foreach (var name in entries)
            if (!Exists(Path.Combine(staging, name))) throw new IOException(ClipDock.Core.Localization.Format($"エンジンの配布ファイルが不足しています: {name}"));

        var backup = Path.Combine(destination, ".backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        var saved = new List<string>();
        var installed = new List<string>();
        var cleanupBackup = false;
        try
        {
            // Move every old entry out first. A running executable can block this step;
            // in that case restore the old set before any new executable is exposed.
            foreach (var name in entries)
            {
                if (!Exists(Path.Combine(destination, name))) continue;
                Move(destination, backup, name);
                saved.Add(name);
            }
            foreach (var name in entries)
            {
                Move(staging, destination, name);
                installed.Add(name);
            }
            cleanupBackup = true;
        }
        catch (Exception installError) when (installError is IOException or UnauthorizedAccessException)
        {
            try
            {
                foreach (var name in installed.AsEnumerable().Reverse()) Move(destination, staging, name);
                foreach (var name in saved.AsEnumerable().Reverse()) Move(backup, destination, name);
                cleanupBackup = true;
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            {
                throw new IOException(ClipDock.Core.Localization.Format($"更新と復元に失敗しました。以前のエンジンは {backup} に保持されています。"), new AggregateException(installError, restoreError));
            }
            throw;
        }
        // A failed rollback must retain its backup. A completed rollback leaves it empty.
        finally
        {
            if (cleanupBackup)
                try { Directory.Delete(backup, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
        static void Move(string source, string target, string name)
        {
            var from = Path.Combine(source, name);
            var to = Path.Combine(target, name);
            if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        }
    }

    private static CancellationTokenSource StallLimit(CancellationToken ct)
    {
        var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(Stall);
        return stall;
    }

    private static async Task<JsonDocument> GetReleaseAsync(string repo, HttpClient client, CancellationToken ct)
    {
        using var stall = StallLimit(ct);
        try
        {
            return await client.GetFromJsonAsync<JsonDocument>($"https://api.github.com/repos/{repo}/releases/latest", stall.Token)
                ?? throw new IOException(ClipDock.Core.Localization.Text("配布情報を取得できませんでした。"));
        }
        // Unauthenticated GitHub API calls are limited per IP address (shared offices, VPNs).
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new IOException(ClipDock.Core.Localization.Text("GitHubの利用制限に達しました。1時間ほど待ってから再実行してください。"), ex);
        }
        catch (JsonException ex) { throw new IOException(ClipDock.Core.Localization.Format($"{repo} の配布情報を読み取れませんでした。"), ex); }
    }
}
