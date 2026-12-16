using ClipDock.Core;

// A destination with one job's work folder in it, filled by the checks as an interrupted save would.
internal sealed class WorkFolderTrial : IDisposable
{
    private const string Job = "0123456789abcdef0123456789abcdef";
    public string Output { get; } = Path.Combine(Path.GetTempPath(), "clipdock-work-" + Guid.NewGuid().ToString("N"));
    public string Work => DownloadPlan.WorkDirectory(Output, Job);
    public WorkFolderTrial() => DownloadPlan.PrepareWorkDirectory(Output, Job);

    public WorkFolder Open(bool fromScratch = false) => WorkFolder.OpenAsync(Output, Job, fromScratch).GetAwaiter().GetResult();
    public void Put(string name, int length, byte content = 0) => File.WriteAllBytes(Path.Combine(Work, name), [.. Enumerable.Repeat(content, length)]);
    public string Notes { get => File.ReadAllText(Path.Combine(Work, "clipdock.json")); set => File.WriteAllText(Path.Combine(Work, "clipdock.json"), value); }
    public VideoSource Video(string stem, string address = "https://example.com/v.mp4") => new("Title", stem, 0, stem, false, true, "22", [address], 0);
    public bool Says(WorkFolder folder, string file, long total, bool pieces = false, bool finished = false) =>
        folder.Accepts(new DownloadProgress(0, 0, null, finished, file, total, pieces));
    public string Left() => string.Join(" ", Directory.GetFileSystemEntries(Work).Where(path => Path.GetFileName(path) != "clipdock.json")
        .Select(path => Path.GetFileName(path) + ":" + (File.Exists(path) ? new FileInfo(path).Length : -1)).Order(StringComparer.Ordinal));
    public void Dispose() { if (Directory.Exists(Output)) Directory.Delete(Output, true); }
}
