using System.ComponentModel;
using System.Runtime.CompilerServices;
using ClipDock.Core;

namespace ClipDock.App;

public sealed class DownloadItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DownloadRequest Request { get; set; } = new();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public string OutputDirectory { get; init; } = "";
    private string title = "";
    private string state = "queued";
    private string detail = ClipDock.Core.Localization.Text("順番を待っています");
    private string filePath = "";
    private double percent;
    private int fileCount = 1;
    public string Title { get => title; set => Set(ref title, value); }
    public string State
    {
        get => state;
        set
        {
            // Progress lines re-assign the same state many times a second; the window rebuilds its list on every State change.
            if (!Set(ref state, value)) return;
            Notify(nameof(StateLabel)); Notify(nameof(CanCancel)); Notify(nameof(CanRetry)); Notify(nameof(CanRemove)); Notify(nameof(IsCompleted)); Notify(nameof(IsBusy));
            Notify(nameof(IsFailed));
        }
    }
    public string Detail { get => detail; set => Set(ref detail, value); }
    public string FilePath { get => filePath; set => Set(ref filePath, value); }
    public double Percent { get => percent; set => Set(ref percent, value); }
    // More than one when the page held several videos; FilePath is the first of them.
    public int FileCount { get => fileCount; set { if (Set(ref fileCount, value)) Notify(nameof(Meta)); } }
    public bool CanCancel => State is "queued" or "downloading" or "converting";
    public bool CanRetry => State is "failed" or "cancelled" or "interrupted";
    public bool IsCompleted => State == "completed";
    public bool IsBusy => State is "downloading" or "converting";
    // Only items that are neither saved nor in progress can be taken off the list.
    public bool CanRemove => CanRetry;
    // Shown as an error; a cancelled or interrupted item is not one.
    public bool IsFailed => State == "failed";
    public bool IsAudio => Request.Format == "mp3";
    public string FormatLabel => Request.Format == "mp3" ? "MP3" : "MP4";
    public string Meta => $"{(Uri.TryCreate(Request.PageUrl, UriKind.Absolute, out var page) ? page.Host : "")}   ·   {(Request.Format == "mp3" ? ClipDock.Core.Localization.Text("音声のみ") : Request.Quality == "best" ? ClipDock.Core.Localization.Text("最高画質") : Request.Quality + ClipDock.Core.Localization.Text("p 以下"))}   ·   {CreatedAt:MM/dd HH:mm}{(FileCount > 1 ? "   ·   " + ClipDock.Core.Localization.Format($"{FileCount} 本") : "")}";
    public string StateLabel => State switch
    {
        "queued" => ClipDock.Core.Localization.Text("待機中"), "downloading" => ClipDock.Core.Localization.Text("ダウンロード中"), "converting" => ClipDock.Core.Localization.Format($"{FormatLabel}を仕上げています"),
        "completed" => ClipDock.Core.Localization.Text("保存完了"), "failed" => ClipDock.Core.Localization.Text("保存できませんでした"), "cancelled" => ClipDock.Core.Localization.Text("キャンセル済み"), _ => ClipDock.Core.Localization.Text("中断されました")
    };
    private void Notify([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(property);
        return true;
    }
    public SavedDownload Save() => new(Id, Request, CreatedAt, OutputDirectory, Title, State, FilePath, Detail, FileCount);
}

public sealed record SavedDownload(string Id, DownloadRequest Request, DateTimeOffset CreatedAt, string OutputDirectory, string Title, string State, string FilePath, string Detail, int FileCount = 1);

public static class DownloadHistory
{
    public static List<SavedDownload> Snapshot(IEnumerable<DownloadItem> source, IEnumerable<DownloadItem>? preserve = null)
    {
        var jobs = source.ToList();
        var required = preserve?.ToHashSet() ?? [];
        var selected = jobs.Where(j => j.CanCancel || required.Contains(j))
            .Concat(jobs.Where(j => !j.CanCancel && !required.Contains(j))).Take(300).ToHashSet();
        return jobs.Where(selected.Contains).Select(j => j.Save()).ToList();
    }
}
