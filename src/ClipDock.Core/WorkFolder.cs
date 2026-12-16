using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipDock.Core;

// The folder in which the engine builds one save. A retry starts with what the last attempt left there and in the
// destination, and the engine believes any file it finds: a half-converted MP3 counts as finished, the beginning of one
// file is continued with the rest of another, a transfer that was cut short counts as complete. ClipDock therefore takes
// notes during an attempt: where each video came from, how large each file is, and which results were reported as done.
// A retry keeps only what these notes show to be the same file, whole or a true beginning of it.
//
// Three rules: only files that carry this job's number are ever deleted outside the work folder; whatever cannot be told
// apart from something broken is fetched again; and an attempt in which a file does not add up is thrown away.
public sealed partial class WorkFolder
{
    private const string NotesFile = "clipdock.json", PartEnding = ".part";

    private sealed record Notes
    {
        // File name → size of the whole file; 0 for one that comes in pieces or whose size the site does not tell.
        public Dictionary<string, long> Sizes { get; init; } = [];
        // Position on the page → what the video there was fetched from, as a checksum: addresses can hold keys.
        public Dictionary<int, Source> Sources { get; init; } = [];
        // Results in the destination that the engine reported as finished.
        public HashSet<string> Done { get; init; } = [];
        // The engine's process and when it started, as process numbers are used again.
        public int Engine { get; set; }
        public long EngineStart { get; set; }
        public DateTimeOffset Begun { get; init; } = DateTimeOffset.UtcNow;
    }
    private sealed record Source(string Where, string Details);
    // Nothing tells that a site replaced a file by one of the same size at the same address. It is unlikely within a day's
    // work; after that a retry starts over.
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(12);

    private readonly string directory, output, job;
    private readonly Notes notes;
    // Files kept from an earlier attempt: whole ones, and beginnings the engine will continue.
    private readonly HashSet<string> whole = [], begun = [];
    private readonly HashSet<string> seen = [], inPieces = [];
    private bool sourceSeen;
    // "<title> [<id>]-<job>.mp4", "-<job>-2.mp4" for the second of several videos, "-<job>.f137.mp4" for one track.
    private readonly Regex names;

    private WorkFolder(string directory, string output, Notes notes)
    {
        this.directory = directory;
        this.output = output;
        this.notes = notes;
        job = Path.GetFileName(directory)[..8];
        names = new Regex($@"^.*\]-{job}(?:-(?<place>\d{{1,6}}))?(?=\.)", RegexOptions.CultureInvariant);
    }

    // The file that does not add up: another one than was begun, or not all of it. Null while all is well.
    public string? Mismatch { get; private set; }
    // The page shows other videos at the places of those saved before, and only their place tells them apart.
    public bool PageChanged { get; private set; }
    // The site told what it has, but the engine got nowhere with a file it was to continue.
    public bool ContinuationFailed => sourceSeen && begun.Any(name => !seen.Contains(name));

    // directory exists (DownloadPlan.PrepareWorkDirectory). fromScratch: keep nothing but the list of finished results.
    // A file that cannot be deleted stops the save: building on it could end in a broken video.
    public static async Task<WorkFolder> OpenAsync(string output, string jobId, bool fromScratch = false)
    {
        var directory = DownloadPlan.WorkDirectory(output, jobId);
        var earlier = Read(directory);
        if (earlier is not null && (DateTimeOffset.UtcNow - earlier.Begun).Duration() > Fresh) fromScratch = true;
        var folder = new WorkFolder(directory, Path.GetFullPath(output), fromScratch ? new Notes { Done = earlier?.Done ?? [], Sources = earlier?.Sources ?? [] } : earlier ?? new Notes());
        if (earlier is not null) EndEngine(earlier);
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).ToArray())
            if (fromScratch || !folder.Keep(path)) await DeleteAsync(path);
        // A result that was never reported is one the engine was still writing. Without notes, as from version 1.0.8, nobody
        // can tell, and a file in the user's own folder stays.
        if (earlier is not null) await folder.DeleteUnreportedAsync();
        folder.Save();
        return folder;
    }

    private static Notes? Read(string directory)
    {
        try { return JsonSerializer.Deserialize<Notes>(File.ReadAllText(Path.Combine(directory, NotesFile))) is { Sizes: not null, Sources: not null, Done: not null } notes ? notes : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // In one step, so that a crash never leaves half of it. Without notes a retry starts over, which is slower but safe.
    private void Save()
    {
        try
        {
            var file = Path.Combine(directory, NotesFile);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(notes));
            File.Move(file + ".tmp", file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ClipDock may have ended without its engine (on the Mac; see EngineJob). It would go on writing to the same files.
    private static void EndEngine(Notes notes)
    {
        if (notes.Engine == 0) return;
        try
        {
            using var engine = Process.GetProcessById(notes.Engine);
            if (engine.StartTime.ToUniversalTime().Ticks != notes.EngineStart) return;
            engine.Kill(true);
            engine.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }
    public void NoteEngine(Process engine)
    {
        try { (notes.Engine, notes.EngineStart) = (engine.Id, engine.StartTime.ToUniversalTime().Ticks); Save(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* It has ended already. */ }
    }

    private int? PlaceOf(string name) => names.Match(name) is { Success: true } match ? match.Groups["place"].Success ? int.Parse(match.Groups["place"].Value) : 0 : null;
    // This job's files in the destination, and nobody else's.
    private IEnumerable<string> Results() => Directory.EnumerateFiles(output, $"*-{job}*").Where(file => PlaceOf(Path.GetFileName(file)) is not null);

    private bool Keep(string path)
    {
        var name = Path.GetFileName(path);
        if (Directory.Exists(path)) return false;
        if (name == NotesFile) return true;
        var length = new FileInfo(path).Length;
        if (notes.Sizes.TryGetValue(name, out var size) && size > 0 && length == size) { whole.Add(name); return true; }
        if (!name.EndsWith(PartEnding, StringComparison.Ordinal)) return false;
        name = name[..^PartEnding.Length];
        if (!notes.Sizes.TryGetValue(name, out size) || size <= 0 || length == 0 || length > size) return false;
        if (length == size)
        {
            // Complete, and stopped before it got its name. Asked for the rest, a site answers with an error.
            var finished = Path.Combine(directory, name);
            if (File.Exists(finished)) return false;
            File.Move(path, finished);
            whole.Add(name);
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

    // What the engine is about to fetch for the video at this place (1-based; 0 for the only one), before it starts.
    // False when that is not what the files kept for it are from. byPlaceOnly: the site has no id of its own for a video.
    public bool AcceptsSource(int place, bool byPlaceOnly, string details, IReadOnlyList<string> addresses)
    {
        sourceSeen = true;
        // Hosts and queries change from visit to visit, and folders can hold keys. The file's name stays; without an id of the
        // video it takes the whole path to tell it.
        var paths = addresses.Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.AbsolutePath : address)
            .Select(path => byPlaceOnly ? path : path[(path.LastIndexOf('/') + 1)..]);
        static string Sum(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];
        var source = new Source(Sum(string.Join('\n', paths)), Sum(details));
        if (notes.Sources.TryGetValue(place, out var before) && before != source)
        {
            if (byPlaceOnly && before.Where != source.Where && notes.Done.Any(name => PlaceOf(name) == place)) { PageChanged = true; return false; }
            Mismatch = whole.Concat(begun).FirstOrDefault(name => PlaceOf(name) == place);
        }
        notes.Sources[place] = source;
        Save();
        return Mismatch is null;
    }

    // Takes note of the engine's word about a file. False when the file does not add up; the attempt is worthless then.
    public bool Accepts(DownloadProgress progress)
    {
        var name = Path.GetFileName(progress.FileName);
        if (name.Length == 0 || inPieces.Contains(name)) return true;
        var size = progress.InPieces ? 0 : progress.TotalBytes;
        if (seen.Add(name))
        {
            if (progress.InPieces) inPieces.Add(name);
            if (begun.Contains(name) && notes.Sizes[name] != size) return Refuse(name);
            if (notes.Sizes.TryGetValue(name, out var noted) && noted == size) return true;
            notes.Sizes[name] = size;
            Save();
            return true;
        }
        // The size stays the same through every reconnection, and at the end all of it is there. It can be more then: a
        // compressed answer is told by its compressed size.
        var expected = notes.Sizes[name];
        return expected == 0 || (progress.Finished ? size >= expected : size == expected) || Refuse(name);
    }
    private bool Refuse(string name) { Mismatch = name; return false; }

    public void NoteResult(string path)
    {
        if (notes.Done.Add(Path.GetFileName(path))) Save();
    }

    // Once the engine has ended: what it left unfinished in the destination, and what it made of a file that did not add up.
    public async Task CleanUpAsync()
    {
        if (Mismatch is not null && PlaceOf(Mismatch) is { } place && notes.Done.RemoveWhere(name => PlaceOf(name) == place) > 0) Save();
        await DeleteUnreportedAsync();
    }
    private async Task DeleteUnreportedAsync()
    {
        foreach (var file in Results().Where(file => !notes.Done.Contains(Path.GetFileName(file))).ToArray()) await DeleteAsync(file);
    }
}
