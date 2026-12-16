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

    public static async Task RunAsync(DownloadItem item, string tools, Action<Action> dispatch, CancellationToken ct,
        Func<DownloadRequest, CancellationToken, Task<SessionCookieFile?>>? sessionProvider = null)
    {
        var errors = new Queue<string>();
        var results = new List<string>();
        Action? finish = null;
        SessionCookieFile? session = null;
        var titled = false;
        var engineTemp = Path.Combine(AppPaths.EngineTemp, item.Id);
        var (pictures, problems) = (0, 0);
        var interruption = "";
        var progressTracker = new DownloadProgressTracker();
        var workDirectory = DownloadPlan.WorkDirectory(item.OutputDirectory, item.Id);
        // The videos of a page are saved one by one: say how many are there already, as a retry only fetches the others.
        string Partly() => results.Count == 0 || progressTracker.Entries == 1 ? "" :
            "\n" + ClipDock.Core.Localization.Format($"{progressTracker.Entries} 本のうち {results.Count} 本は保存しました。再試行すると残りを保存します。");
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
            var exitCode = 0;
            for (var fromScratch = false; ; fromScratch = true)
            {
                var work = await WorkFolder.OpenAsync(workDirectory, fromScratch);
                exitCode = await RunEngineAsync(work);
                await work.DeleteMismatchAsync(item.OutputDirectory);
                ct.ThrowIfCancellationRequested();
                // The site sends another file than the one begun earlier, or will not continue it: once more from the start.
                if (fromScratch || !work.Continues || work.Mismatch is null && (exitCode == 0 || !errors.Any(error => error.Contains("HTTP Error 416", StringComparison.Ordinal)))) break;
                errors.Clear(); results.Clear(); (titled, pictures, problems, interruption) = (false, 0, 0, "");
                progressTracker = new DownloadProgressTracker();
            }
            results.RemoveAll(path => !DownloadPlan.IsOutputFile(path, item.OutputDirectory, request.Format) || !File.Exists(path));
            // The pictures of a post that holds pictures and videos are reported as videos without a format. With every video
            // saved nothing is missing, and a retry could only end the same way.
            var onlyPictures = results.Count > 0 && pictures > 0 && problems == 0;
            // Once a piece could not be fetched, the engine only complains that its file is missing. The reason was told before.
            if (interruption.Length > 0 && errors.Any(error => error.Contains(".part-Frag", StringComparison.Ordinal) && error.Contains("No such file", StringComparison.Ordinal)))
            {
                errors.Clear();
                errors.Enqueue(DownloadRequest.CleanText("ERROR: " + Safe(interruption), 500));
            }
            if (exitCode != 0 && !onlyPictures) throw new IOException(errors.Count > 0 ? string.Join("\n", errors) : ClipDock.Core.Localization.Text("動画を取得できませんでした。URLを確認して、再試行してください。"));
            if (results.Count == 0)
                throw new IOException(ClipDock.Core.Localization.Text("このURLから保存できる動画が見つかりませんでした。動画そのもののページのURLを入力してください。"));
            finish = () => { item.FilePath = results[0]; item.FileCount = results.Count; item.Percent = 100; item.State = "completed"; item.Detail = Path.GetFileName(results[0]); };
            try { DownloadPlan.CleanWorkDirectory(item.OutputDirectory, item.Id); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
            using var process = new Process { StartInfo = DownloadPlan.Create(item.Request, tools, item.OutputDirectory, item.Id, session?.FilePath) };
            Directory.CreateDirectory(engineTemp);
            foreach (var variable in new[] { "TEMP", "TMP", "TMPDIR" }) process.StartInfo.Environment[variable] = engineTemp;
            process.Start();
            EngineJob.Add(process);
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
                    else if (line.StartsWith("CLIPDOCK_ENTRY ", StringComparison.Ordinal)) { interruption = ""; progressTracker.StartEntry(line[15..]); }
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
                        try { if (JsonSerializer.Deserialize<string>(line[14..]) is { } path && !results.Contains(path)) results.Add(path); } catch (JsonException) { }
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
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            return process.ExitCode;
        }
    }
}
