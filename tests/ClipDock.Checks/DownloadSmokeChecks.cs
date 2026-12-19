using System.Diagnostics;
using System.Text.Json;
using ClipDock.App;
using ClipDock.Core;

internal static class DownloadSmokeChecks
{
    public static async Task<int> RunAsync(string tools, string server, string output)
    {
        // Away from the real settings of whoever runs this.
        AppPaths.UseDataDirectory(Path.GetFullPath(Path.Combine(output, "..", "data")));
        var queue = new DownloadScheduler(2);
        var dispatchGate = new object();
        var jobs = new List<DownloadItem>();
        void Dispatch(Action action) { lock (dispatchGate) action(); }
        DownloadItem Job(string path, string format = "mp4", string quality = "2160", string? folder = null)
        {
            var item = new DownloadItem { OutputDirectory = folder ?? output, Request = new DownloadRequest
            {
                Url = server + path, PageUrl = server + path, Title = "ClipDock synthetic test", Quality = quality, Format = format
            } };
            jobs.Add(item);
            return item;
        }
        DownloadOperation Enqueue(DownloadItem item) => queue.Enqueue(ct => DownloadEngine.RunAsync(item, tools, Dispatch, ct));
        async Task<string> ProbeAsync(string file, string entries, string format, string[]? more = null, bool all = false)
        {
            var start = new ProcessStartInfo(Path.Combine(tools, AppPaths.Executable("ffprobe"))) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var arg in (string[])[.. more ?? [], "-v", "error", .. all ? Array.Empty<string>() : ["-select_streams", "v:0"], "-show_entries", entries, "-of", format, file]) start.ArgumentList.Add(arg);
            using var probe = Process.Start(start)!;
            var text = await probe.StandardOutput.ReadToEndAsync();
            await probe.WaitForExitAsync();
            return text;
        }
        async Task Until(Func<bool> condition)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                lock (dispatchGate) { if (condition()) return; }
                await Task.Delay(25, deadline.Token);
            }
        }
        try
        {
            if (!ToolInstaller.IsReady(tools)) throw new IOException("Provide a complete tools directory.");
            var initial = new[] { Job("/a/sample.mp4"), Job("/missing/missing.mp4"), Job("/b/sample.webm"), Job("/c/sample.m3u8"), Job("/audio/sample.webm", "mp3"), Job("/dash/sample.mpd") };
            var dashProgress = new List<double>();
            initial[^1].PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DownloadItem.Percent)) dashProgress.Add(initial[^1].Percent); };
            var operations = initial.Select(Enqueue).ToArray();
            await Task.WhenAll(operations.Select(o => o.Completion)).WaitAsync(TimeSpan.FromSeconds(60));
            if (initial[1].State != "failed" || initial.Where((_, i) => i != 1).Any(j => j.State != "completed"))
                throw new Exception(string.Join("\n", initial.Select(j => j.State + ": " + j.Detail)));
            Console.WriteLine("PASS parallel MP4, MP3, WebM conversion and HLS saves continue after a 404");
            if (dashProgress.Zip(dashProgress.Skip(1)).Any(p => p.Second < p.First) || !dashProgress.Any(p => p is > 40 and < 60))
                throw new Exception("Separate streams did not keep one increasing progress bar.");
            if (Directory.EnumerateFiles(output).Any(p => Path.GetExtension(p) is not (".mp4" or ".mp3")) || Directory.Exists(DownloadPlan.WorkDirectory(output, initial[^1].Id)))
                throw new Exception("Temporary component files were left alongside completed downloads.");
            Console.WriteLine("PASS separate video/audio have one increasing progress bar and only final files are placed in the save folder");

            foreach (var (path, expected) in new[] { ("/odd/odd.webm", "h264,320,180,yuv420p aac"), ("/words/words.mkv", "h264,320,180,yuv420p aac"), ("/cover/cover.m4a", "aac") })
            {
                var item = Job(path);
                jobs.Remove(item); // One has no picture, which the last check expects.
                await Enqueue(item).Completion.WaitAsync(TimeSpan.FromSeconds(60));
                var streams = item.State == "completed" ? await ProbeAsync(item.FilePath, "stream=codec_name,width,height,pix_fmt", "csv=p=0", all: true) : item.Detail;
                if (string.Join(' ', streams.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) != expected) throw new Exception($"{path} as MP4: {streams}, not {expected}.");
            }
            var picture = Job("/picture/cover.jpg", quality: "480");
            await Enqueue(picture).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            if (picture.State != "failed") throw new Exception("A picture was saved as a video: " + picture.Detail);
            Console.WriteLine("PASS an odd size, unusual colours, subtitles and cover art do not keep a file from becoming an MP4 that plays everywhere");

            var several = Job("/several/several.html"); var partly = Job("/partly/partly.html");
            await Task.WhenAll(Enqueue(several).Completion, Enqueue(partly).Completion).WaitAsync(TimeSpan.FromSeconds(60));
            if (several.State != "completed" || several.FileCount != 3 || several.Title != "Three clips" || !File.Exists(several.FilePath))
                throw new Exception($"Several videos of one page: {several.State}, {several.FileCount} files, {several.Title}: {several.Detail}");
            if (partly.State != "failed" || !partly.Detail.Contains("3 本のうち 2 本")) throw new Exception($"A missing video among several: {partly.State}: {partly.Detail}");
            var longNames = Job("/long/a-post-whose-address-is-longer-than-a-file-name-may-keep-of-it.html");
            await Enqueue(longNames).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            var kept = Directory.EnumerateFiles(output, $"*{longNames.Id[..8]}*").Count();
            if (longNames.State != "completed" || longNames.FileCount != 3 || kept != 3) throw new Exception($"Long names: {longNames.State}, {longNames.FileCount} reported, {kept} kept: {longNames.Detail}");
            // A retry keeps what is there and reports it again with the rest.
            several.State = "queued"; several.FileCount = 1;
            await Enqueue(several).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            if (several.State != "completed" || several.FileCount != 3) throw new Exception($"Saving again: {several.State}, {several.FileCount} files: {several.Detail}");
            Console.WriteLine("PASS several videos of one page are saved as one item, and a missing one is reported");

            foreach (var (path, expected) in new[] { ("/upright/upright.m3u8", "480x854"), ("/large/large.m3u8", "720x1280") })
            {
                var item = Job(path, quality: "480");
                jobs.Remove(item); // Not the 180p source the last check expects.
                await Enqueue(item).Completion.WaitAsync(TimeSpan.FromSeconds(60));
                var size = item.State == "completed" ? await ProbeAsync(item.FilePath, "stream=width,height", "csv=p=0:s=x") : item.Detail;
                if (size.Trim().Split('\n')[0].Trim() != expected) throw new Exception($"{path} at 480p: {size}, not {expected}.");
            }
            Console.WriteLine("PASS quality counts along the shorter side, and the nearest one is saved when a site has only larger ones");

            var flaky = Job("/flaky/sample.mp4");
            var reconnects = 0;
            flaky.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DownloadItem.Detail) && flaky.Detail.Contains("再接続")) reconnects++; };
            await Enqueue(flaky).Completion.WaitAsync(TimeSpan.FromSeconds(90));
            if (flaky.State != "completed" || reconnects == 0) throw new Exception($"A dropped connection: {flaky.State}, {reconnects} reconnects shown: {flaky.Detail}");
            Console.WriteLine("PASS a dropped connection is picked up again and said so");

            var expired = Job("/expired/sample.mp4"); var refused = Job("/refused/sample.mp4");
            await Enqueue(expired).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            if (expired.State != "completed") throw new Exception("A video refused once: " + expired.Detail);
            var halfway = Job("/halfway/sample.mp4");
            await Enqueue(halfway).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            if (halfway.State != "completed") throw new Exception("A video refused halfway: " + halfway.Detail);
            await Enqueue(refused).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            if (refused.State != "failed" || !refused.Detail.StartsWith("サイトに接続を拒否されました。")) throw new Exception($"A video refused every time: {refused.State}: {refused.Detail}");
            Console.WriteLine("PASS a video that is refused right after its page was read is asked for once more, not for ever");

            var cancelled = Job("/slow-cancel/sample.mp4"); var other = Job("/d/sample.mp4");
            var cancelledOperation = Enqueue(cancelled); var otherOperation = Enqueue(other);
            await Until(() => cancelled.Percent > 0 && cancelled.State == "downloading");
            cancelledOperation.Cancel(); await cancelledOperation.Completion; await otherOperation.Completion;
            if (cancelled.State != "cancelled" || other.State != "completed") throw new Exception("Cancellation affected another save.");
            cancelled.State = "queued";
            await Enqueue(cancelled).Completion.WaitAsync(TimeSpan.FromSeconds(40));
            if (cancelled.State != "completed") throw new Exception("Retry failed: " + cancelled.Detail);
            Console.WriteLine("PASS cancellation is isolated and the same job can resume");

            var broadcast = Job("/live/live.m3u8");
            jobs.Remove(broadcast); // Without sound, which the last check expects.
            var recording = false;
            broadcast.PropertyChanged += (_, e) => recording |= e.PropertyName == nameof(DownloadItem.Detail) && broadcast.Detail.StartsWith("ライブ配信を録画しています") && broadcast.Detail.Contains("  00:00:0");
            await Enqueue(broadcast).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            var recorded = broadcast.State == "completed" ? (await ProbeAsync(broadcast.FilePath, "stream=nb_read_packets", "csv=p=0", ["-count_packets"])).Trim() : broadcast.Detail;
            // It begins a little before the moment it is joined, at a piece of ten frames, and the last of them is there.
            if (!int.TryParse(recorded, out var live) || live is < 60 or > 120 || live % 10 != 0 || !recording) throw new Exception($"A live stream of 120 frames: {recorded}; said so: {recording}");
            // Stopped halfway, what was recorded is kept.
            // In a folder deep enough that Windows starts no program in its work folder (over 258 characters).
            var stopped = Job("/stopped/live.m3u8", folder: Directory.CreateDirectory(Path.Combine(output, new string('l', 120), new string('m', 100))).FullName);
            jobs.Remove(stopped);
            var stopping = Enqueue(stopped);
            // So deep a folder has no clock of the recording (FFmpeg can't be told where to write it): a few seconds are recorded.
            await Until(() => stopped.Detail.StartsWith("ライブ配信を録画しています"));
            await Task.Delay(TimeSpan.FromSeconds(6));
            stopping.Cancel();
            await stopping.Completion.WaitAsync(TimeSpan.FromSeconds(60)).ContinueWith(_ => { });
            var keptFrames = stopped.State == "completed" ? (await ProbeAsync(stopped.FilePath, "stream=nb_read_packets", "csv=p=0", ["-count_packets"])).Trim() : stopped.Detail;
            if (!int.TryParse(keptFrames, out var part) || part is < 60 or >= 400) throw new Exception($"A live stream stopped after six seconds: {stopped.State}, {keptFrames} frames");
            // Picture and sound recorded apart go into an MP4 that can't be read until it is finished: nothing is promised.
            var split = Job("/split/split.m3u8");
            jobs.Remove(split);
            var splitting = Enqueue(split);
            await Until(() => split.Detail.Contains("00:00:03"));
            var promise = split.Detail;
            splitting.Cancel();
            await splitting.Completion.WaitAsync(TimeSpan.FromSeconds(60)).ContinueWith(_ => { });
            if (!promise.StartsWith("ライブ配信を録画しています。  ") || split.State != "cancelled") throw new Exception($"A live stream of separate picture and sound: {promise}; {split.State}");
            Console.WriteLine("PASS a live stream is recorded to its end and says so, and what was recorded is kept when it is stopped where it can be");

            // A segmented video with one piece missing: the others arrive, and the retry must not skip any. The engine's own
            // note of where to resume is wrong most of the time then.
            async Task<string> FramesAsync(int missing)
            {
                var pieces = Job($"/pieces-{missing}/pieces.m3u8");
                jobs.Remove(pieces); // Without sound, which the last check expects.
                await Enqueue(pieces).Completion.WaitAsync(TimeSpan.FromSeconds(120));
                if (pieces.State != "failed") return $"{pieces.State} without piece {missing}: {pieces.Detail}";
                using (var http = new HttpClient()) await http.GetAsync($"{server}/release/pieces-{missing}");
                pieces.State = "queued";
                await Enqueue(pieces).Completion.WaitAsync(TimeSpan.FromSeconds(60));
                return pieces.State == "completed" ? (await ProbeAsync(pieces.FilePath, "stream=nb_read_packets", "csv=p=0", ["-count_packets"])).Trim() : pieces.Detail;
            }
            var counts = await Task.WhenAll(FramesAsync(9), FramesAsync(17));
            if (counts.Any(frames => frames != "400")) throw new Exception($"Frames after resuming, of 400: {string.Join(" and ", counts)}");
            Console.WriteLine("PASS a segmented video that failed halfway is complete to the frame after a retry");

            // What an interrupted attempt leaves must never pass for the finished file: a half-converted MP3, or the beginning of
            // a video that is another one by now.
            var converting = Job("/convert/long.m4a", "mp3");
            var told = false;
            converting.PropertyChanged += (_, e) => told |= e.PropertyName == nameof(DownloadItem.Detail) && converting.State == "converting" && System.Text.RegularExpressions.Regex.IsMatch(converting.Detail, @"00:\d\d:\d\d|\d+%");
            var conversion = Enqueue(converting);
            await Until(() => converting.State is "converting" or "completed");
            await Until(() => told || converting.State != "converting");
            if (!told) throw new Exception("How far the conversion is was never shown: " + converting.Detail);
            conversion.Cancel(); await conversion.Completion;
            if (converting.State != "cancelled") throw new Exception("The conversion was too fast to be stopped: " + converting.State);
            converting.State = "queued";
            await Enqueue(converting).Completion.WaitAsync(TimeSpan.FromSeconds(120));
            var length = converting.State == "completed" ? await ProbeAsync(converting.FilePath, "format=duration", "csv=p=0") : converting.Detail;
            if (!double.TryParse(length.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var seconds) || Math.Abs(seconds - 1800) > 1) throw new Exception($"An MP3 stopped while it was converted: {length} of 1800 seconds.");
            var changed = Job("/slow-changed/sample.mp4");
            var begun = Enqueue(changed);
            await Until(() => changed.Percent > 5 && changed.State == "downloading");
            begun.Cancel(); await begun.Completion;
            using (var http = new HttpClient()) await http.GetAsync($"{server}/release/slow-changed");
            changed.State = "queued";
            await Enqueue(changed).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            length = changed.State == "completed" ? await ProbeAsync(changed.FilePath, "format=duration", "csv=p=0") : changed.Detail;
            if (!double.TryParse(length.Trim(), System.Globalization.CultureInfo.InvariantCulture, out seconds) || Math.Abs(seconds - 3) > 0.2) throw new Exception($"Another video behind the address: {length} of 3 seconds.");
            Console.WriteLine("PASS a save stopped during the conversion, or one whose video was replaced, is complete after a retry");

            // Up to 1080p a picture in a codec this computer doesn't show (as Facebook has AV1 and VP9 only) becomes H.264, and
            // says so; one it shows stays as it came.
            async Task<string> CodecAsync(string file) => (await ProbeAsync(file, "stream=codec_name", "csv=p=0")).Trim();
            var foreign = Job("/foreign/vp9.mp4", quality: "1080");
            var shown = Job("/shown/vp9.mp4", quality: "1080");
            jobs.Remove(foreign); jobs.Remove(shown);
            var shownConverting = false;
            foreign.PropertyChanged += (_, e) => shownConverting |= e.PropertyName == nameof(DownloadItem.State) && foreign.State == "converting";
            try
            {
                VideoDecoders.Override = "avc|h264";
                await Enqueue(foreign).Completion.WaitAsync(TimeSpan.FromSeconds(90));
                VideoDecoders.Override = "avc|h264|vp0?9";
                await Enqueue(shown).Completion.WaitAsync(TimeSpan.FromSeconds(60));
            }
            finally { VideoDecoders.Override = null; }
            var (madeCodec, keptCodec) = (foreign.IsCompleted ? await CodecAsync(foreign.FilePath) : foreign.Detail, shown.IsCompleted ? await CodecAsync(shown.FilePath) : shown.Detail);
            if (madeCodec != "h264" || keptCodec != "vp9" || !shownConverting) throw new Exception($"VP9 where only H.264 plays: {madeCodec} (said so: {shownConverting}); where VP9 plays: {keptCodec}");
            Console.WriteLine("PASS up to 1080p a picture this computer doesn't show becomes H.264, and one it shows stays as it came");

            // Stopped while it becomes H.264, the save keeps what was fetched; the retry converts it without fetching it again.
            var halted = Job("/halted/vp9-long.mp4", quality: "1080");
            jobs.Remove(halted);
            try
            {
                VideoDecoders.Override = "avc|h264";
                var haltedRun = Enqueue(halted);
                try { await Until(() => halted.State == "converting"); }
                catch (OperationCanceledException) { throw new Exception($"Never converted: {halted.State} {halted.Detail}"); }
                haltedRun.Cancel();
                await haltedRun.Completion.WaitAsync(TimeSpan.FromSeconds(60)).ContinueWith(_ => { });
                var haltedState = halted.State;
                var work = DownloadPlan.WorkDirectory(halted.OutputDirectory, halted.Id);
                var fetched = Directory.Exists(work) ? Directory.EnumerateFiles(work, "*.mp4").Select(file => Path.GetFileName(file)).ToArray() : [];
                halted.State = "queued";
                await Enqueue(halted).Completion.WaitAsync(TimeSpan.FromSeconds(180));
                var haltedCodec = halted.IsCompleted ? await CodecAsync(halted.FilePath) : halted.Detail;
                if (haltedState != "cancelled" || fetched is not [var original] || original.EndsWith(".h264.mp4", StringComparison.Ordinal) || haltedCodec != "h264")
                    throw new Exception($"Stopped while it was converted: {haltedState}, kept [{string.Join(", ", fetched)}]; after a retry {halted.State} {haltedCodec}");
            }
            finally { VideoDecoders.Override = null; }
            Console.WriteLine("PASS stopped while it becomes H.264, a save keeps what was fetched and the retry converts it");

            var first = Job("/slow-stop1/sample.mp4"); var second = Job("/slow-stop2/sample.mp4"); var pending = Job("/queued/sample.mp4");
            var firstOperation = Enqueue(first); var secondOperation = Enqueue(second); var pendingOperation = Enqueue(pending);
            await Until(() => first.Percent > 0 && second.Percent > 0);
            await queue.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (first.State != "cancelled" || second.State != "cancelled" || !pendingOperation.Completion.IsCanceled)
                throw new Exception("Shutdown failed to cancel all operations.");
            if (Directory.EnumerateDirectories(AppPaths.EngineTemp).Any()) throw new Exception("A stopped engine left its unpacked copy behind.");
            Console.WriteLine("PASS shutdown waits for all engines, and stopped engines leave no temporary files");

            foreach (var job in jobs.Where(j => j.IsCompleted))
            {
                var start = new ProcessStartInfo(Path.Combine(tools, AppPaths.Executable("ffprobe"))) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-v", "error", "-show_entries", "stream=codec_type,codec_name,height", "-of", "json", job.FilePath }) start.ArgumentList.Add(arg);
                using var probe = Process.Start(start)!;
                var stdout = probe.StandardOutput.ReadToEndAsync(); var stderr = probe.StandardError.ReadToEndAsync();
                await probe.WaitForExitAsync();
                using var result = JsonDocument.Parse(await stdout);
                var types = result.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_type").GetString()).ToArray();
                if (probe.ExitCode != 0 || !types.Contains("audio")) throw new Exception("Invalid media: " + await stderr);
                if (job.Request.Format == "mp3")
                {
                    if (types.Contains("video") || !result.RootElement.GetProperty("streams").EnumerateArray().Any(s => s.GetProperty("codec_name").GetString() == "mp3"))
                        throw new Exception("MP3 must contain MP3 audio only.");
                }
                else if (!types.Contains("video") || result.RootElement.GetProperty("streams").EnumerateArray().Where(s => s.GetProperty("codec_type").GetString() == "video").Any(s => s.GetProperty("height").GetInt32() != 180))
                    throw new Exception("MP4 video must retain the source's 180p resolution even when 2160p is selected.");
            }
            Console.WriteLine("PASS MP3 contains audio only and 4K selection never upscales the 180p source");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { await queue.StopAsync(); }
    }
}
