using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ClipDock.Core;

public static class DownloadPlan
{
    // yt-dlp's default order (lang,quality,res,fps,hdr:12,vcodec,…,acodec,…) with only the codec preferences changed.
    // A chosen quality goes first: the best picture up to it or, when the site only has larger ones, the nearest. yt-dlp
    // measures "res" along the shorter side, so 1080p is 1920 x 1080 or, held upright, 1080 x 1920; the height alone would
    // leave an upright video 608 pixels wide.
    public static string FormatSort(string quality) => quality == "best" ? "lang,quality,res," + Preferences : $"lang,res:{quality},quality," + Preferences;
    private const string Preferences = "fps,hdr:12,vcodec:h264,acodec:aac";
    // Title, artist and date for music players. Not the page's address, which can carry a signature, nor its description.
    private static readonly string[] Tags = ["--embed-metadata", .. new[] { "comment", "purl", "description", "synopsis" }.SelectMany(tag => new[] { "--parse-metadata", $":(?P<meta_{tag}>)" })];
    // A post can hold several videos, up to 20 on Instagram, and they are saved together. A channel or a list of hundreds is
    // not what a video page's URL asks for; it ends here instead of filling the disk.
    public const int MaxEntries = 20;

    public static ProcessStartInfo Create(DownloadRequest input, string tools, string output, string jobId, string? cookieFile = null)
    {
        var request = input.Validated();
        request.ValidateVideoPage();
        if (!Guid.TryParseExact(jobId, "N", out _)) throw new ArgumentException("Invalid job identifier.");
        var start = new ProcessStartInfo(Path.Combine(tools, AppPaths.Executable("yt-dlp")))
        {
            // stdin is redirected so the caller can close it: the engine must never wait on (or inherit) a console or pipe.
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        string[] args = ["--ignore-config", "--no-playlist", "--playlist-end", MaxEntries.ToString(System.Globalization.CultureInfo.InvariantCulture), "--no-colors", "--newline", "--progress", "--no-simulate", "--no-quiet",
            "--encoding", "utf-8", "--windows-filenames", "--trim-filenames", "160", "--no-overwrites",
            // A connection that drops (Wi-Fi changing, a laptop waking up) is picked up again for about a minute. Refusals by
            // the site are not repeated, apart from single fragments.
            "--socket-timeout", "30", "--retries", "8", "--fragment-retries", "6", "--retry-sleep", "exp=1:20", "--retry-sleep", "fragment:exp=1:20", "--abort-on-unavailable-fragments",
            // HLS and DASH come in pieces of a few seconds, each with its own wait for the server. Four at once are fewer
            // connections than a browser opens to a site, and save in about a third of the time. See DiscardPartlyJoined.
            "--concurrent-fragments", "4",
            "--ffmpeg-location", tools, "--js-runtimes", "deno:" + Path.Combine(tools, AppPaths.Executable("deno")),
            "--paths", Path.GetFullPath(output), "--paths", "temp:" + WorkDirectory(output, jobId), "--output", $"{FileName(jobId, WorkDirectory(output, jobId))}.%(ext)s",
            "--progress-template", "download:CLIPDOCK_PROGRESS %(progress)j",
            "--print", "before_dl:CLIPDOCK_ENTRY %(.{playlist_index,n_entries,playlist_title})j",
            "--print", "before_dl:CLIPDOCK_TITLE %(title)j", "--print", "before_dl:CLIPDOCK_PARTS %(requested_formats.:.format_id)j",
            "--print", "after_move:CLIPDOCK_FILE %(filepath)j"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        string[] formatArgs = request.Format == "mp3"
            ? ["--format", "ba/b", "--extract-audio", "--audio-format", "mp3", "--audio-quality", "0", .. Tags]
            : ["--format", "bv*+ba/b", "--format-sort", FormatSort(request.Quality),
                "--merge-output-format", "mp4", "--recode-video", "mp4",
                "--postprocessor-args", "VideoConvertor+ffmpeg_o:-c:v libx264 -preset fast -crf 20 -c:a aac -b:a 192k -movflags +faststart"];
        foreach (var arg in formatArgs) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--no-plugin-dirs");
        if (request.UseLogin && cookieFile is not null)
        {
            if (!Path.IsPathFullyQualified(cookieFile)) throw new ArgumentException("Invalid session file path.");
            start.ArgumentList.Add("--cookies"); start.ArgumentList.Add(cookieFile);
        }
        if (request.Referer.Length > 0) { start.ArgumentList.Add("--referer"); start.ArgumentList.Add(request.Referer); }
        if (request.UserAgent.Length > 0) { start.ArgumentList.Add("--user-agent"); start.ArgumentList.Add(request.UserAgent); }
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(request.Url);
        return start;
    }

    // Title, the site's id and the job, with the position for one of several videos: sites tell those apart only at the end of
    // the title and id, which the limits cut off, and videos of the same name are skipped as already saved. The limits add up
    // to less than --trim-filenames, so the end that keeps names apart is never cut.
    // Windows refuses paths of 260 characters and more unless it is set up for them: in a deep folder the title gives way,
    // leaving room for the engine's own endings (".f137.mp4.part-Frag1234.part").
    private static string FileName(string jobId, string work)
    {
        const int rest = 2 + 50 + 2 + 8 + 5, endings = 30;
        var title = OperatingSystem.IsWindows() ? Math.Clamp(259 - work.Length - 1 - endings - rest, 20, 90) : 90;
        return $"%(title).{title}B [%(id).50B]-{jobId[..8]}%(playlist_index&-{{}}|)s";
    }

    public static string WorkDirectory(string output, string jobId)
    {
        if (!Guid.TryParseExact(jobId, "N", out _)) throw new ArgumentException("Invalid job identifier.");
        return Path.Combine(Path.GetFullPath(output), ".clipdock-work", jobId);
    }

    public static void PrepareWorkDirectory(string output, string jobId)
    {
        var directory = WorkDirectory(output, jobId);
        foreach (var path in new[] { Path.GetDirectoryName(directory)!, directory })
        {
            var info = new DirectoryInfo(path);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(ClipDock.Core.Localization.Text("一時保存先を使用できません。"));
            info.Create();
        }
        DiscardPartlyJoined(directory);
        if (OperatingSystem.IsWindows()) File.SetAttributes(Path.GetDirectoryName(directory)!, File.GetAttributes(Path.GetDirectoryName(directory)!) | FileAttributes.Hidden);
    }

    // A segmented video is joined piece by piece into "<name>.part", and "<name>.ytdl" notes how far that got. With several
    // pieces fetched at once the note can count pieces that had arrived but were not joined yet. Resuming from it leaves them
    // out of the video without a word, so joining starts anew. Pieces that are there ("<name>.part-Frag7") are used again,
    // and a file that comes in one piece has no such note and continues where it stopped.
    private static void DiscardPartlyJoined(string directory)
    {
        foreach (var note in Directory.EnumerateFiles(directory, "*.ytdl"))
        {
            // The note goes last: as long as it is there, this is done again. A failure stops the save rather than risk a gap.
            File.Delete(note[..^".ytdl".Length] + ".part");
            File.Delete(note);
        }
    }

    public static void CleanWorkDirectory(string output, string jobId)
    {
        var directory = new DirectoryInfo(WorkDirectory(output, jobId));
        if (!directory.Exists) return;
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) || directory.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(ClipDock.Core.Localization.Text("一時保存先を削除できません。"));
        directory.Delete(true);
    }

    public static bool IsOutputFile(string? file, string? directory, string format = "mp4")
    {
        // Both values can come from engine output or an old history file; anything malformed is simply "not ours".
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(directory) || format is not ("mp4" or "mp3")) return false;
        try
        {
            return Path.GetExtension(file).Equals("." + format, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFullPath(file).StartsWith(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }
}

public sealed record DownloadProgress(double Percent, double BytesPerSecond, double? SecondsRemaining, bool Finished, string FileName = "")
{
    public static DownloadProgress? Parse(string line)
    {
        const string prefix = "CLIPDOCK_PROGRESS ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        try
        {
            using var json = JsonDocument.Parse(line[prefix.Length..]);
            var root = json.RootElement;
            double Number(string key) => root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var n) && double.IsFinite(n) ? n : 0;
            var total = Number("total_bytes");
            if (total <= 0) total = Number("total_bytes_estimate");
            var done = root.TryGetProperty("status", out var status) && status.GetString() == "finished";
            var filename = root.TryGetProperty("filename", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "";
            return new DownloadProgress(total > 0 ? Math.Clamp(Number("downloaded_bytes") / total * 100, 0, 100) : 0,
                Number("speed"), Number("eta") > 0 ? Number("eta") : null, done, filename);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}

public sealed class DownloadProgressTracker
{
    private readonly HashSet<string> finished = [];
    private int partCount = 1;
    private int unnamedPart;
    private bool lastFinished;
    private double highest;

    // The video being saved and how many the page holds; a page with one video is 1 of 1.
    public int Entry { get; private set; } = 1;
    public int Entries { get; private set; } = 1;
    public string EntriesTitle { get; private set; } = "";

    public void StartEntry(string json)
    {
        try
        {
            using var value = JsonDocument.Parse(json);
            if (value.RootElement.ValueKind != JsonValueKind.Object) return;
            int Number(string key) => value.RootElement.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : 1;
            Entry = Math.Clamp(Number("playlist_index"), 1, 1000);
            Entries = Math.Clamp(Number("n_entries"), Entry, 1000);
            EntriesTitle = "";
            finished.Clear(); partCount = 1; unnamedPart = 0; lastFinished = false;
            if (value.RootElement.TryGetProperty("playlist_title", out var title) && title.ValueKind == JsonValueKind.String) EntriesTitle = title.GetString()!;
        }
        // InvalidOperationException: a title cut in the middle of an emoji. The video goes by its own title then.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
    }

    public void SetParts(string json)
    {
        try
        {
            using var value = JsonDocument.Parse(json);
            if (value.RootElement.ValueKind == JsonValueKind.Array) partCount = Math.Clamp(value.RootElement.GetArrayLength(), 1, 16);
        }
        catch (JsonException) { }
    }
    public DownloadProgress Apply(DownloadProgress progress)
    {
        if (!progress.Finished && lastFinished && progress.FileName.Length == 0) unnamedPart++;
        var key = progress.FileName.Length > 0 ? progress.FileName : unnamedPart.ToString();
        if (progress.Finished) finished.Add(key);
        var fraction = Math.Clamp((finished.Count + (finished.Contains(key) ? 0 : progress.Percent / 100)) / partCount, 0, 1);
        highest = Math.Max(highest, Math.Clamp((Entry - 1 + fraction) / Entries * 95, 0, 95));
        lastFinished = progress.Finished;
        // The time left is the engine's for the file it is fetching: the picture first, then the much smaller sound.
        return progress with { Percent = highest, Finished = finished.Count >= partCount, SecondsRemaining = progress.Finished ? null : progress.SecondsRemaining };
    }
}
