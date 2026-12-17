using System.Collections.Concurrent;
using ClipDock.App;
using ClipDock.Core;
using static CheckAssert;

// The download list shared by the Windows and macOS windows, without either UI.
internal static class LibraryChecks
{
    private static DownloadRequest Request(string url, string quality = "1080", string format = "mp4") => new() { Url = url, Quality = quality, Format = format };
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Run(Action<string, Action> check)
    {
        var output = Rooted("videos");

        check("the list rejects duplicates of unfinished downloads and caps waiting work", () =>
        {
            var library = new DownloadLibrary();
            var first = library.Add(Request("https://example.com/a"), output)!;
            Assert(library.Jobs[0] == first && first.Title == "example.com" && first.OutputDirectory == output && first.State == "queued");
            Assert(library.Add(Request("https://example.com/a"), output) is null);
            Assert(library.Add(Request("https://example.com/a", quality: "720"), output) is not null);
            Assert(library.Add(Request("https://example.com/a", format: "mp3"), output) is not null);
            first.State = "completed";
            Assert(library.Add(Request("https://example.com/a"), output) is not null, "a finished download can be saved again");
            Throws<ArgumentException>(() => library.Add(Request("ftp://example.com/a"), output));
            Throws<ArgumentException>(() => library.Add(Request("https://www.youtube.com/"), output));
            Throws<ArgumentException>(() => library.Add(Request("https://example.com/a", quality: "999"), output));
            while (library.Jobs.Count(j => j.CanCancel) < DownloadLibrary.MaxUnfinished)
                library.Add(Request("https://example.com/v" + library.Jobs.Count), output);
            Throws<InvalidOperationException>(() => library.Add(Request("https://example.com/over"), output));
            Assert(library.Jobs[0].Request.Url != "https://example.com/over");
        });

        check("the URL field takes shared text, addresses without a scheme and several URLs, and keeps what it refuses", () =>
        {
            foreach (var (text, urls) in new (string, string[])[]
            {
                ("  https://example.com/v?a=1#t ", ["https://example.com/v?a=1#t"]),
                ("海辺の朝 https://youtu.be/abc?si=x", ["https://youtu.be/abc?si=x"]),
                ("https://example.com/1 https://example.com/2\r\nhttps://example.com/1", ["https://example.com/1", "https://example.com/2"]),
                ("www.youtube.com/watch?v=abc", ["https://www.youtube.com/watch?v=abc"]), ("HTTPS://EXAMPLE.COM/V", ["HTTPS://EXAMPLE.COM/V"]),
                ("この動画を見てね！https://vt.tiktok.com/ZS1/", ["https://vt.tiktok.com/ZS1/"]), ("【海】http://b23.tv/a1，复制", ["http://b23.tv/a1"]), ("「https://example.com/v」", ["https://example.com/v"]),
                ("<https://example.com/v>", ["https://example.com/v"]), ("\"https://example.com/v?a=1\"", ["https://example.com/v?a=1"]), ("(https://example.com/a_(b))", ["https://example.com/a_(b)"]),
                ("https://example.com/a_(b)", ["https://example.com/a_(b)"]), ("https://web.archive.org/web/2020/https://example.com/v", ["https://web.archive.org/web/2020/https://example.com/v"]),
                ("https://ja.wikipedia.org/wiki/モーニング娘。", ["https://ja.wikipedia.org/wiki/モーニング娘。"]), ("view-source:https://example.com/v", ["https://example.com/v"]),
                ("見て https://example.com/v.", ["https://example.com/v"]), ("(see https://example.com/v)", ["https://example.com/v"]), ("**https://example.com/v**", ["https://example.com/v"]),
                ("映画 https://en.wikipedia.org/wiki/Alien_(film)", ["https://en.wikipedia.org/wiki/Alien_(film)"]), ("https://example.com/a. https://example.com/b", ["https://example.com/a.", "https://example.com/b"]),
                ("(https://youtu.be/ID).", ["https://youtu.be/ID"]), ("“https://example.com/v”", ["https://example.com/v"]), ("*https://example.com/v*", ["https://example.com/v"]),
                ("<a href=\"https://example.com/v\">動画</a>", ["https://example.com/v"]), ("blob:https://www.youtube.com/6b0c", ["blob:https://www.youtube.com/6b0c"]),
                // Nothing that is not clearly an address becomes one.
                ("", [""]), ("two words", ["two words"]), ("video", ["video"]), ("user@example.com", ["user@example.com"]), ("file:///C:/a.mp4", ["file:///C:/a.mp4"]),
                ("javascript:alert(1.5)", ["javascript:alert(1.5)"]), ("C:\\videos\\a.mp4", ["C:\\videos\\a.mp4"])
            })
                Assert(DownloadRequest.UrlsFrom(text).SequenceEqual(urls), text);
            var library = new DownloadLibrary();
            Assert(library.AddAll("https://example.com/1 https://www.youtube.com/ https://example.com/2", Request(""), output, out var problem) == "https://www.youtube.com/");
            Assert(problem!.Contains("YouTubeの動画ページ") && library.Jobs.Select(j => j.Request.Url).SequenceEqual(["https://example.com/2", "https://example.com/1"]));
            Assert(library.Jobs.All(j => j.Request.PageUrl == j.Request.Url && j.Request.Quality == "1080"));
            Assert(library.AddAll("example.com/3", Request(""), output, out problem) == "" && problem is null && library.Jobs[0].Request.Url == "https://example.com/3");
            Assert(library.AddAll("https://example.com/3", Request(""), output, out problem) == "https://example.com/3" && problem == "この動画はすでにダウンロード一覧にあります。");
            Assert(library.AddAll("", Request(""), output, out problem) == "" && problem!.Contains("http または https"));
        });

        check("the computer does not fall asleep by itself while a save is waiting or running", () => UiThread.Run(async () =>
        {
            // What the system itself says is holding it awake. Windows tells only an administrator, which CI is.
            static string? Holders()
            {
                if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess) return null;
                var start = OperatingSystem.IsMacOS() ? new System.Diagnostics.ProcessStartInfo("/usr/bin/pmset", "-g assertions") : new("powercfg", "/requests");
                start.RedirectStandardOutput = true; start.UseShellExecute = false;
                using var process = System.Diagnostics.Process.Start(start)!;
                return process.StandardOutput.ReadToEnd();
            }
            const string reason = "ClipDock is saving a video";
            var library = new DownloadLibrary();
            var end = Signal();
            foreach (var name in new[] { "a", "b", "c" }) library.Add(Request("https://example.com/" + name), output);
            Assert(!StayAwake.Held, "nothing has started");
            var left = 3; var settled = Signal();
            library.Settled += _ => { if (--left == 0) settled.SetResult(); };
            library.Start((_, _) => end.Task);
            Assert(StayAwake.Held == (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()));
            Assert(Holders()?.Contains(reason) != false, "the system does not know of it");
            end.SetResult();
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(!StayAwake.Held, "it goes on after the last save");
            Assert(Holders()?.Contains(reason) != true, "the system still holds it");
        }));

        check("sign-in opens at the newest failed save, or at the newest one", () =>
        {
            var library = new DownloadLibrary();
            Assert(library.SignInUrl is null);
            foreach (var name in new[] { "a", "b", "c" }) library.Add(Request("https://example.com/" + name), output);
            Assert(library.SignInUrl == "https://example.com/c");
            library.Jobs[1].State = library.Jobs[2].State = "failed";
            Assert(library.SignInUrl == "https://example.com/b");
        });

        check("retry moves the item to the top with the current login choice and refuses duplicates", () =>
        {
            var library = new DownloadLibrary();
            var failed = library.Add(Request("https://example.com/a"), output)!;
            var newer = library.Add(Request("https://example.com/b"), output)!;
            Assert(!library.Retry(newer, true, out var message) && message is null, "a waiting item is not retried");
            failed.State = "failed"; failed.Percent = 40;
            Assert(library.Retry(failed, false, out message));
            Assert(library.Jobs[0] == failed && failed.State == "queued" && failed.Percent == 0 && !failed.Request.UseLogin);
            Assert(message is null, "a retry that goes ahead has nothing to report");
            failed.State = "cancelled";
            library.Add(Request("https://example.com/a"), output);
            Assert(!library.Retry(failed, true, out message) && message == Localization.Text("この動画はすでにダウンロード一覧にあります。"));
            Assert(failed.State == "cancelled");
        });

        check("history restore skips unreadable records and never restarts unfinished work", () =>
        {
            SavedDownload Saved(string state, string url = "https://example.com/v", string? id = null, string? directory = null, string detail = "") =>
                new(id ?? Guid.NewGuid().ToString("N"), Request(url), DateTimeOffset.Now, directory ?? output, "title", state, "", detail);
            var duplicate = Saved("completed");
            var library = new DownloadLibrary();
            library.Restore([
                null, Saved("completed", id: "not-a-guid"), Saved("completed", directory: "relative"), Saved("completed", url: "javascript:alert(1)"),
                duplicate, duplicate with { Title = "second copy" },
                Saved("downloading"), Saved("queued"),
                Saved("failed", url: "https://x.com/a/status/1", detail: "ERROR: No video could be found in this tweet"),
                .. Enumerable.Range(0, 400).Select(_ => Saved("cancelled"))
            ]);
            Assert(library.Jobs.Count == DownloadLibrary.MaxHistory - 5, "the first 300 records are read; five of them are unusable");
            Assert(library.Jobs[0].Id == duplicate.Id && library.Jobs[0].Percent == 100 && library.Jobs.Count(j => j.Id == duplicate.Id) == 1);
            Assert(library.Jobs[1].State == "interrupted" && library.Jobs[2].State == "interrupted" && !library.HasUnfinished);
            Assert(library.Jobs[3].Detail.StartsWith("Xの動画情報を取得できませんでした。", StringComparison.Ordinal));
        });

        check("the summary counts saved files and the tooltip counts work in progress", () =>
        {
            var library = new DownloadLibrary();
            library.Add(Request("https://example.com/a"), output);
            var busy = library.Add(Request("https://example.com/b"), output)!;
            var done = library.Add(Request("https://example.com/c"), output)!;
            var failed = library.Add(Request("https://example.com/d"), output)!;
            busy.State = "converting"; done.State = "completed"; failed.State = "failed";
            Assert(library.CompletedCount == 1);
            Assert(library.QueueText() == "保存中 1 件  ·  待機 1 件");
        });

        check("only a failed, cancelled or interrupted item can be removed, with its work folder; saved files stay", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "ClipDock-library-" + Guid.NewGuid().ToString("N"));
            try
            {
                var library = new DownloadLibrary();
                var done = library.Add(Request("https://example.com/a"), root)!;
                var waiting = library.Add(Request("https://example.com/b"), root)!;
                var failed = library.Add(Request("https://example.com/c"), root)!;
                done.State = "completed"; failed.State = "failed";
                foreach (var item in library.Jobs) DownloadPlan.PrepareWorkDirectory(root, item.Id);
                var saved = Path.Combine(root, "video.mp4");
                File.WriteAllText(saved, "video");
                Assert(!library.Remove(done) && !library.Remove(waiting) && library.Jobs.Count == 3);
                Assert(library.Remove(failed) && !library.Remove(failed));
                Assert(library.Jobs.SequenceEqual([waiting, done]) && File.Exists(saved));
                Assert(!Directory.Exists(DownloadPlan.WorkDirectory(root, failed.Id)) && Directory.Exists(DownloadPlan.WorkDirectory(root, waiting.Id)));
            }
            finally { Directory.Delete(root, true); }
        });

        check("a window out of sight tells what came of the saves once, when the last one has ended", () => UiThread.Run(async () =>
        {
            var library = new DownloadLibrary();
            var results = new Dictionary<DownloadItem, string>();
            async Task SaveAsync(params (string Url, string State)[] items)
            {
                foreach (var (url, state) in items) results[library.Add(Request(url), output)!] = state;
                Assert(library.OverallProgress == 0 && library.TakeNotice() is null, "nothing is told while a save is waiting");
                library.Start((item, _) => { item.Title = new Uri(item.Request.Url).AbsolutePath; item.State = results[item]; return Task.CompletedTask; });
                while (library.ActiveOperations > 0) await Task.Delay(10);
            }
            Assert(library.TakeNotice() is null && library.OverallProgress is null);
            await SaveAsync(("https://example.com/a", "completed"));
            Assert(library.TakeNotice() == ("保存が完了しました", "/a") && library.TakeNotice() is null && library.OverallProgress is null);
            await SaveAsync(("https://example.com/b", "completed"), ("https://example.com/c", "failed"), ("https://example.com/d", "cancelled"));
            Assert(library.TakeNotice() == ("保存が終わりました", "保存 1 件  ·  失敗 1 件"), "a cancelled save is no news");
            await SaveAsync(("https://example.com/e", "failed"));
            Assert(library.TakeNotice() == ("保存できませんでした", "/e"));
            await SaveAsync(("https://example.com/f", "completed"));
            library.MarkSeen();
            Assert(library.TakeNotice() is null, "what was seen in the list is not told again");

            // A failure retried before anything was told counts once, with its last result.
            await SaveAsync(("https://example.com/g", "failed"));
            var retried = library.Jobs[0];
            Assert(library.Retry(retried, true, out _));
            results[retried] = "completed";
            await SaveAsync();
            Assert(library.TakeNotice() == ("保存が完了しました", "/g"));
        }));

        check("saves that end at the same moment are told about once", () => UiThread.Run(async () =>
        {
            for (var round = 0; round < 200; round++)
            {
                var library = new DownloadLibrary();
                var notices = new List<string>();
                library.Settled += _ => { if (library.TakeNotice() is { } notice) notices.Add(notice.Message); };
                library.Add(Request("https://example.com/a"), output); library.Add(Request("https://example.com/b"), output);
                var release = Signal();
                library.Start(async (item, _) => { await release.Task; item.State = "completed"; });
                release.SetResult();
                while (library.ActiveOperations > 0) await Task.Delay(1);
                Assert(notices.SequenceEqual(["保存 2 件  ·  失敗 0 件"]), string.Join(" | ", notices));
            }
        }));

        check("the progress of saves started together never falls when one of them ends", () =>
        {
            var library = new DownloadLibrary();
            var first = library.Add(Request("https://example.com/a"), output)!;
            var second = library.Add(Request("https://example.com/b"), output)!;
            first.State = second.State = "downloading";
            first.Percent = 96; second.Percent = 10;
            Assert(library.OverallProgress == 0.53);
            first.State = "completed";
            Assert(library.OverallProgress == 0.55);
            second.State = "failed";
            Assert(library.OverallProgress is null);
            library.Retry(second, true, out _);
            Assert(library.OverallProgress == 0, "a new round starts from the beginning");
        });

        check("items waiting for the engine say so until they are handed to the queue", () => UiThread.Run(async () =>
        {
            var library = new DownloadLibrary { MaxConcurrency = 1 };
            var first = library.Add(Request("https://example.com/a"), output)!;
            var second = library.Add(Request("https://example.com/b"), output)!;
            var ordinary = first.Detail;
            library.ExplainEngineWait();
            Assert(first.Detail != ordinary && second.Detail == first.Detail && first.State == "queued");
            var release = Signal();
            library.Start((_, _) => release.Task);
            Assert(second.Detail == ordinary, "behind another save the item waits for its turn");
            library.ExplainEngineWait();
            Assert(second.Detail == ordinary, "an item already handed to the queue does not wait for the engine");
            library.Cancel(second);
            release.SetResult();
            while (library.ActiveOperations > 0) await Task.Delay(10);
        }));

        check("scheduled downloads start oldest first, settle once each, and cancel or interrupt as the window expects", () => UiThread.Run(async () =>
        {
            var library = new DownloadLibrary { MaxConcurrency = 1 };
            var oldest = library.Add(Request("https://example.com/a"), output)!;
            var middle = library.Add(Request("https://example.com/b"), output)!;
            var newest = library.Add(Request("https://example.com/c"), output)!;
            var started = new ConcurrentDictionary<DownloadItem, TaskCompletionSource>();
            var release = new ConcurrentDictionary<DownloadItem, TaskCompletionSource>();
            var settled = new Dictionary<DownloadItem, TaskCompletionSource>();
            foreach (var item in library.Jobs) { started[item] = Signal(); release[item] = Signal(); settled[item] = Signal(); }
            var settledCount = 0;
            library.Settled += item => { settledCount++; settled[item].SetResult(); };
            var changes = 0;
            library.StateChanged += () => changes++;

            library.Start(async (item, ct) =>
            {
                started[item].SetResult();
                await release[item].Task.WaitAsync(ct);
                if (item.Request.Url.EndsWith("/a", StringComparison.Ordinal)) throw new IOException("synthetic engine failure");
            });
            library.Start((_, _) => throw new Exception("Already scheduled items must not run twice."));
            Assert(library.ActiveOperations == 3 && library.IsScheduled(newest));
            await started[oldest].Task;
            Assert(!started[middle].Task.IsCompleted && !started[newest].Task.IsCompleted);

            library.Cancel(newest);
            await settled[newest].Task;
            Assert(newest.State == "cancelled" && newest.Detail == Localization.Text("待機を取り消しました。") && !started[newest].Task.IsCompleted);

            release[oldest].SetResult();
            await settled[oldest].Task;
            Assert(oldest.State == "failed" && oldest.Detail == "synthetic engine failure");
            await started[middle].Task;

            var stop = library.StopAsync();
            await stop; await settled[middle].Task;
            Assert(middle.State == "interrupted" && library.ActiveOperations == 0 && settledCount == 3 && changes >= 3);
            Assert(library.Snapshot().Any(s => s.Id == middle.Id));
            Throws<InvalidOperationException>(() => library.Add(Request("https://example.com/d"), output));
            Assert(!library.Retry(middle, true, out _), "nothing is queued again while the app is closing");
        }));
    }
}

// Runs continuations one at a time on the calling thread, as a window's dispatcher does.
internal sealed class UiThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = [];
    public override void Post(SendOrPostCallback d, object? state)
    {
        // Work posted after the check has finished still runs, just no longer in order.
        try { queue.Add((d, state)); }
        catch (InvalidOperationException) { ThreadPool.QueueUserWorkItem(_ => d(state)); }
    }
    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public static void Run(Func<Task> test)
    {
        var context = new UiThread();
        var previous = Current;
        SetSynchronizationContext(context);
        try
        {
            var task = test().WaitAsync(TimeSpan.FromSeconds(15));
            task.ContinueWith(_ => context.queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in context.queue.GetConsumingEnumerable()) callback(state);
            task.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(previous); }
    }
}
