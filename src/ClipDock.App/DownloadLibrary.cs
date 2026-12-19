using System.Collections.ObjectModel;
using System.IO;
using ClipDock.Core;
using Localization = ClipDock.Core.Localization;

namespace ClipDock.App;

// The download list behind both main windows (WPF on Windows, Avalonia on macOS): what may be queued or retried,
// which items the scheduler runs, how history is restored and what the summary says. It has no UI dependency,
// so these rules are checked on every OS; the windows show its messages and save its snapshot.
// Not thread-safe: the windows call it on their UI thread, and completions return to that thread.
public sealed class DownloadLibrary
{
    public const int MaxUnfinished = 100;
    public const int MaxHistory = 300;
    private readonly DownloadScheduler scheduler = new();
    private readonly Dictionary<DownloadItem, DownloadOperation> operations = [];
    // Saved or failed since someone last saw the list.
    private readonly HashSet<DownloadItem> unseen = [];
    // Everything saved together since the list was last idle; finished ones still count towards the progress.
    private readonly HashSet<DownloadItem> batch = [];
    // Items still unfinished at shutdown stay in the saved history even when it is full.
    private readonly HashSet<DownloadItem> closing = [];

    public ObservableCollection<DownloadItem> Jobs { get; } = [];
    public bool Stopping { get; private set; }
    // Items handed to the scheduler that have not settled yet, waiting or running.
    public int ActiveOperations => operations.Count;
    public int MaxConcurrency { get => scheduler.MaxConcurrency; set => scheduler.MaxConcurrency = value; }
    // An item changed state: the summary and the filtered list need a refresh.
    public event Action? StateChanged;
    // OverallProgress may have changed.
    public event Action? ProgressChanged;
    // A scheduled download has finished, failed or been cancelled; its result is ready to save.
    public event Action<DownloadItem>? Settled;

    public bool IsScheduled(DownloadItem item) => operations.ContainsKey(item);

    // Adds a download at the top of the list. Returns null when the same download is already waiting or running.
    // Throws ArgumentException for an invalid request and InvalidOperationException when the queue is full or stopping.
    public DownloadItem? Add(DownloadRequest source, string outputDirectory)
    {
        if (Stopping) throw new InvalidOperationException(Localization.Text("終了処理中です。アプリを開き直してから保存してください。"));
        var request = source.Validated();
        request.ValidateVideoPage();
        if (IsDuplicate(request)) return null;
        if (UnfinishedCount >= MaxUnfinished) throw new InvalidOperationException(Localization.Text("待機中の動画は100件までです。"));
        var item = new DownloadItem { Request = request, Title = request.Title.Length > 0 ? request.Title : new Uri(request.Url).Host, OutputDirectory = outputDirectory };
        Attach(item);
        batch.Add(item);
        Jobs.Insert(0, item);
        return item;
    }

    // Where 「ログイン」 opens when no URL is typed: the newest save that failed, as that is what a sign-in is for.
    public string? SignInUrl => (Jobs.FirstOrDefault(j => j.IsFailed) ?? Jobs.FirstOrDefault())?.Request.Url;

    // Adds every URL in what was typed or pasted, the first one to be saved first. Returns the URLs that were not added
    // and the first reason, or "" and null when all were.
    public string AddAll(string? text, DownloadRequest choices, string outputDirectory, out string? problem)
    {
        problem = null;
        var refused = new List<string>();
        foreach (var url in DownloadRequest.UrlsFrom(text))
        {
            string? reason = null;
            try { if (Add(choices with { Url = url, PageUrl = url }, outputDirectory) is null) reason = Localization.Text("この動画はすでにダウンロード一覧にあります。"); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { reason = ex.Message; }
            if (reason is null) continue;
            refused.Add(url);
            problem ??= reason;
        }
        return string.Join(' ', refused);
    }

    // Queues a failed, cancelled or interrupted item again with the current login choice.
    // Retrying is a new queue insertion: the item moves to the top, behind work already waiting, and stays
    // inside the saved history window. A retry that goes ahead speaks for itself in the list; refusal says why one
    // did not, or is null when there is nothing to tell (the item cannot be retried at all).
    public bool Retry(DownloadItem item, bool useLogin, out string? refusal)
    {
        refusal = null;
        if (Stopping || !item.CanRetry || IsScheduled(item) || !Jobs.Contains(item)) return false;
        try { item.Request.ValidateVideoPage(); }
        catch (ArgumentException ex) { refusal = ex.Message; return false; }
        if (IsDuplicate(item.Request)) { refusal = Localization.Text("この動画はすでにダウンロード一覧にあります。"); return false; }
        if (UnfinishedCount >= MaxUnfinished) { refusal = Localization.Text("待機中の動画は100件までです。"); return false; }
        Jobs.Move(Jobs.IndexOf(item), 0);
        unseen.Remove(item);
        item.Request = item.Request with { UseLogin = useLogin };
        item.Percent = 0; item.State = "queued"; item.Detail = Localization.Text("再試行を待っています");
        return true;
    }

    // Hands every waiting item to the scheduler, oldest first (the list is newest first). run performs one download.
    public void Start(Func<DownloadItem, CancellationToken, Task> run)
    {
        if (Stopping) return;
        foreach (var item in Jobs.Reverse().Where(j => j.State == "queued" && !IsScheduled(j)).ToList())
        {
            if (item.Detail == EngineWait) item.Detail = Localization.Text("順番を待っています");
            var operation = scheduler.Enqueue(ct => run(item, ct));
            operations.Add(item, operation);
            _ = ObserveAsync(item, operation);
        }
        StayAwake.While(operations.Count > 0);
    }

    // Nothing starts while the engine is fetched or updated; the items that wait for it say so.
    private static string EngineWait => Localization.Text("保存エンジンの準備が終わると自動で始まります");
    public void ExplainEngineWait()
    {
        foreach (var item in Jobs.Where(j => j.State == "queued" && !IsScheduled(j))) item.Detail = EngineWait;
    }

    private async Task ObserveAsync(DownloadItem item, DownloadOperation operation)
    {
        try { await operation.Completion; }
        catch (OperationCanceledException)
        {
            // Queued work can be cancelled without invoking the download engine at all.
            item.State = Stopping ? "interrupted" : "cancelled";
            item.Detail = Stopping ? Localization.Text("終了に伴い待機を中断しました。") : Localization.Text("待機を取り消しました。");
        }
        catch (Exception ex) { item.State = "failed"; item.Detail = ex.Message; }
        finally
        {
            operations.Remove(item);
            StayAwake.While(operations.Count > 0);
            if (item.IsCompleted || item.IsFailed) unseen.Add(item);
            Settled?.Invoke(item);
        }
    }

    public void Cancel(DownloadItem item)
    {
        // A save that ended a moment before keeps what it says (the file, the reason), which also goes into the history.
        if (item.CanCancel && operations.TryGetValue(item, out var operation)) { item.Detail = Localization.Text("キャンセルしています…"); operation.Cancel(); }
        else if (item.State == "queued") { item.State = "cancelled"; item.Detail = Localization.Text("待機を取り消しました。"); }
    }

    // Stops at shutdown: waiting items become interrupted, running ones are cancelled. Never restarts them.
    public Task StopAsync()
    {
        Stopping = true;
        closing.UnionWith(Jobs.Where(j => j.CanCancel));
        foreach (var item in Jobs.Where(j => j.State == "queued")) item.State = "interrupted";
        return scheduler.StopAsync();
    }

    // Work folders left behind are cleared at start, in every folder the list saves to: a finished save needs its own no
    // more, and one of this copy that no item names can't be retried. A day untouched first, so nothing that runs now is in
    // the way.
    public Task SweepWorkFoldersAsync(string saveFolder)
    {
        var keep = Jobs.Where(j => !j.IsCompleted).Select(j => j.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finished = Jobs.Where(j => j.IsCompleted).Select(j => j.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = Jobs.Select(j => j.OutputDirectory).Append(saveFolder).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Task.Run(() => DownloadPlan.SweepWorkDirectories(folders, keep, finished, TimeSpan.FromDays(1)));
    }

    // Takes a failed, cancelled or interrupted item off the list together with its work folder. The list keeps saved
    // files and work in progress; anything else is dismissed one item at a time. Returns false for anything else.
    public bool Remove(DownloadItem item)
    {
        if (!item.CanRemove || IsScheduled(item) || !Jobs.Contains(item)) return false;
        try { DownloadPlan.CleanWorkDirectory(item.OutputDirectory, item.Id); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Jobs.Remove(item);
        batch.Remove(item);
        return true;
    }

    // Restores saved history entry by entry: one unreadable record must not discard the others.
    // Nothing restarts by itself; work that was unfinished at the last exit becomes interrupted.
    public void Restore(IEnumerable<SavedDownload?> saved)
    {
        var ids = new HashSet<string>(Jobs.Select(j => j.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var item in saved.Take(MaxHistory))
        {
            if (item?.Request is null || !Guid.TryParseExact(item.Id, "N", out _) ||
                item.OutputDirectory is not { Length: > 0 } || !Path.IsPathFullyQualified(item.OutputDirectory) || !ids.Add(item.Id)) continue;
            DownloadRequest request;
            try { request = item.Request.Validated(); }
            catch (ArgumentException) { continue; }
            var terminal = item.State is "completed" or "failed" or "cancelled";
            var job = new DownloadItem
            {
                Id = item.Id, Request = request, CreatedAt = item.CreatedAt, OutputDirectory = item.OutputDirectory, Title = item.Title ?? "",
                State = terminal ? item.State : "interrupted", FilePath = item.FilePath ?? "", Percent = item.State == "completed" ? 100 : 0,
                FileCount = Math.Clamp(item.FileCount, 1, DownloadPlan.MaxEntries),
                Detail = item.State == "failed" ? DownloadFailure.Describe(request.Url, item.Detail) : terminal ? item.Detail ?? ""
                    : Localization.Text("前回の終了で中断しました。再試行するか、URLを入力し直してください。")
            };
            Attach(job);
            Jobs.Add(job);
        }
    }

    public List<SavedDownload> Snapshot() => DownloadHistory.Snapshot(Jobs, closing);

    // The number beside 「保存したファイル」.
    public int CompletedCount => Jobs.Where(j => j.IsCompleted).Sum(j => j.FileCount);

    // The notification area's (menu bar's) tooltip while something is being saved.
    public string QueueText() => Localization.Format($"保存中 {Jobs.Count(j => j.IsBusy)} 件  ·  待機 {Jobs.Count(j => j.State == "queued")} 件");

    // For a window that is out of sight: what came of the saves, told once when nothing is left to wait for.
    public (string Title, string Message)? TakeNotice()
    {
        // Saves ending at the same moment settle one after the other; the last one tells about all.
        if (Stopping || HasUnfinished || ActiveOperations > 0) return null;
        var ended = unseen.Where(Jobs.Contains).ToList();
        unseen.Clear();
        if (ended.Count == 0) return null;
        var failed = ended.Count(j => j.IsFailed);
        return (Localization.Text(failed == 0 ? "保存が完了しました" : failed == ended.Count ? "保存できませんでした" : "保存が終わりました"),
            ended.Count == 1 ? ended[0].Title : Localization.Format($"保存 {ended.Count - failed} 件  ·  失敗 {failed} 件"));
    }
    // The list is in sight, so there is nothing to tell.
    public void MarkSeen() => unseen.Clear();

    // How far the saves are together, 0 to 1; null when nothing is waiting or running.
    public double? OverallProgress => HasUnfinished ? batch.Average(j => j.CanCancel ? j.Percent : 100) / 100 : null;
    public bool HasUnfinished => Jobs.Any(j => j.CanCancel);
    private int UnfinishedCount => Jobs.Count(j => j.CanCancel);
    private bool IsDuplicate(DownloadRequest request) => Jobs.Any(j => j.CanCancel &&
        j.Request.Url == request.Url && j.Request.Quality == request.Quality && j.Request.Format == request.Format);

    private void Attach(DownloadItem item) => item.PropertyChanged += (_, args) =>
    {
        if (args.PropertyName == nameof(DownloadItem.State))
        {
            if (!HasUnfinished) batch.Clear();
            else if (item.CanCancel) batch.Add(item);
            StateChanged?.Invoke();
        }
        if (args.PropertyName is nameof(DownloadItem.State) or nameof(DownloadItem.Percent)) ProgressChanged?.Invoke();
    };
}
