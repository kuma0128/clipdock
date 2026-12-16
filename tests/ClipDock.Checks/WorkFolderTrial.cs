using ClipDock.Core;

// A destination with one job's work folder in it, filled by the checks as an interrupted save would.
internal sealed class WorkFolderTrial : IDisposable
{
    private const string Job = "0123456789abcdef0123456789abcdef";
    public string Output { get; } = Path.Combine(Path.GetTempPath(), "clipdock-work-" + Guid.NewGuid().ToString("N"));
    public string Work => DownloadPlan.WorkDirectory(Output, Job);
    public WorkFolderTrial() => DownloadPlan.PrepareWorkDirectory(Output, Job);

    // "J" is the job's number as it appears in file names.
    public string Name(string name) => name.Replace("J", Job[..8], StringComparison.Ordinal);
    public WorkFolder Open(bool fromScratch = false) => WorkFolder.OpenAsync(Output, Job, fromScratch).GetAwaiter().GetResult();
    public void Put(string name, int length) => File.WriteAllBytes(Path.Combine(Work, Name(name)), new byte[length]);
    public void PutResult(string name) => File.WriteAllText(Path.Combine(Output, Name(name)), name);
    public bool Says(WorkFolder folder, string file, long total, bool pieces = false, bool finished = false) =>
        folder.Accepts(new DownloadProgress(0, 0, null, finished, Path.Combine("temp", Name(file)), total, pieces));

    public string Left() => string.Join(" ", Directory.GetFileSystemEntries(Work).Where(path => Path.GetFileName(path) != "clipdock.json")
        .Select(path => Path.GetFileName(path).Replace(Job[..8], "J") + ":" + (File.Exists(path) ? new FileInfo(path).Length : -1)).Order(StringComparer.Ordinal));
    public string Results() => string.Join(" | ", Directory.GetFiles(Output).Select(path => Path.GetFileName(path).Replace(Job[..8], "J")).Order(StringComparer.Ordinal));
    public void Dispose() { if (Directory.Exists(Output)) Directory.Delete(Output, true); }
}
