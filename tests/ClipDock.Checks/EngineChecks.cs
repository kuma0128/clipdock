using ClipDock.App;
using ClipDock.Core;
using static CheckAssert;

// DownloadEngine against a scripted stand-in for yt-dlp: the output parsing, completion checks, error redaction and
// cancellation run in a second instead of a real download. The real engine is exercised by smoke-downloads.mjs
// (Windows) and scripts/test-mac.sh (macOS).
internal static class EngineChecks
{
    // Behaves according to the last path segment of the URL. It reads the same arguments DownloadPlan passes to yt-dlp.
    private const string StandIn = """
        #!/bin/sh
        out=""; cookies=""; prev=""; url=""
        for arg in "$@"; do
          if [ "$prev" = "--paths" ] && [ -z "$out" ]; then out="$arg"; fi
          if [ "$prev" = "--cookies" ]; then cookies="$arg"; fi
          prev="$arg"; url="$arg"
        done
        case "$url" in
          */ok)
            echo 'CLIPDOCK_TITLE "Stand-in title"'
            echo 'CLIPDOCK_PARTS ["137","140"]'
            echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":50,"total_bytes":100,"speed":1048576,"eta":3,"status":"downloading","filename":"video"}' >&2
            echo '[download] Got error: 50 bytes read, 50 more expected. Retrying (1/8)...'
            echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":100,"total_bytes":100,"status":"finished","filename":"video"}' >&2
            echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":20,"total_bytes":100,"status":"downloading","filename":"audio"}' >&2
            echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":100,"total_bytes":100,"status":"finished","filename":"audio"}' >&2
            file="$out/Stand-in [id]-0000.mp4"; printf video > "$file"
            printf 'CLIPDOCK_FILE "%s"\n' "$file" ;;
          */unreadable)
            printf '%s\n' 'CLIPDOCK_ENTRY {"playlist_index": 1, "n_entries": 2, "playlist_title": "cut \ud83c"}'
            printf '%s\n' 'CLIPDOCK_TITLE "cut \ud83c"'
            echo 'CLIPDOCK_PARTS {'
            echo 'CLIPDOCK_PROGRESS {"status":7}'
            printf temp > "$TMPDIR/unpacked"
            file="$out/Odd [id]-0000.mp4"; printf video > "$file"
            printf 'CLIPDOCK_FILE "%s"\n' "$file" ;;
          */several|*/partly|*/pictures)
            failed=0
            for n in 1 2 3; do
              echo "CLIPDOCK_ENTRY {\"playlist_index\": $n, \"n_entries\": 3, \"playlist_title\": \"A post\"}"
              echo "CLIPDOCK_TITLE \"Clip $n\""
              echo 'CLIPDOCK_PARTS []'
              echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":50,"total_bytes":100,"status":"downloading","filename":"clip"}'
              case "$url$n" in */pictures2) echo 'ERROR: [Instagram] 2: No video formats found!; please report this issue on  https://github.com/yt-dlp/yt-dlp/issues' >&2; failed=1; continue ;; esac
              case "$url$n" in */partly3) echo 'ERROR: [generic] 3: Unable to download webpage: HTTP Error 404: Not Found' >&2; exit 1 ;; esac
              echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":100,"total_bytes":100,"status":"finished","filename":"clip"}'
              file="$out/Clip $n [id]-0000.mp4"; printf video > "$file"
              printf 'CLIPDOCK_FILE "%s"\n' "$file"
            done
            exit $failed ;;
          */lost)
            echo 'CLIPDOCK_PROGRESS {"downloaded_bytes":50,"total_bytes":100,"status":"downloading","filename":"clip"}'
            echo "[download] Got error: ('Connection aborted.', RemoteDisconnected('closed')). Retrying fragment 6 (1/6)..."
            echo 'ERROR: ' >&2
            echo "[download] Got error: ('Connection aborted.', RemoteDisconnected('closed')). Giving up after 8 retries" >&2
            echo 'ERROR: fragment 6 not found, unable to continue' >&2
            exit 1 ;;
          */missing-piece)
            echo '[download] Got error: HTTP Error 403: Forbidden. Retrying fragment 6 (1/6)...'
            echo "ERROR: unable to open for reading: [Errno 2] No such file or directory: 'clip.mp4.part-Frag6'" >&2
            exit 1 ;;
          */outside)
            printf 'CLIPDOCK_FILE "%s"\n' "/tmp/elsewhere.mp4" ;;
          */slow)
            exec sleep 30 ;;
          *)
            i=0
            while [ $i -lt 8 ]; do echo "ERROR: part $i https://cdn.example/v$i.mp4?token=secret$i" >&2; i=$((i+1)); done
            if [ -n "$cookies" ]; then echo "ERROR: rejected $(tail -n 1 "$cookies" | cut -f 7) from $cookies" >&2; fi
            exit 1 ;;
        esac
        """;

    public static void Run(Action<string, Action> check)
    {
        void Async(string name, Func<Fixture, Task> test) => check(name, () =>
        {
            if (OperatingSystem.IsWindows()) throw new SkipCheckException("the stand-in engine is a shell script; Windows runs the real engine in smoke-downloads.mjs.");
            using var fixture = new Fixture();
            test(fixture).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        });

        Async("a save reports one rising progress bar, the title and a verified file, then removes its work folder", async fixture =>
        {
            var (item, percents, states) = await fixture.RunAsync("ok");
            Assert(item.State == "completed" && item.Percent == 100 && item.Title == "Stand-in title", $"{item.State}: {item.Detail}");
            Assert(File.Exists(item.FilePath) && DownloadPlan.IsOutputFile(item.FilePath, fixture.Output) && item.Detail == Path.GetFileName(item.FilePath));
            Assert(percents.SequenceEqual(percents.Order()) && percents.Take(percents.Count - 1).All(p => p <= 95), string.Join(", ", percents));
            Assert(states.Contains("converting") && !Directory.Exists(DownloadPlan.WorkDirectory(fixture.Output, item.Id)));
        });

        Async("several videos of one page are one item with one progress bar, the page's title and their number", async fixture =>
        {
            var (item, percents, states) = await fixture.RunAsync("several");
            Assert(item.State == "completed" && item.Title == "A post" && item.FileCount == 3 && item.FilePath.EndsWith("Clip 1 [id]-0000.mp4"), $"{item.State}: {item.Title} {item.Detail}");
            Assert(item.Meta.Contains("3 本") && percents.SequenceEqual(percents.Order()) && percents.Any(p => p is > 40 and < 55), string.Join(", ", percents));
            Assert(states.Count(s => s == "downloading") >= 3, "each video is shown as downloading again");
            (item, _, _) = await fixture.RunAsync("partly");
            Assert(item.State == "failed" && item.Detail.StartsWith("動画が見つかりません。") && item.Detail.EndsWith("\n3 本のうち 2 本は保存しました。再試行すると残りを保存します。"), item.Detail);
            // The pictures of a post are no videos: with every video saved there is nothing left to retry.
            (item, _, _) = await fixture.RunAsync("pictures");
            Assert(item.State == "completed" && item.FileCount == 2, $"{item.State}: {item.Detail}");
        });

        Async("lines the app cannot read never hold a save up, and the engine's temporary folder goes with it", async fixture =>
        {
            var (item, _, _) = await fixture.RunAsync("unreadable");
            Assert(item.State == "completed", $"{item.State}: {item.Title} {item.Detail}");
            Assert(Directory.Exists(AppPaths.EngineTemp) && !Directory.EnumerateFileSystemEntries(AppPaths.EngineTemp).Any());
        });

        Async("a piece that cannot be fetched is explained by its cause, not by the file that is missing then", async fixture =>
        {
            var (item, _, _) = await fixture.RunAsync("lost");
            Assert(item.State == "failed" && item.Detail == "サイトに接続できませんでした。インターネット接続とURLを確認して、再試行してください。\n" +
                "ERROR: ('Connection aborted.', RemoteDisconnected('closed'))\nERROR: fragment 6 not found, unable to continue", item.Detail);
            (item, _, _) = await fixture.RunAsync("missing-piece");
            Assert(item.Detail.StartsWith("サイトに接続を拒否されました。") && item.Detail.EndsWith("\nERROR: HTTP Error 403: Forbidden"), item.Detail);
        });

        Async("an engine error keeps its last lines without signed URL queries, login values or the session path", async fixture =>
        {
            SessionCookieFile? session = null;
            var (item, _, _) = await fixture.RunAsync("fail", (request, _) =>
            {
                session = SessionCookieFile.Create(request.Url, [new SessionCookie(".example.com", "/", "sid", "private-login-value", true, true, 0)],
                    Path.Combine(fixture.Root, "sessions"));
                return Task.FromResult(session);
            });
            var sessionFile = session?.FilePath ?? throw new Exception("No session file was requested.");
            var lines = item.Detail.Split('\n');
            Assert(item.State == "failed" && lines.Length == 6, item.Detail);
            Assert(!item.Detail.Contains("token=") && item.Detail.Contains("https://cdn.example/v7.mp4"), item.Detail);
            Assert(!item.Detail.Contains("private-login-value") && !item.Detail.Contains(sessionFile), item.Detail);
            Assert(lines[^1] == "ERROR: rejected [login] from [session]", lines[^1]);
            Assert(!File.Exists(sessionFile), "the temporary cookie file is deleted after the save");
        });

        Async("a reported file outside the destination is not accepted as the saved video", async fixture =>
        {
            var (item, _, _) = await fixture.RunAsync("outside");
            Assert(item.State == "failed" && item.FilePath == "" && item.Detail.Contains("動画そのもののページのURL"), item.Detail);
        });

        Async("cancelling a running save stops the engine promptly and offers to resume", async fixture =>
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (item, _, _) = await fixture.RunAsync("slow", ct: cancellation.Token);
            Assert(item.State == "cancelled" && clock.Elapsed < TimeSpan.FromSeconds(10), $"{item.State} after {clock.Elapsed}");
        });
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ClipDock-engine-check-" + Guid.NewGuid().ToString("N"));
        public string Tools => Path.Combine(Root, "tools");
        public string Output => Path.Combine(Root, "保存先 with spaces");

        public Fixture()
        {
            AppPaths.UseDataDirectory(Path.Combine(Root, "data"));
            Directory.CreateDirectory(Tools);
            File.WriteAllText(Path.Combine(Tools, "yt-dlp"), StandIn.ReplaceLineEndings("\n") + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(Tools, "yt-dlp"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var name in new[] { "ffmpeg", "ffprobe", "deno" }) File.WriteAllText(Path.Combine(Tools, name), "");
        }

        public async Task<(DownloadItem Item, List<double> Percents, List<string> States)> RunAsync(string page,
            Func<DownloadRequest, CancellationToken, Task<SessionCookieFile?>>? sessions = null, CancellationToken ct = default)
        {
            var item = new DownloadItem { OutputDirectory = Output, Request = new DownloadRequest { Url = "https://example.com/" + page }.Validated() };
            var gate = new object();
            var percents = new List<double>();
            var states = new List<string>();
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(DownloadItem.Percent)) percents.Add(item.Percent);
                if (args.PropertyName == nameof(DownloadItem.State)) states.Add(item.State);
            };
            await DownloadEngine.RunAsync(item, Tools, action => { lock (gate) action(); }, ct, sessions);
            return (item, percents, states);
        }

        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
