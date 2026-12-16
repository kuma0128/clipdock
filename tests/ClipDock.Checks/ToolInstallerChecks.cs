using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipDock.Core;
using static CheckAssert;

internal static class ToolInstallerChecks
{
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    public static void Run(Action<string, Action> check)
    {
        // The fixture serves the Windows engine set (EXE and ZIP assets); macOS fetches a different set.
        void Async(string name, Func<Task> action) => check(name, () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipCheckException("the fixture serves the Windows engine set.");
            action().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        });

        Async("engine update verifies every local file and skips all downloads and file rewrites when current", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.Count == 3);
            Assert(ToolInstaller.IsReady(fixture.Destination));
            foreach (var path in Directory.EnumerateFiles(fixture.Destination, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            var before = fixture.Snapshot();
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.Requests.Count == 3 && fixture.Requests.All(url => url.Host == "api.github.com"));
            fixture.AssertSnapshot(before);
            Assert(fixture.Messages.Last().Contains("最新版") && fixture.Messages.Last().Contains("再ダウンロードは不要"));
            Assert(!Directory.EnumerateDirectories(fixture.Destination, ".staging-*").Any());
        });

        Async("a corrupt extracted executable repairs only its archive and retains other components and licenses", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var before = fixture.Snapshot();
            await File.WriteAllTextAsync(Path.Combine(fixture.Destination, "ffprobe.exe"), "corrupt");
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.SequenceEqual(["ffmpeg-master-latest-win64-gpl.zip"]));
            Assert(fixture.Requests.Count == 4, "unchanged components and licenses must not be downloaded");
            fixture.AssertContents(before);
        });

        Async("missing executables and missing or corrupt licenses trigger repair of their component only", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var before = fixture.Snapshot();
            foreach (var (path, asset, corrupt) in new[]
            {
                ("deno.exe", "deno-x86_64-pc-windows-msvc.zip", false),
                ("licenses/yt-dlp-yt-dlp/LICENSE", "yt-dlp.exe", false),
                ("licenses/yt-dlp-yt-dlp/THIRD_PARTY_LICENSES.txt", "yt-dlp.exe", true)
            })
            {
                if (corrupt) await File.WriteAllTextAsync(Path.Combine(fixture.Destination, path), "corrupt");
                else File.Delete(Path.Combine(fixture.Destination, path));
                fixture.Reset();
                await fixture.InstallAsync();
                Assert(fixture.AssetRequests.SequenceEqual([asset]));
                fixture.AssertContents(before);
            }
        });

        Async("a changed release digest replaces its component even when the release tag and URL are unchanged", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var oldFfmpeg = await File.ReadAllBytesAsync(Path.Combine(fixture.Destination, "ffmpeg.exe"));
            fixture.Releases["yt-dlp/yt-dlp"].Update("second");
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.SequenceEqual(["yt-dlp.exe"]));
            Assert((await File.ReadAllTextAsync(Path.Combine(fixture.Destination, "yt-dlp.exe"))).Contains("second"));
            var unchangedFfmpeg = await File.ReadAllBytesAsync(Path.Combine(fixture.Destination, "ffmpeg.exe"));
            Assert(oldFfmpeg.SequenceEqual(unchangedFfmpeg));
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.Count == 0);
        });

        Async("the daily FFmpeg build is fetched once in 30 days, and at once when the installed one is damaged", async () =>
        {
            using var fixture = new Fixture();
            string Ffmpeg() => File.ReadAllText(Path.Combine(fixture.Destination, "ffmpeg.exe"));
            async Task<List<string>> InstallAfterAsync(double days)
            {
                fixture.Reset();
                await fixture.InstallAsync(days);
                return fixture.AssetRequests;
            }
            await fixture.InstallAsync();
            fixture.Releases["yt-dlp/FFmpeg-Builds"].Update("second");
            Assert((await InstallAfterAsync(1)).Count == 0 && Ffmpeg().Contains("first"));
            // An update of another component does not restart the 30 days.
            fixture.Releases["yt-dlp/yt-dlp"].Update("second");
            Assert((await InstallAfterAsync(20)).SequenceEqual(["yt-dlp.exe"]) && Ffmpeg().Contains("first"));
            Assert((await InstallAfterAsync(31)).SequenceEqual(["ffmpeg-master-latest-win64-gpl.zip"]) && Ffmpeg().Contains("second"));
            fixture.Releases["yt-dlp/FFmpeg-Builds"].Update("third");
            File.WriteAllText(Path.Combine(fixture.Destination, "ffprobe.exe"), "damaged");
            Assert((await InstallAfterAsync(32)).SequenceEqual(["ffmpeg-master-latest-win64-gpl.zip"]) && Ffmpeg().Contains("third"));
            // A clock that was wrong at the last install must not keep an old build for good.
            fixture.Releases["yt-dlp/FFmpeg-Builds"].Update("fourth");
            Assert((await InstallAfterAsync(0)).Count == 1 && Ffmpeg().Contains("fourth"));
        });

        Async("a broken line continues where it stopped, and the next attempt keeps what is already there", async () =>
        {
            using var fixture = new Fixture();
            const string ffmpeg = "ffmpeg-master-latest-win64-gpl.zip";
            // The connection drops twice halfway, then works.
            fixture.Cuts[ffmpeg] = new([20, 15]);
            await fixture.InstallAsync();
            Assert(ToolInstaller.IsReady(fixture.Destination) && fixture.Ranges.SequenceEqual([(ffmpeg, 20L), (ffmpeg, 35L)]), string.Join(", ", fixture.Ranges));
            Assert(!Directory.Exists(Path.Combine(fixture.Destination, ".downloads")));

            // It drops for good: the install fails, and only the rest of that file is fetched next time.
            foreach (var release in fixture.Releases.Values) release.Update("second");
            fixture.Cuts[ffmpeg] = new([30, 0, 0, 0, 0, 0]);
            fixture.Reset();
            await ThrowsAsync<IOException>(() => fixture.InstallAsync(31));
            // yt-dlp and Deno are in place all the same; FFmpeg, which works as it is, stays until the new one is complete.
            string Installed(string name) => File.ReadAllText(Path.Combine(fixture.Destination, name));
            Assert(Installed("yt-dlp.exe").Contains("second") && Installed("deno.exe").Contains("second") && Installed("ffmpeg.exe").Contains("first"));
            fixture.Cuts.Clear();
            fixture.Reset();
            await fixture.InstallAsync(31);
            Assert(fixture.AssetRequests.SequenceEqual([ffmpeg]) && fixture.Ranges.SequenceEqual([(ffmpeg, 30L)]), string.Join(", ", fixture.Ranges));
            Assert(File.ReadAllText(Path.Combine(fixture.Destination, "ffmpeg.exe")).Contains("second") && !Directory.Exists(Path.Combine(fixture.Destination, ".downloads")));
        });

        Async("a line that refuses to continue a file, or starts it over and over, does not hold the install up for good", async () =>
        {
            using var fixture = new Fixture { RefuseRanges = HttpStatusCode.Forbidden };
            fixture.Cuts["ffmpeg-master-latest-win64-gpl.zip"] = new([20]);
            await fixture.InstallAsync();
            Assert(ToolInstaller.IsReady(fixture.Destination));

            using var endless = new Fixture { RefuseRanges = HttpStatusCode.OK };
            endless.Cuts["ffmpeg-master-latest-win64-gpl.zip"] = new(Enumerable.Repeat(20, 100));
            await ThrowsAsync<IOException>(() => endless.InstallAsync());
            Assert(endless.AssetRequests.Count(name => name.StartsWith("ffmpeg")) <= 6, $"{endless.AssetRequests.Count} requests");
        });

        Async("an engine without a working FFmpeg is only put in place complete", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            foreach (var release in fixture.Releases.Values) release.Update("second");
            File.WriteAllText(Path.Combine(fixture.Destination, "ffmpeg.exe"), "damaged");
            fixture.Cuts["ffmpeg-master-latest-win64-gpl.zip"] = new([30, 0, 0, 0, 0, 0]);
            await ThrowsAsync<IOException>(() => fixture.InstallAsync());
            Assert(File.ReadAllText(Path.Combine(fixture.Destination, "yt-dlp.exe")).Contains("first"));
        });

        Async("a refusal that is not about continuing costs nothing of what is there", async () =>
        {
            using var fixture = new Fixture { RefuseRanges = HttpStatusCode.TooManyRequests };
            var content = fixture.Releases["denoland/deno"].Content;
            var partial = Path.Combine(fixture.Destination, ".downloads", Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
            Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
            File.WriteAllBytes(partial, content[..40]);
            await ThrowsAsync<HttpRequestException>(() => fixture.InstallAsync());
            Assert(new FileInfo(partial).Length == 40);
        });

        Async("trouble with one source does not keep the other components from being updated", async () =>
        {
            foreach (var broken in new[] { "denoland/deno", "yt-dlp/FFmpeg-Builds" })
                foreach (var cause in new Action<Fixture>[]
                {
                    fixture => fixture.OnRequest = url => { if (url.AbsolutePath.Contains(broken) && url.Host == "api.github.com") throw new HttpRequestException("gone"); },
                    fixture => fixture.OnRequest = url => { if (url.AbsolutePath.Contains(broken) && url.Host != "api.github.com") throw new HttpRequestException("gone"); },
                    fixture => fixture.Releases[broken].MissingDigest = true
                })
                {
                    using var fixture = new Fixture();
                    await fixture.InstallAsync();
                    string Installed(string name) => File.ReadAllText(Path.Combine(fixture.Destination, name));
                    var old = broken == "denoland/deno" ? "deno.exe" : "ffmpeg.exe"; var other = broken == "denoland/deno" ? "ffmpeg.exe" : "deno.exe";
                    foreach (var release in fixture.Releases.Values) release.Update("second");
                    cause(fixture);
                    try { await fixture.InstallAsync(31); throw new Exception("the trouble was not reported"); } catch (Exception ex) when (ex is IOException or HttpRequestException) { }
                    Assert(ToolInstaller.IsReady(fixture.Destination) && Installed("yt-dlp.exe").Contains("second") && Installed(other).Contains("second") && Installed(old).Contains("first"), broken);
                    fixture.OnRequest = null; fixture.Releases[broken].MissingDigest = false;
                    await fixture.InstallAsync(31);
                    Assert(Installed(old).Contains("second"));
                }
        });

        Async("a partial download that does not match is discarded, not built upon", async () =>
        {
            using var fixture = new Fixture();
            var content = fixture.Releases["denoland/deno"].Content;
            var partial = Path.Combine(fixture.Destination, ".downloads", Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
            Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
            File.WriteAllText(partial, "something else");
            await ThrowsAsync<IOException>(() => fixture.InstallAsync());
            Assert(!File.Exists(partial));
            await fixture.InstallAsync();
            Assert(ToolInstaller.IsReady(fixture.Destination));
        });

        Async("an engine swap cut off by a power loss is undone, even offline, and leaves nothing behind", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var before = fixture.Snapshot();
            var backup = Path.Combine(fixture.Destination, ".backup-0123");
            Directory.CreateDirectory(backup);
            foreach (var name in new[] { "yt-dlp.exe", "ffmpeg.exe", "versions.json" }) File.Move(Path.Combine(fixture.Destination, name), Path.Combine(backup, name));
            Assert(!ToolInstaller.IsReady(fixture.Destination));
            fixture.OnRequest = _ => throw new HttpRequestException("offline");
            await ThrowsAsync<HttpRequestException>(() => fixture.InstallAsync());
            Assert(ToolInstaller.IsReady(fixture.Destination), "saving works again without a connection");
            fixture.OnRequest = null;
            File.WriteAllText(Path.Combine(backup, "deno.exe"), "left over");
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.Count == 0 && !Directory.Exists(backup));
            fixture.AssertContents(before);
        });

        Async("legacy version labels without verified file hashes require one repair before reuse", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var manifestPath = Path.Combine(fixture.Destination, "versions.json");
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsArray();
            foreach (var entry in manifest) entry!.AsObject().Remove("files");
            await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.Count == 3);
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.Count == 0);
        });

        Async("a bad downloaded digest leaves the installed set untouched and cleans staging", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var before = fixture.Snapshot();
            var release = fixture.Releases["denoland/deno"];
            release.Update("new");
            release.ServedContent = Encoding.UTF8.GetBytes("corrupt download");
            fixture.Reset();
            await ThrowsAsync<IOException>(() => fixture.InstallAsync());
            Assert(fixture.AssetRequests.SequenceEqual(["deno-x86_64-pc-windows-msvc.zip"]));
            fixture.AssertSnapshot(before);
            Assert(!Directory.EnumerateDirectories(fixture.Destination, ".staging-*").Any());
            Assert(!Directory.EnumerateDirectories(fixture.Destination, ".backup-*").Any());
        });

        Async("missing upstream digest cannot authorize a cached version or modify installed files", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var before = fixture.Snapshot();
            fixture.Releases["yt-dlp/FFmpeg-Builds"].MissingDigest = true;
            fixture.Reset();
            await ThrowsAsync<IOException>(() => fixture.InstallAsync());
            Assert(fixture.AssetRequests.Count == 0);
            fixture.AssertSnapshot(before);
        });

        Async("cached file paths cannot copy files outside their component during an update", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var sentinel = Path.Combine(fixture.Root, "outside.txt");
            await File.WriteAllTextAsync(sentinel, "outside");
            var manifestPath = Path.Combine(fixture.Destination, "versions.json");
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsArray();
            manifest[0]!["files"]!["../outside.txt"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("outside")));
            await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
            fixture.Reset();
            await fixture.InstallAsync();
            Assert(fixture.AssetRequests.SequenceEqual(["yt-dlp.exe"]));
            Assert(await File.ReadAllTextAsync(sentinel) == "outside");
            Assert(!File.Exists(Path.Combine(fixture.Destination, "outside.txt")));
        });

        Async("unchanged components are verified again after copying before the staged set is promoted", async () =>
        {
            using var fixture = new Fixture();
            await fixture.InstallAsync();
            var oldManifest = await File.ReadAllTextAsync(Path.Combine(fixture.Destination, "versions.json"));
            var oldYtDlp = await File.ReadAllTextAsync(Path.Combine(fixture.Destination, "yt-dlp.exe"));
            fixture.Releases["yt-dlp/yt-dlp"].Update("new");
            fixture.OnRequest = url =>
            {
                if (url.Host == "downloads.example" && url.AbsolutePath.EndsWith("yt-dlp.exe"))
                    File.WriteAllText(Path.Combine(fixture.Destination, "ffmpeg.exe"), "changed during update");
            };
            await ThrowsAsync<IOException>(() => fixture.InstallAsync());
            Assert(await File.ReadAllTextAsync(Path.Combine(fixture.Destination, "versions.json")) == oldManifest);
            Assert(await File.ReadAllTextAsync(Path.Combine(fixture.Destination, "yt-dlp.exe")) == oldYtDlp);
            Assert(!Directory.EnumerateDirectories(fixture.Destination, ".staging-*").Any());
        });
    }

    private sealed class Release(string repository, string asset, params string[] executables)
    {
        public string Repository { get; } = repository;
        public string Asset { get; } = asset;
        public string Tag => "v1";
        public string Url => $"https://downloads.example/{Repository}/{Asset}";
        public byte[] Content { get; private set; } = [];
        public byte[]? ServedContent { get; set; }
        public bool MissingDigest { get; set; }
        public void Update(string revision)
        {
            if (!Asset.EndsWith(".zip")) { Content = Encoding.UTF8.GetBytes("executable " + revision); return; }
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                foreach (var name in executables) Write("package/bin/" + name, name + " " + revision);
                if (Repository == "yt-dlp/FFmpeg-Builds") Write("package/LICENSE.txt", "license " + revision);
                void Write(string path, string text)
                {
                    var entry = zip.CreateEntry(path);
                    using var output = new StreamWriter(entry.Open());
                    output.Write(text);
                }
            }
            Content = bytes.ToArray();
        }
    }

    // Delivers what it has, then fails as a dropped connection does.
    private sealed class BrokenStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) : throw new IOException("The connection was closed.");
    }

    private sealed class Fixture : IDisposable, IProgress<string>
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ClipDock-installer-check-" + Guid.NewGuid().ToString("N"));
        public string Destination => Path.Combine(Root, "tools");
        public Dictionary<string, Release> Releases { get; }
        public List<Uri> Requests { get; } = [];
        public List<string> Messages { get; } = [];
        public List<string> AssetRequests => Requests.Where(url => url.Host == "downloads.example").Select(url => Path.GetFileName(url.AbsolutePath)).ToList();
        public Action<Uri>? OnRequest { get; set; }
        private readonly HttpClient client;
        // How many bytes of an asset arrive before the connection breaks, one entry per request.
        public Dictionary<string, Queue<int>> Cuts { get; } = [];
        public List<(string Asset, long From)> Ranges { get; } = [];
        // TooManyRequests: for Deno only, whole or not. Forbidden: a proxy that blocks them. OK: a server that ignores them and sends the whole file.
        public HttpStatusCode? RefuseRanges { get; init; }
        public Fixture()
        {
            ToolInstaller.Pause = TimeSpan.FromMilliseconds(1);
            Releases = new[]
            {
                new Release("yt-dlp/yt-dlp", "yt-dlp.exe", "yt-dlp.exe"),
                new Release("yt-dlp/FFmpeg-Builds", "ffmpeg-master-latest-win64-gpl.zip", "ffmpeg.exe", "ffprobe.exe"),
                new Release("denoland/deno", "deno-x86_64-pc-windows-msvc.zip", "deno.exe")
            }.ToDictionary(release => release.Repository);
            foreach (var release in Releases.Values) release.Update("first");
            client = new HttpClient(new Handler(this));
        }
        // One day for the whole check unless it moves on, so unchanged files are compared byte for byte, versions.json included.
        public DateTimeOffset Today { get; } = DateTimeOffset.UtcNow;
        public Task InstallAsync(double daysLater = 0) => ToolInstaller.InstallWithClientAsync(Destination, client, this, clock: Today.AddDays(daysLater));
        public void Reset() { Requests.Clear(); Messages.Clear(); Ranges.Clear(); }
        public void Report(string value) => Messages.Add(value);
        public Dictionary<string, (string Hash, DateTime Written)> Snapshot() => Directory.EnumerateFiles(Destination, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Destination, path), path => (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), File.GetLastWriteTimeUtc(path)));
        public void AssertSnapshot(Dictionary<string, (string Hash, DateTime Written)> before)
        {
            var after = Snapshot();
            Assert(before.Count == after.Count);
            foreach (var (path, value) in before) Assert(after.TryGetValue(path, out var actual) && actual == value, "Unexpected write: " + path);
        }
        public void AssertContents(Dictionary<string, (string Hash, DateTime Written)> before)
        {
            var after = Snapshot();
            Assert(before.Count == after.Count);
            foreach (var (path, value) in before) Assert(after.TryGetValue(path, out var actual) && actual.Hash == value.Hash, "Unexpected content: " + path);
        }
        public void Dispose()
        {
            client.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = request.RequestUri!;
                fixture.Requests.Add(url);
                fixture.OnRequest?.Invoke(url);
                HttpContent content;
                if (url.Host == "api.github.com")
                {
                    var repository = url.AbsolutePath["/repos/".Length..^"/releases/latest".Length];
                    var release = fixture.Releases[repository];
                    content = new StringContent(JsonSerializer.Serialize(new
                    {
                        tag_name = release.Tag,
                        assets = new[] { new { name = release.Asset, browser_download_url = release.Url,
                            digest = release.MissingDigest ? null : "sha256:" + Convert.ToHexString(SHA256.HashData(release.Content)) } }
                    }), Encoding.UTF8, "application/json");
                }
                else if (url.Host == "downloads.example")
                {
                    var release = fixture.Releases.Values.Single(release => release.Url == url.AbsoluteUri);
                    var bytes = release.ServedContent ?? release.Content;
                    var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
                    if (request.Headers.Range is not null) fixture.Ranges.Add((release.Asset, from));
                    if (fixture.RefuseRanges == HttpStatusCode.TooManyRequests && release.Asset.StartsWith("deno")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                    if (from > 0 && fixture.RefuseRanges == HttpStatusCode.Forbidden) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                    if (fixture.RefuseRanges == HttpStatusCode.OK) from = 0;
                    if (from > 0 && from >= bytes.Length) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                    var rest = bytes[from..];
                    content = fixture.Cuts.GetValueOrDefault(release.Asset)?.TryDequeue(out var arrives) == true
                        ? new StreamContent(new BrokenStream(rest[..arrives])) : new ByteArrayContent(rest);
                    if (from > 0)
                    {
                        content.Headers.ContentRange = new(from, bytes.Length - 1, bytes.Length);
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
                    }
                }
                else if (url.Host == "raw.githubusercontent.com") content = new StringContent("License " + url.AbsolutePath);
                else throw new InvalidOperationException("Unexpected network request: " + url);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }
    }
}
