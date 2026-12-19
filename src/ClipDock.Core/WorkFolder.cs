using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClipDock.Core;

// What the engine tells about the video it is about to fetch. ByPlaceOnly: the page gives its videos no id, "page-2" is just
// the second one. Dated: the site told a date or a size, so that another file under the same name would be noticed.
// Stem: its file name in the work folder without endings, made of its place and id.
public sealed record VideoSource(string Title, string Id, int Place, string Stem, bool ByPlaceOnly, bool Dated, string Details, IReadOnlyList<string> Addresses, double Duration);

// The folder in which one save is made, inside the destination. The engine works only here. A finished video is checked and
// then moved to the destination, where ClipDock never deletes or overwrites anything.
//
// A retry starts with what the last attempt left here, and the engine believes any file it finds: a half-converted MP3
// counts as finished, the beginning of one file is continued with the rest of another, a transfer that was cut short
// counts as complete. Notes taken during an attempt tell where each video came from and how large each file is. Only what
// they show to be the same file, whole or a true beginning of it, is used again; an attempt in which a file does not add up
// is thrown away.
public sealed class WorkFolder
{
    private const string NotesFile = "clipdock.json", PartEnding = ".part", AsideFolder = "aside";

    private sealed record Notes
    {
        // File name → size of the whole file; 0 for one that comes in pieces or whose size the site does not tell.
        public Dictionary<string, long> Sizes { get; set; } = [];
        // File name without endings → what it was fetched from, as a checksum: addresses can hold keys.
        public Dictionary<string, string> Sources { get; set; } = [];
        // Finished by the engine, not yet in the destination.
        public List<Finished> Finished { get; set; } = [];
        // In the destination.
        public List<Delivered> Delivered { get; set; } = [];
        // The engine's process and when it started, as process numbers are used again. Ended: it was seen to end.
        public int Engine { get; set; }
        public long EngineStart { get; set; }
        public bool Ended { get; set; } = true;
        public DateTimeOffset Begun { get; set; } = DateTimeOffset.UtcNow;
        // The copy of ClipDock whose history names this save (see Owner); empty from versions before 1.0.11.
        public string Owner { get; set; } = "";
    }

    // Tells this copy of ClipDock, with its own settings and history, from another saving to the same folder: another
    // account, another computer (perhaps with the same user name) on a network or synced folder, or a run of the checks
    // with a data folder of its own. A random name kept in the data folder.
    public static string Owner
    {
        get
        {
            lock (OwnerGate)
            {
                var data = Path.GetFullPath(AppPaths.Data);
                if (owner is { } known && known.Data == data) return known.Name;
                var file = Path.Combine(data, "owner");
                var name = "";
                try
                {
                    if (File.Exists(file)) name = File.ReadAllText(file).Trim();
                    if (!Guid.TryParseExact(name, "N", out _))
                    {
                        name = Guid.NewGuid().ToString("N");
                        Directory.CreateDirectory(data);
                        File.WriteAllText(file, name);
                    }
                }
                // Without a name that lasts, folders are noted as nobody's and never swept.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
                owner = (data, name);
                return name;
            }
        }
    }
    private static readonly object OwnerGate = new();
    private static (string Data, string Name)? owner;

    // A work folder this copy wrote, though perhaps no longer in its history.
    public static bool IsOwnedHere(string directory) => Read(directory) is { Owner.Length: > 0 } notes && notes.Owner == Owner;
    // Key: the stem of a video with an id of its own, otherwise empty. Address: a checksum of the complete addresses.
    private sealed record Finished(string File, long Size, string Key, string Address, string Name, int Place, double Duration, bool SizeKnown);
    private sealed record Delivered(string Key, string Address, string File, int Place);
    // By place and id, as some sites give all videos of a post the same id; without an id by the whole address. What is taken
    // for another video by mistake is there twice, the other way round one would be missing.
    private static bool SameVideo(Delivered result, Finished file) => file.Key.Length > 0 ? result.Key == file.Key : result.Address == file.Address;

    // After that a retry starts over: the longer ago, the likelier a site replaced a file in a way that cannot be told.
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(12);

    private readonly string output;
    private readonly string job;
    private Notes notes;
    // Files kept from an earlier attempt: whole ones, and beginnings the engine will continue.
    private readonly HashSet<string> whole = [], begun = [];
    private readonly HashSet<string> seen = [], inPieces = [];
    private Dictionary<string, long>? asideSizes;
    private Dictionary<string, string>? asideSources;
    // Announced in this attempt: stem → address; and those the engine did not finish.
    private readonly Dictionary<string, string> announced = [], unfinished = [];
    private VideoSource? current;
    private string currentAddress = "";

    private WorkFolder(string directory, string output, string job, Notes notes)
    {
        Location = directory;
        this.output = output;
        this.job = job;
        this.notes = notes;
    }

    public string Location { get; }
    // The file that does not add up: another one than was begun, or not all of it. Null while all is well.
    public string? Mismatch { get; private set; }
    // Something from an earlier attempt is being used, and the site has told what it has now.
    public bool BuiltOnEarlier => current is not null && (whole.Count > 0 || begun.Count > 0);
    public bool Progressed => seen.Count > 0;
    // Videos of this save that are in the destination, in the page's order.
    public IReadOnlyList<string> Results => [.. notes.Delivered.OrderBy(result => result.Place).Select(result => result.File)];
    // The one video that is no part of a list is in the destination: there is nothing left to fetch.
    public bool IsDone => notes.Delivered.Any(result => result.Place == 0 && File.Exists(result.File));
    // Videos the engine announced in this attempt and did not finish, and whether an earlier attempt delivered each of them.
    public int Unfinished => unfinished.Count;
    public bool UnfinishedAreDelivered => unfinished.All(video => notes.Delivered.Any(result => result.Key == video.Key || result.Address == video.Value));
    // How many of the page's videos that is.
    public int Places => notes.Delivered.DistinctBy(result => result.Place).Count();
    // So that the engine can pass them over. Not those that only a place on the page names.
    public IReadOnlyList<string> DeliveredKeys => [.. notes.Delivered.Select(result => result.Key).Where(key => key.Length > 0)];

    // fromScratch: nothing from an earlier attempt is used. It is put aside, and comes back if the site does not answer.
    public static async Task<WorkFolder> OpenAsync(string output, string jobId, bool fromScratch = false)
    {
        var directory = DownloadPlan.WorkDirectory(output, jobId);
        var notes = Read(directory);
        if (notes is not null) EndEngine(notes);
        var folder = new WorkFolder(directory, Path.GetFullPath(output), jobId[..8], notes ?? new Notes());
        notes = folder.notes;
        notes.Owner = Owner;
        // After a power cut the end of a file can be missing although its size is right.
        var cutOff = !notes.Ended && notes.EngineStart < (DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).UtcTicks;
        var stale = cutOff || (DateTimeOffset.UtcNow - notes.Begun).Duration() > Fresh;
        var aside = Path.Combine(directory, AsideFolder);
        if (fromScratch && !stale && notes.Sizes.Count > 0)
        {
            await DeleteAsync(aside);
            Directory.CreateDirectory(aside);
            (folder.asideSizes, folder.asideSources) = (notes.Sizes, notes.Sources);
            (notes.Sizes, notes.Sources) = ([], []);
            foreach (var path in Directory.EnumerateFiles(directory).Where(path => Path.GetFileName(path) != NotesFile).ToArray())
                if (folder.asideSizes.ContainsKey(Whole(Path.GetFileName(path)))) File.Move(path, Path.Combine(aside, Path.GetFileName(path)));
        }
        // A delivery that was noted but never happened, as after a crash. A result the user renamed or deleted since stays noted,
        // unless nothing at all is left of this save.
        notes.Delivered.RemoveAll(result => !File.Exists(result.File) && notes.Finished.Any(file => SameVideo(result, file) && File.Exists(Path.Combine(directory, file.File))));
        if (notes.Delivered.All(result => !File.Exists(result.File))) notes.Delivered.Clear();
        if (stale || fromScratch) (notes.Sizes, notes.Sources, notes.Finished, notes.Begun) = ([], [], [], DateTimeOffset.UtcNow);
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).ToArray())
            if (!(fromScratch && path == aside) && !folder.Keep(path)) await DeleteAsync(path);
        folder.Save();
        return folder;
    }

    private static string Whole(string name) => name.EndsWith(PartEnding, StringComparison.Ordinal) ? name[..^PartEnding.Length] : name;

    private static Notes? Read(string directory)
    {
        try
        {
            var notes = JsonSerializer.Deserialize<Notes>(File.ReadAllText(Path.Combine(directory, NotesFile)));
            return notes is { Sizes: not null, Sources: not null, Finished: not null, Delivered: not null } &&
                notes.Finished.All(file => file is { File: not null, Key: not null, Address: not null, Name: not null }) &&
                notes.Delivered.All(file => file is { File: not null, Key: not null, Address: not null }) && notes.Sources.Values.All(source => source is not null) ? notes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // In one step, so that a crash never leaves half of it. Without notes a retry starts over, which is slower but safe.
    private void Save()
    {
        try
        {
            var file = Path.Combine(Location, NotesFile);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(notes));
            File.Move(file + ".tmp", file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ClipDock may have ended without its engine (on the Mac; see EngineJob). It would go on writing to the same files.
    private static void EndEngine(Notes notes)
    {
        if (notes.Engine == 0 || notes.Ended) return;
        try
        {
            using var engine = Process.GetProcessById(notes.Engine);
            if (engine.StartTime.ToUniversalTime().Ticks != notes.EngineStart) return;
            engine.Kill(true);
            engine.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }
    public void EngineStarted(Process engine)
    {
        try { (notes.Engine, notes.EngineStart, notes.Ended) = (engine.Id, engine.StartTime.ToUniversalTime().Ticks, false); Save(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* It has ended already. */ }
    }

    private bool Keep(string path)
    {
        var name = Path.GetFileName(path);
        if (Directory.Exists(path)) return false;
        if (name == NotesFile) return true;
        var length = new FileInfo(path).Length;
        if (notes.Finished.Any(file => file.File == name && file.Size == length)) return true;
        if (notes.Sizes.TryGetValue(name, out var size) && size > 0 && length == size) { whole.Add(name); return true; }
        if (!name.EndsWith(PartEnding, StringComparison.Ordinal)) return false;
        name = Whole(name);
        if (!notes.Sizes.TryGetValue(name, out size) || size <= 0 || length == 0 || length > size) return false;
        if (length == size)
        {
            // Complete, and stopped before it got its name. Asked for the rest, a site answers with an error.
            var finished = Path.Combine(Location, name);
            if (File.Exists(finished)) return false;
            File.Move(path, finished);
            whole.Add(name);
            return true;
        }
        begun.Add(name);
        return true;
    }

    // Only ever for something inside the work folder. An engine that was just stopped lets go of its files a moment later. What
    // cannot be deleted stops the save: building on it could end in a broken video.
    private static async Task DeleteAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                // A link is removed itself, never what it leads to.
                else if (Directory.Exists(path)) Directory.Delete(path, !new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 15) { await Task.Delay(200); }
        }
    }

    private static string Sum(params IEnumerable<string> parts) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..24];

    // The engine is about to fetch this video. False when the files it would find under that name are not from there.
    public bool AcceptsSource(VideoSource video)
    {
        (current, currentAddress) = (video, Sum(video.Addresses));
        unfinished[video.Stem] = currentAddress;
        // A feed of pages can hold two pages of the same name, and each has a second video.
        if (!announced.TryAdd(video.Stem, currentAddress) && announced[video.Stem] != currentAddress) return Refuse(video.Stem);
        // Hosts and queries change from visit to visit, and folders can hold keys. The file's name stays; without an id of the
        // video it takes the whole path to tell it.
        var paths = video.Addresses.Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.AbsolutePath : address)
            .Select(path => video.ByPlaceOnly ? path : path[(path.LastIndexOf('/') + 1)..]);
        var source = Sum(paths.Prepend(video.Details));
        var kept = whole.Concat(begun).FirstOrDefault(name => name.StartsWith(video.Stem + ".", StringComparison.Ordinal));
        // Nothing would tell that another file is behind the same place by now.
        var untold = video.ByPlaceOnly && !video.Dated;
        if (kept is not null && (untold || !notes.Sources.TryGetValue(video.Stem, out var before) || before != source)) return Refuse(kept);
        notes.Sources[video.Stem] = source;
        Save();
        return true;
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

    // The engine has finished the video it announced last, as this file in the work folder.
    public void EngineFinished(string path)
    {
        var file = Path.Combine(Location, Path.GetFileName(path));
        if (Mismatch is not null || !File.Exists(file)) return;
        if (current is null || !Path.GetFileName(file).StartsWith(current.Stem + ".", StringComparison.Ordinal)) { Refuse(Path.GetFileName(file)); return; }
        unfinished.Remove(current.Stem);
        // Its size was told, and all of it came; or it came in pieces, which the engine counts itself.
        var tracks = notes.Sizes.Where(entry => entry.Key.StartsWith(current.Stem + ".", StringComparison.Ordinal)).ToArray();
        var told = tracks.Length > 0 && tracks.All(entry => entry.Value > 0 || inPieces.Contains(entry.Key));
        var name = DownloadPlan.ResultName(current.Title, current.Id, job, current.Place, Path.GetExtension(file), output);
        notes.Finished.RemoveAll(other => other.File == Path.GetFileName(file));
        // An MP4 as it came tells itself whether all of it is there, and pages can be wrong about the length.
        var duration = Path.GetExtension(file) == ".mp4" && notes.Sizes.ContainsKey(Path.GetFileName(file)) ? 0 : current.Duration;
        notes.Finished.Add(new(Path.GetFileName(file), new FileInfo(file).Length, current.ByPlaceOnly ? "" : current.Stem, currentAddress, name, current.Place, duration, told));
        Save();
    }

    // Once the engine has ended: checks each finished video and moves it to the destination. False when one is no video or not
    // all of one. It is fetched anew then; the others are delivered.
    // check: file, whether its size was told and all of it came, and the length the site told; see MediaCheck.
    // fit: makes a checked file ready for the destination, as by converting it; a cancellation ends the delivery.
    public async Task<bool> DeliverAsync(Func<string, bool, double, Task<bool>> check, Func<string, Task>? fit = null)
    {
        notes.Ended = true;
        Save();
        var good = true;
        foreach (var file in notes.Finished.ToArray())
        {
            var path = Path.Combine(Location, file.File);
            if (File.Exists(path))
            {
                if (!await check(path, file.SizeKnown, file.Duration))
                {
                    good = Refuse(file.File);
                    foreach (var name in notes.Sizes.Keys.Where(name => name.StartsWith(Path.GetFileNameWithoutExtension(file.File) + ".", StringComparison.Ordinal)).ToArray()) notes.Sizes.Remove(name);
                }
                // Already there: a video without an id of its own is fetched again by a retry, maybe from another address.
                else if (!notes.Delivered.Any(result => SameVideo(result, file)))
                {
                    if (fit is not null) await fit(path);
                    if (!await IsDeliveredAsync(path, file.Place)) await MoveAsync(path, file);
                    else await DeleteAsync(path);
                }
                else await DeleteAsync(path);
            }
            notes.Finished.Remove(file);
            Save();
        }
        return good;
    }

    // The very same file from the same place on the page.
    private async Task<bool> IsDeliveredAsync(string path, int place)
    {
        foreach (var other in notes.Delivered.Where(result => result.Place == place))
            if (await SameContentsAsync(path, other.File)) return true;
        return false;
    }
    private static async Task<bool> SameContentsAsync(string path, string other)
    {
        try
        {
            if (!File.Exists(other) || new FileInfo(other).Length != new FileInfo(path).Length) return false;
            await using var one = File.OpenRead(path);
            await using var two = File.OpenRead(other);
            return Convert.ToHexString(await SHA256.HashDataAsync(one)) == Convert.ToHexString(await SHA256.HashDataAsync(two));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task MoveAsync(string path, Finished file)
    {
        // Once noted as delivered it is never fetched again, so it must survive a power cut.
        try { using var written = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete); RandomAccess.FlushToDisk(written); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        for (int copy = 1, attempt = 1; ;)
        {
            var target = Path.Combine(output, copy == 1 ? file.Name : $"{Path.GetFileNameWithoutExtension(file.Name)} ({copy}){Path.GetExtension(file.Name)}");
            var delivered = new Delivered(file.Key, file.Address, target, file.Place);
            // Delivered before ClipDock ended without a word and lost its notes.
            if (await SameContentsAsync(path, target)) { notes.Delivered.Add(delivered); await DeleteAsync(path); return; }
            if (File.Exists(target) || Directory.Exists(target)) { copy++; continue; }
            // Noted first, so that a crash right after the move does not make a retry fetch it again.
            notes.Delivered.Add(delivered);
            Save();
            try { File.Move(path, target, overwrite: false); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Delivered.Remove(delivered);
                Save();
                // Somebody else took the name in the meantime, or a virus scanner is still reading the new file.
                if (File.Exists(target) || Directory.Exists(target)) continue;
                if (attempt++ >= 15) throw;
                await Task.Delay(200);
            }
        }
    }

    // Ends an attempt that started from scratch: the earlier files are gone for good once the site sent something new, and come
    // back when it did not.
    public async Task SettleAsync()
    {
        if (asideSizes is null) return;
        var aside = Path.Combine(Location, AsideFolder);
        if (!Progressed)
        {
            foreach (var path in Directory.EnumerateFiles(aside).ToArray()) File.Move(path, Path.Combine(Location, Path.GetFileName(path)), true);
            (notes.Sizes, notes.Sources) = (asideSizes, asideSources!);
            Save();
        }
        await DeleteAsync(aside);
        asideSizes = null;
    }
}
