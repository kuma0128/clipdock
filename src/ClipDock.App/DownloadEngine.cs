using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClipDock.Core;

namespace ClipDock.App;

public static partial class DownloadEngine
{
    [GeneratedRegex(@"https?://[^\s""<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    // A killed engine lets go of its files a moment later. What still cannot be deleted goes at the next launch.
    private static async Task DeleteEngineTempAsync(string directory)
    {
        for (var attempt = 0; attempt < 10 && Directory.Exists(directory); attempt++)
        {
            if (attempt > 0) await Task.Delay(200);
            try { Directory.Delete(directory, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Hours go on past a day: 26:00:00, not 02:00:00.
    internal static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 3599999));
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    // "[download] Got error: ... Retrying (1/8)..." and "... Retrying fragment 6 (1/6)...".
    [GeneratedRegex(@"^\[download\] (?:Got error: )?(.*?)\.? ?Retrying(?: fragment \d+)? \(\d+/\d+\)")]
    private static partial Regex RetryPattern();
    // After the last attempt: an empty "ERROR:" line, then "[download] Got error: ... Giving up after 8 retries".
    [GeneratedRegex(@"^\[download\] Got error: (.*?)\.? ?Giving up after \d+ retries")]
    private static partial Regex GaveUpPattern();

    private const string LiveNote = "ライブ配信を録画しています。キャンセルすると、それまでの分を保存します。";
    private const string RecordingNote = "ライブ配信を録画しています。";

    public static async Task RunAsync(DownloadItem item, string tools, Action<Action> dispatch, CancellationToken ct,
        Func<DownloadRequest, CancellationToken, Task<SessionCookieFile?>>? sessionProvider = null)
    {
        var errors = new Queue<string>();
        var results = new List<string>();
        var places = 0;
        Action? finish = null;
        SessionCookieFile? session = null;
        var titled = false;
        var engineTemp = Path.Combine(AppPaths.EngineTemp, item.Id);
        var (pictures, problems) = (0, 0);
        var interruption = "";
        // A live recording stopped by the user, and kept: delivered as it was recorded.
        var stoppedRecording = false;
        var progressTracker = new DownloadProgressTracker();
        // The videos of a page are saved one by one: say how many are there already, as a retry only fetches the others.
        string Partly() => places > 0 && progressTracker.SeveralLists ? "\n" + ClipDock.Core.Localization.Format($"{results.Count} 本は保存しました。再試行すると残りを保存します。") :
            places == 0 || places >= progressTracker.Entries ? "" :
            "\n" + ClipDock.Core.Localization.Format($"{progressTracker.Entries} 本のうち {places} 本は保存しました。再試行すると残りを保存します。");
        try
        {
            dispatch(() => { item.State = "downloading"; item.Detail = ClipDock.Core.Localization.Text("動画情報を解析しています…"); });
            ct.ThrowIfCancellationRequested();
            var request = item.Request;
            request.ValidateVideoPage();
            try { Directory.CreateDirectory(item.OutputDirectory); DownloadPlan.PrepareWorkDirectory(item.OutputDirectory, item.Id); }
            // Windows and .NET name the reason in their own language, if at all; it stays below what it means.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new IOException(ClipDock.Core.Localization.Text(DownloadFailure.DestinationHint) + "\n" + ex.Message, ex); }
            if (!ToolInstaller.IsReady(tools)) throw new IOException(ClipDock.Core.Localization.Text("画面上部の「保存エンジンを準備」を押してください。"));
            if (request.UseLogin && sessionProvider is not null) session = await sessionProvider(request, ct);
            ct.ThrowIfCancellationRequested();
            dispatch(() => item.Detail = session is null ? ClipDock.Core.Localization.Text("動画情報を解析しています…") : ClipDock.Core.Localization.Text("ログイン情報を使って動画情報を解析しています…"));
            // Up to 1080p the help promises a video this computer plays. When a site has the picture in another codec only, as
            // Facebook has AV1 and VP9 that many Macs and some PCs don't show, it becomes H.264 before it is delivered.
            Func<string, Task>? fit = request.Format == "mp4" && request.Quality is "480" or "720" or "1080" ? PlayableHereAsync : null;
            async Task<bool> DeliverAsync(WorkFolder work)
            {
                try { return await work.DeliverAsync((file, sizeKnown, seconds) => MediaCheck.IsCompleteAsync(tools, file, request.Format == "mp3", sizeKnown, seconds), fit); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new IOException(ClipDock.Core.Localization.Text(DownloadFailure.DestinationHint) + "\n" + ex.Message, ex); }
            }
            var (exitCode, complete) = (0, false);
            for (bool fromScratch = false, asked = false; ;)
            {
                errors.Clear(); (titled, pictures, problems, interruption, exitCode) = (false, 0, 0, "", 0);
                progressTracker = new DownloadProgressTracker();
                var work = await WorkFolder.OpenAsync(item.OutputDirectory, item.Id, fromScratch);
                // Finished by an attempt that ended before it could hand them over.
                var good = await DeliverAsync(work);
                if (good && !work.IsDone)
                {
                    try
                    {
                        exitCode = await RunEngineAsync(work);
                        good = await DeliverAsync(work);
                    }
                    // An attempt from scratch that could not run (the engine blocked, the disk full) gives back what it set aside.
                    catch
                    {
                        try { await work.SettleAsync(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        throw;
                    }
                    await work.SettleAsync();
                }
                (results, places) = ([.. work.Results], work.Places);
                // 101: stopped at the largest number of videos, whatever became of them.
                if (exitCode == 101 && problems == 0) exitCode = 0;
                // Videos saved by an earlier attempt could not be fetched again, and nothing else went wrong.
                complete = work.Unfinished > 0 && work.UnfinishedAreDelivered && problems <= work.Unfinished;
                // A cancellation that came after the engine's last word has nothing left to stop.
                if (good && work.Mismatch is null && exitCode == 0 && results.Count > 0) break;
                ct.ThrowIfCancellationRequested();
                if (good && work.Mismatch is null && (exitCode == 0 || complete)) break;
                // What was built on an earlier attempt did not work out: once more from the start. A lost connection or a full
                // disk says nothing about what is there, which is kept for the next retry.
                if (!fromScratch && (work.Mismatch is not null || work.BuiltOnEarlier && !errors.Any(DownloadFailure.IsPassing))) { fromScratch = true; continue; }
                // An address that the site has just given out, and then refused, is asked for once more; the new one mostly works
                // and goes on with what is there.
                if (!asked && errors.Any(DownloadFailure.IsStaleAddress)) { asked = true; continue; }
                if (!good) throw new IOException(ClipDock.Core.Localization.Text("受け取ったファイルは、再生できる動画・音声ではありませんでした。ブラウザーでページを開いて、動画を再生できるか確認してください。"));
                if (work.Mismatch is not null) throw new IOException(ClipDock.Core.Localization.Text("動画を最後まで受け取れませんでした。時間をおいて再試行してください。"));
                break;
            }
            results.RemoveAll(path => !DownloadPlan.IsOutputFile(path, item.OutputDirectory, request.Format));
            // The pictures of a post that holds pictures and videos are reported as videos without a format. With every video
            // saved nothing is missing, and a retry could only end the same way.
            var onlyPictures = results.Count > 0 && pictures > 0 && problems == 0;
            // Once a piece could not be fetched, the engine only complains that its file is missing. The reason was told before.
            if (interruption.Length > 0 && errors.Any(error => error.Contains(".part-Frag", StringComparison.Ordinal) && error.Contains("No such file", StringComparison.Ordinal)))
            {
                errors.Clear();
                errors.Enqueue(DownloadRequest.CleanText("ERROR: " + Safe(interruption), 500));
            }
            if (exitCode != 0 && !onlyPictures && !complete) throw new IOException(errors.Count > 0 ? string.Join("\n", errors) : ClipDock.Core.Localization.Text("動画を取得できませんでした。URLを確認して、再試行してください。"));
            if (results.Count == 0)
                throw new IOException(ClipDock.Core.Localization.Text("このURLから保存できる動画が見つかりませんでした。動画そのもののページのURLを入力してください。"));
            var shown = results.FirstOrDefault(File.Exists) ?? results[0];
            finish = () => { item.FilePath = shown; item.FileCount = results.Count; item.Percent = 100; item.State = "completed"; item.Detail = Path.GetFileName(shown); };
            // A virus scanner or the last of FFmpeg can hold a file for a moment. What still stays is cleared at a later start.
            for (var attempt = 1; ; attempt++)
            {
                try { DownloadPlan.CleanWorkDirectory(item.OutputDirectory, item.Id); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (attempt == 5) break; }
                await Task.Delay(300);
            }
        }
        catch (OperationCanceledException) { finish = () => { item.State = "cancelled"; item.Detail = ClipDock.Core.Localization.Text("中断しました。再試行すると、続けられるところから再開します。"); }; }
        catch (Exception ex) { var message = session?.Redact(ex.Message) ?? ex.Message; finish = () => { item.State = "failed"; item.Detail = DownloadFailure.Describe(item.Request.Url, message) + Partly(); }; }
        finally
        {
            var cleanupFailed = false;
            await DeleteEngineTempAsync(engineTemp);
            try { session?.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { cleanupFailed = true; }
            dispatch(() => { finish?.Invoke(); if (cleanupFailed) item.Detail += ClipDock.Core.Localization.Text("\n一時ログイン情報を削除できませんでした。アプリを再起動して削除を再試行してください。"); });
        }

        // Do not retain signed URL query strings in the diagnostic history.
        string Safe(string line) => UrlPattern().Replace(session?.Redact(line) ?? line, match => Uri.TryCreate(match.Value, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) : "[URL]");

        async Task<int> RunEngineAsync(WorkFolder work)
        {
            using var process = new Process { StartInfo = DownloadPlan.Create(item.Request, tools, item.OutputDirectory, item.Id, session?.FilePath, work.DeliveredKeys) };
            Directory.CreateDirectory(engineTemp);
            foreach (var variable in new[] { "TEMP", "TMP", "TMPDIR" }) process.StartInfo.Environment[variable] = engineTemp;
            process.Start();
            EngineJob.Add(process);
            work.EngineStarted(process);
            var source = default(JsonElement);
            string?[] tracks = [];
            var (live, keepable) = (false, false);
            // Seconds of a live stream recorded so far.
            var recorded = 0.0;
            // The file the engine is writing, as it will be named.
            var named = "";
            var conversion = Path.Combine(work.Location, DownloadPlan.ConversionFile);
            void Stop() { try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { } }
            // Nothing is ever typed into the engine: an immediate EOF makes any prompt fail fast instead of hanging the queue.
            try { process.StandardInput.Close(); } catch (IOException) { }
            using var registration = ct.Register(Stop);
            // stdout and stderr are read concurrently and either may carry engine lines; the tracker is not thread-safe
            // and progress must reach the window in the order it was computed.
            var lineGate = new object();
            // An unreadable line is skipped. Nobody would read the engine's output after an exception, and the engine would
            // wait for that forever.
            bool HandleLine(string line)
            {
                try { return ReadLine(line); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or JsonException) { return true; }
            }
            bool ReadLine(string line)
            {
                lock (lineGate)
                {
                    var progress = DownloadProgress.Parse(line);
                    var position = progressTracker.Entries > 1 ? $"{progressTracker.Entry}/{progressTracker.Entries}  ·  " : "";
                    if (progress is not null)
                    {
                        if (work.Mismatch is not null) return true;
                        if (!work.Accepts(progress)) { Stop(); return true; }
                        progress = progressTracker.Apply(progress);
                        dispatch(() =>
                        {
                            item.Percent = progress.Percent;
                            item.State = progress.Finished ? "converting" : "downloading";
                            item.Detail = position + (progress.Finished ? ClipDock.Core.Localization.Text("結合・変換を処理中です。完了までお待ちください…") :
                                $"{progress.Percent:0.0}%  ·  {progress.BytesPerSecond / 1024 / 1024:0.0} MB/s" +
                                (progress.SecondsRemaining is > 0 ? ClipDock.Core.Localization.Format($"  ·  残り約 {Clock(progress.SecondsRemaining.Value)}") : ""));
                        });
                    }
                    else if (line.StartsWith("CLIPDOCK_ENTRY ", StringComparison.Ordinal))
                    {
                        interruption = "";
                        progressTracker.StartEntry(line[15..]);
                        // About the video before this one.
                        try { File.Delete(conversion); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    else if (line.StartsWith("CLIPDOCK_SOURCE ", StringComparison.Ordinal))
                    {
                        (source, live, keepable) = (default, false, false);
                        source = JsonSerializer.Deserialize<JsonElement>(line[16..]);
                        live = source.ValueKind == JsonValueKind.Object && source.TryGetProperty("is_live", out var now) && now.ValueKind == JsonValueKind.True;
                        keepable = live && Keepable(source);
                        var note = keepable ? LiveNote : RecordingNote;
                        if (live) dispatch(() => item.Detail = position + ClipDock.Core.Localization.Text(note));
                    }
                    else if (line.StartsWith("CLIPDOCK_ADDRESSES ", StringComparison.Ordinal))
                    {
                        tracks = [];
                        tracks = JsonSerializer.Deserialize<string?[]>(line[19..]) ?? [];
                    }
                    else if (line.StartsWith("CLIPDOCK_NAME ", StringComparison.Ordinal))
                    {
                        string Told(string key)
                        {
                            // A text cut inside an emoji cannot be read; the video goes without it.
                            try { return source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var value) ? value.ToString() : ""; }
                            catch (InvalidOperationException) { return ""; }
                        }
                        var place = int.TryParse(Told("playlist_index"), out var index) ? index : 0;
                        // "page-2" is the second video on a page that gives its videos no id.
                        var byPlaceOnly = Told("extractor_key") is "Generic" or "HTML5MediaEmbed" || Told("id").EndsWith("-" + place, StringComparison.Ordinal);
                        // The time is the file's last change for an address that leads straight to a file.
                        named = Path.GetFileName(JsonSerializer.Deserialize<string>(line[14..]) ?? "");
                        var video = new VideoSource(Told("title"), Told("id"), place, Path.GetFileNameWithoutExtension(named),
                            byPlaceOnly, Told("timestamp").Length + Told("filesize").Length > 0, Told("format_id") + " " + Told("timestamp") + " " + Told("filesize"),
                            tracks.Length > 0 ? [.. tracks.Select(address => address ?? "")] : [Told("url")],
                            double.TryParse(Told("duration"), System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : 0);
                        if (!work.AcceptsSource(video)) Stop();
                    }
                    else if (line.StartsWith("CLIPDOCK_PARTS ", StringComparison.Ordinal)) progressTracker.SetParts(line[15..]);
                    else if (line.StartsWith("CLIPDOCK_TITLE ", StringComparison.Ordinal))
                    {
                        // Several videos of one page go by the page's title, or the first video's when it has none.
                        try
                        {
                            var title = progressTracker.Entries == 1 || progressTracker.EntriesTitle.Length == 0 ? JsonSerializer.Deserialize<string>(line[15..]) : progressTracker.EntriesTitle;
                            if (!titled && !string.IsNullOrWhiteSpace(title)) { titled = true; dispatch(() => item.Title = DownloadRequest.CleanText(title, 250)); }
                        }
                        catch (JsonException) { }
                    }
                    else if (line.StartsWith("CLIPDOCK_FILE ", StringComparison.Ordinal))
                    {
                        if (JsonSerializer.Deserialize<string>(line[14..]) is { } path) work.EngineFinished(path);
                    }
                    // Without a word the bar would just stand still.
                    else if (RetryPattern().Match(line) is { Success: true } retry)
                    {
                        interruption = retry.Groups[1].Value;
                        dispatch(() => item.Detail = position + ClipDock.Core.Localization.Text("通信が途切れました。再接続しています…"));
                    }
                    else return false;
                    return true;
                }
            }
            // Converting an hour of video takes minutes, in which the engine is silent; so it is while it records a live stream.
            async Task WatchConversionAsync(CancellationToken ended)
            {
                while (true)
                {
                    try { await Task.Delay(500, ended); } catch (OperationCanceledException) { return; }
                    if (ConversionProgress.Read(conversion) is not { } done) continue;
                    lock (lineGate)
                    {
                        var length = Length();
                        var text = length <= 0 ? ClipDock.Core.Localization.Text("結合・変換を処理中です。完了までお待ちください…") + "  " + Clock(done.Seconds) : $"{Math.Min(done.Seconds / length * 100, 100):0}%" +
                            (done.Speed > 0 && done.Seconds < length ? ClipDock.Core.Localization.Format($"  ·  残り約 {Clock((length - done.Seconds) / done.Speed)}") : "");
                        var position = progressTracker.Entries > 1 ? $"{progressTracker.Entry}/{progressTracker.Entries}  ·  " : "";
                        var (recording, note) = (live, keepable ? LiveNote : RecordingNote);
                        if (live) recorded = done.Seconds;
                        dispatch(() => { if (item.State == "converting") item.Detail = position + text; else if (recording) item.Detail = position + ClipDock.Core.Localization.Text(note) + "  " + Clock(done.Seconds); });
                    }
                }
            }
            double Length()
            {
                try { return source.ValueKind == JsonValueKind.Object && source.TryGetProperty("duration", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0; }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return 0; }
            }
            async Task ReadOutput()
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line) HandleLine(line);
            }
            async Task ReadErrors()
            {
                while (await process.StandardError.ReadLineAsync() is { } text)
                {
                    var line = text;
                    // yt-dlp may route progress to stderr when --print is in use.
                    if (HandleLine(line) || string.IsNullOrWhiteSpace(line) || line.Trim() == "ERROR:") continue;
                    if (GaveUpPattern().Match(line) is { Success: true } gaveUp) line = "ERROR: " + gaveUp.Groups[1].Value;
                    if (line.StartsWith("ERROR:", StringComparison.Ordinal))
                        if (line.Contains("No video formats found", StringComparison.OrdinalIgnoreCase)) pictures++; else problems++;
                    errors.Enqueue(DownloadRequest.CleanText(Safe(line), 500));
                    while (errors.Count > 6) errors.Dequeue();
                }
            }
            var stdout = ReadOutput();
            var stderr = ReadErrors();
            using var ended = new CancellationTokenSource();
            var watch = WatchConversionAsync(ended.Token);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            ended.Cancel();
            await watch;
            // Someone who stops a recording wants what was recorded. The engine writes a live stream as it comes.
            if (ct.IsCancellationRequested && keepable && named.Length > 0 && await KeepRecordingAsync(work, named, recorded)) { stoppedRecording = true; return 0; }
            return process.ExitCode;
        }

        // One stream over HLS is written as MPEG-TS, over RTMP as FLV, over HTTP as the bytes as they come: each can be read
        // up to where it stopped. Two streams together, DASH, RTSP and the like go into an MP4 whose index comes at the end.
        static bool Keepable(JsonElement source) =>
            source.TryGetProperty("protocol", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } protocol &&
            (protocol is "m3u8" or "m3u8_native" or "http" or "https" or "websocket_frag" || protocol.StartsWith("rtmp", StringComparison.Ordinal));

        async Task PlayableHereAsync(string file)
        {
            // A stopped live recording is delivered as it was recorded: the user asked for it to end, not for minutes more.
            if (stoppedRecording || !file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || await MediaCheck.VideoAsync(tools, file) is not { } video || VideoDecoders.Plays(video.Codec)) return;
            // Any other save that was stopped keeps the file for its retry, which converts it.
            ct.ThrowIfCancellationRequested();
            var converting = ClipDock.Core.Localization.Text("結合・変換を処理中です。完了までお待ちください…");
            dispatch(() => { item.State = "converting"; item.Detail = converting; });
            var converted = file[..^4] + ".h264.mp4";
            var progress = Path.Combine(Path.GetDirectoryName(file)!, DownloadPlan.ConversionFile);
            try { File.Delete(progress); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var start = new ProcessStartInfo(Path.Combine(tools, AppPaths.Executable("ffmpeg")))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in (string[])["-v", "error", "-nostdin", "-y", "-progress", progress, "-protocol_whitelist", "file", "-i", file, .. DownloadPlan.ConversionArguments, converted])
                start.ArgumentList.Add(argument);
            using var ffmpeg = new Process { StartInfo = start };
            try { ffmpeg.Start(); } catch (System.ComponentModel.Win32Exception) { return; }
            EngineJob.Add(ffmpeg);
            try { ffmpeg.StandardInput.Close(); } catch (IOException) { }
            var said = Task.WhenAll(ffmpeg.StandardOutput.ReadToEndAsync(), ffmpeg.StandardError.ReadToEndAsync());
            try
            {
                var exited = ffmpeg.WaitForExitAsync(ct);
                while (await Task.WhenAny(exited, Task.Delay(500)) != exited)
                    if (video.Seconds > 0 && ConversionProgress.Read(progress) is { } done)
                        dispatch(() => item.Detail = converting + $"  {Math.Min(done.Seconds / video.Seconds * 100, 99):0}%");
                await exited;
            }
            catch (OperationCanceledException)
            {
                try { ffmpeg.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { await ffmpeg.WaitForExitAsync(); File.Delete(converted); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            await said;
            // Stopping ends FFmpeg by more than one way, and its end can be seen before the stop: the file stays for the retry.
            if (ct.IsCancellationRequested)
            {
                try { File.Delete(converted); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                ct.ThrowIfCancellationRequested();
            }
            // What could not be converted is delivered as it came: a file in another codec is still better than none.
            try
            {
                if (ffmpeg.ExitCode == 0 && await MediaCheck.VideoAsync(tools, converted) is { Codec: "h264" }) File.Move(converted, file, overwrite: true);
                else File.Delete(converted);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        async Task<bool> KeepRecordingAsync(WorkFolder work, string name, double recorded)
        {
            var part = Path.Combine(work.Location, name + ".part");
            if (!File.Exists(part)) return false;
            var saying = ClipDock.Core.Localization.Text("録画した分を保存しています…");
            dispatch(() => item.Detail = saying);
            // Hours of sound made into an MP3 take a minute or two; how far it is comes from FFmpeg, as for a conversion.
            var progress = Path.Combine(work.Location, DownloadPlan.ConversionFile);
            try { File.Delete(progress); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var target = Path.Combine(work.Location, Path.GetFileNameWithoutExtension(name) + (item.Request.Format == "mp3" ? ".mp3" : ".mp4"));
            string[] how = item.Request.Format == "mp3" ? ["-vn", "-c:a", "libmp3lame", "-q:a", "0"] : ["-map", "0:V?", "-map", "0:a?", "-c", "copy", "-movflags", "+faststart"];
            var start = new ProcessStartInfo(Path.Combine(tools, AppPaths.Executable("ffmpeg")))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            // Every path whole: Windows starts no program in a folder whose path is longer than 258 characters.
            foreach (var argument in (string[])["-v", "error", "-nostdin", "-y", "-progress", progress, "-protocol_whitelist", "file", "-i", part, .. how, target])
                start.ArgumentList.Add(argument);
            using var ffmpeg = new Process { StartInfo = start };
            try { ffmpeg.Start(); } catch (System.ComponentModel.Win32Exception) { return false; }
            EngineJob.Add(ffmpeg);
            try { ffmpeg.StandardInput.Close(); } catch (IOException) { }
            var said = Task.WhenAll(ffmpeg.StandardOutput.ReadToEndAsync(), ffmpeg.StandardError.ReadToEndAsync());
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            try
            {
                var exited = ffmpeg.WaitForExitAsync(limit.Token);
                while (await Task.WhenAny(exited, Task.Delay(500)) != exited)
                    if (recorded > 0 && ConversionProgress.Read(progress) is { } done)
                        dispatch(() => item.Detail = saying + $"  {Math.Min(done.Seconds / recorded * 100, 99):0}%");
                await exited;
            }
            catch (OperationCanceledException)
            {
                try { ffmpeg.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                return false;
            }
            await said;
            if (ffmpeg.ExitCode != 0 || !File.Exists(target)) return false;
            work.EngineFinished(target);
            return true;
        }
    }
}
