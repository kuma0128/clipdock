using System.Text.Json;

namespace ClipDock.Core;

// The folder in which the engine builds one save. A retry starts with what the last attempt left there, and the engine
// believes any file it finds: a half-converted MP3 counts as finished, the beginning of one file is continued with the
// rest of another, and pieces of a segmented video are joined with gaps. ClipDock therefore notes how large each whole
// file is, keeps only what it can tell to be the finished file or a true beginning of it, and deletes everything else.
public sealed class WorkFolder
{
    private const string NotesFile = "clipdock.json", PartEnding = ".part";
    private readonly string directory;
    // File name → size of the whole file; 0 for one that comes in pieces or whose size the site does not tell.
    private readonly Dictionary<string, long> sizes;
    private readonly HashSet<string> begun = [];
    private readonly HashSet<string> seen = [];

    private WorkFolder(string directory, Dictionary<string, long> sizes) { this.directory = directory; this.sizes = sizes; }

    // True when the engine will continue a file from an earlier attempt.
    public bool Continues => begun.Count > 0;
    // The file whose beginning is here although the site now sends another one under its name; null while all is well.
    public string? Mismatch { get; private set; }

    // directory exists (DownloadPlan.PrepareWorkDirectory). fromScratch: keep nothing. A file that cannot be deleted stops the
    // save: building on it could end in a broken video.
    public static async Task<WorkFolder> OpenAsync(string directory, bool fromScratch = false)
    {
        var folder = new WorkFolder(directory, fromScratch ? [] : ReadNotes(directory));
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).ToArray())
            if (!folder.Keep(path)) await DeleteAsync(path);
        return folder;
    }

    private static Dictionary<string, long> ReadNotes(string directory)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(Path.Combine(directory, NotesFile))) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private bool Keep(string path)
    {
        var name = Path.GetFileName(path);
        if (Directory.Exists(path)) return false;
        if (name == NotesFile) return sizes.Count > 0;
        var length = new FileInfo(path).Length;
        if (sizes.TryGetValue(name, out var whole) && whole > 0 && length == whole) return true;
        if (!name.EndsWith(PartEnding, StringComparison.Ordinal)) return false;
        name = name[..^PartEnding.Length];
        if (!sizes.TryGetValue(name, out whole) || whole <= 0 || length == 0 || length > whole) return false;
        if (length == whole)
        {
            // Complete, and stopped before it got its name. Asked for the rest, a site answers with an error.
            var finished = Path.Combine(directory, name);
            if (File.Exists(finished)) return false;
            File.Move(path, finished);
            return true;
        }
        begun.Add(name);
        return true;
    }

    // An engine that was just stopped lets go of its files a moment later.
    private static async Task DeleteAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 15) { await Task.Delay(200); }
        }
    }

    // Takes note of the engine's word about a file. False when its beginning here is not from the file the site sends now; the
    // attempt is worthless then.
    public bool Accepts(DownloadProgress progress)
    {
        var name = Path.GetFileName(progress.FileName);
        // Only the first word counts: the last one about a file in pieces looks like one about a whole file.
        if (name.Length == 0 || !seen.Add(name)) return true;
        var size = progress.InPieces ? 0 : progress.TotalBytes;
        if (begun.Contains(name) && sizes[name] != size) { Mismatch = name; return false; }
        if (sizes.TryGetValue(name, out var noted) && noted == size) return true;
        sizes[name] = size;
        // Without the note a retry starts from scratch, which is slower but safe.
        try { File.WriteAllText(Path.Combine(directory, NotesFile), JsonSerializer.Serialize(sizes)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return true;
    }

    // What a worthless attempt may have finished before it could be stopped. The names carry the job's number, so nothing of
    // anyone else's is meant.
    public async Task DeleteMismatchAsync(string output)
    {
        if (Mismatch is null) return;
        var stem = Path.GetFileNameWithoutExtension(Mismatch);
        // "<name>.f137.mp4" is one track of "<name>.mp4".
        if (stem.LastIndexOf(".f", StringComparison.Ordinal) is > 0 and var track) stem = stem[..track];
        foreach (var file in Directory.EnumerateFiles(output).Where(file => Path.GetFileNameWithoutExtension(file) == stem).ToArray()) await DeleteAsync(file);
    }
}
