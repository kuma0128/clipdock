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
    // HDR comes only in codecs some players lack, and looks pale on an ordinary screen: it is for the best quality alone.
    public static string FormatSort(string quality) => quality == "best" ? "lang,quality,res,fps,hdr:12,vcodec:h264,acodec:aac"
        : $"lang,res:{quality},quality,vcodec:h264,fps,hdr:12,acodec:aac";
    // Some sites list the preview pictures of their player among the videos, small enough to be the nearest to 480p.
    private const string NoPicture = "[ext!~='^(jpe?g|png|webp|avif|bmp|svg|mhtml)$']";
    // Up to 1080p a video this computer plays counts more than the largest one: many sites have their largest in HEVC, VP9 or
    // AV1 alone, of which some players show no picture. What plays (see VideoDecoders) comes first unless it is much smaller
    // than the chosen quality. Only what is known to be that: the chosen quality stays the limit, and a preview or a copy with
    // a watermark (TikTok's "download"), which tell no size, do not pass for the video. Otherwise everything is open, as ever.
    public static string FormatChoice(string quality, string playable)
    {
        const string any = $"bv*{NoPicture}+ba/b{NoPicture}";
        var (limit, least) = quality switch { "1080" => (1080, 540), "720" => (720, 480), "480" => (480, 360), _ => (0, 0) };
        if (limit == 0) return any;
        var plays = $"[ext=mp4][vcodec~='^({playable})'][format_note!*=?watermark]";
        // The shorter side is the height, or the width of an upright video.
        return string.Join('/', new[] { ("[aspect_ratio>=1]", "height"), ("[aspect_ratio<1]", "width") }
            .Select(shape => $"{plays}{shape.Item1}[{shape.Item2}>={least}][{shape.Item2}<={limit}]").Select(kind => $"bv*{kind}+ba/b{kind}").Append(any));
    }
    // Title, artist and date for music players. Not the page's address, which can carry a signature, nor its description.
    private static readonly string[] Tags = ["--embed-metadata", .. new[] { "comment", "purl", "description", "synopsis" }.SelectMany(tag => new[] { "--parse-metadata", $":(?P<meta_{tag}>)" })];
    // What becomes of a file that is no MP4. The picture and every sound track, nothing else: cover art, subtitles and fonts
    // have no place in an MP4 and would end the conversion. H.264 as every player and phone shows it: an even width and
    // height (a last odd row or column is cut off) and 8 bits of colour, whatever the original has.
    private const string Conversion = "-map -0 -map 0:V:0? -map 0:a? -vf crop=trunc(iw/2)*2:trunc(ih/2)*2 -c:v libx264 -preset fast -crf 20 -pix_fmt yuv420p " +
        "-c:a aac -b:a 192k -movflags +faststart";
    // The same for FFmpeg itself, as ClipDock runs it on a finished MP4 whose picture this computer can't show. "-map -0"
    // undoes the streams the engine maps first, and is an error where nothing was mapped before.
    public static string[] ConversionArguments => Conversion["-map -0 ".Length..].Split(' ');
    // A post can hold several videos, up to 20 on Instagram, and they are saved together. A channel or a list of hundreds is
    // not what a video page's URL asks for; it ends here instead of filling the disk.
    public const int MaxEntries = 20;

    // Written by FFmpeg in the work folder while it converts or records a live stream; see ConversionProgress.
    public const string ConversionFile = "clipdock.progress";

    public static ProcessStartInfo Create(DownloadRequest input, string tools, string output, string jobId, string? cookieFile = null, IReadOnlyList<string>? delivered = null)
    {
        var request = input.Validated();
        request.ValidateVideoPage();
        if (!Guid.TryParseExact(jobId, "N", out _)) throw new ArgumentException("Invalid job identifier.");
        var work = WorkDirectory(output, jobId);
        // Windows starts no program in a folder with a longer path.
        var far = OperatingSystem.IsWindows() && work.Length > 258;
        var start = new ProcessStartInfo(Path.Combine(tools, AppPaths.Executable("yt-dlp")))
        {
            // stdin is redirected so the caller can close it: the engine must never wait on (or inherit) a console or pipe.
            // The engine works in the work folder and nowhere else. Given as an argument, a name like "%TEMP%" in the path would
            // be taken for a variable.
            WorkingDirectory = far ? "" : work,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        string[] args = ["--ignore-config", "--no-playlist", "--playlist-end", MaxEntries.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--max-downloads", MaxEntries.ToString(System.Globalization.CultureInfo.InvariantCulture), "--no-colors", "--newline", "--progress", "--no-simulate", "--no-quiet",
            "--encoding", "utf-8", "--windows-filenames", "--no-overwrites",
            // A connection that drops (Wi-Fi changing, a laptop waking up) is picked up again for about a minute. Refusals by
            // the site are not repeated, apart from single fragments.
            "--socket-timeout", "30", "--retries", "8", "--fragment-retries", "6", "--retry-sleep", "exp=1:20", "--retry-sleep", "fragment:exp=1:20", "--abort-on-unavailable-fragments",
            // HLS and DASH come in pieces of a few seconds, each with its own wait for the server. Four at once are fewer
            // connections than a browser opens to a site, and save in about a third of the time. See WorkFolder for retries.
            "--concurrent-fragments", "4",
            "--ffmpeg-location", tools, "--js-runtimes", "deno:" + Path.Combine(tools, AppPaths.Executable("deno")),
            "--output", WorkName,
            "--progress-template", "download:CLIPDOCK_PROGRESS %(progress)j",
            "--print", "before_dl:CLIPDOCK_ENTRY %(.{playlist_index,n_entries,playlist_title})j",
            "--print", "before_dl:CLIPDOCK_TITLE %(title)j",
            "--print", "before_dl:CLIPDOCK_SOURCE %(.{playlist_index,id,title,extractor_key,timestamp,filesize,duration,is_live,protocol,format_id,url})j",
            "--print", "before_dl:CLIPDOCK_ADDRESSES %(requested_formats.:.url)j", "--print", "before_dl:CLIPDOCK_NAME %(filename)j", "--print", "before_dl:CLIPDOCK_PARTS %(requested_formats.:.format_id)j",
            "--print", "after_move:CLIPDOCK_FILE %(filepath)j"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (far) { start.ArgumentList.Add("--paths"); start.ArgumentList.Add(work); }
        // Named without its folder, which is the one FFmpeg works in; a path could hold spaces and quotes.
        const string report = "-progress " + ConversionFile;
        if (!far) { start.ArgumentList.Add("--downloader-args"); start.ArgumentList.Add("ffmpeg_o:" + report); }
        string[] formatArgs = request.Format == "mp3"
            ? ["--format", "ba/b" + NoPicture, "--extract-audio", "--audio-format", "mp3", "--audio-quality", "0", .. Tags, .. far ? Array.Empty<string>() : ["--postprocessor-args", "ExtractAudio+ffmpeg_o:" + report]]
            : ["--format", FormatChoice(request.Quality, VideoDecoders.Playable), "--format-sort", FormatSort(request.Quality),
                "--merge-output-format", "mp4", "--recode-video", "mp4", "--postprocessor-args", "VideoConvertor+ffmpeg_o:" + Conversion + (far ? "" : " " + report)];
        foreach (var arg in formatArgs) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--no-plugin-dirs");
        // Videos of the page that were saved by an earlier attempt, by place and id. One with other characters is fetched again and
        // dropped.
        var known = (delivered ?? []).Where(key => key.Length is > 0 and <= 100 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')).ToArray();
        if (known.Length > 0)
            foreach (var arg in new[] { "--parse-metadata", $"pre_process:{WorkStem.Replace(":", "\\:")}:%(clipdock_key)s", "--match-filters", string.Join(" & ", known.Select(key => $"clipdock_key!='{key}'")) }) start.ArgumentList.Add(arg);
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

    // The name in the work folder: the video's place and the end of its id in plain letters, so that a retry finds its files
    // again. Names of pages are alike at the beginning.
    private const string WorkStem = "%(playlist_index|0)s-%(id.-40:)#S", WorkName = WorkStem + ".%(ext)s";

    // The name in the destination: title, the site's id and the job, with the place for one of several videos. Characters
    // Windows does not allow become look-alikes, as yt-dlp writes them.
    public static string ResultName(string title, string id, string job, int place, string extension, string output)
    {
        const string forbidden = "\"*:<>?|/\\", allowed = "＂＊：＜＞？｜⧸⧹";
        static string Limit(string text, int bytes)
        {
            while (System.Text.Encoding.UTF8.GetByteCount(text) > bytes) text = text[..^(text.Length > 1 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]) ? 2 : 1)];
            return text;
        }
        static string Clean(string text, int bytes)
        {
            var letters = new System.Text.StringBuilder();
            foreach (var rune in text.EnumerateRunes())
                if (rune.IsBmp && forbidden.IndexOf((char)rune.Value) is >= 0 and var index) letters.Append(allowed[index]);
                else if (System.Text.Rune.IsWhiteSpace(rune)) letters.Append(' ');
                else if (!System.Text.Rune.IsControl(rune) && rune != System.Text.Rune.ReplacementChar) letters.Append(rune.ToString());
            return Limit(letters.ToString().Trim(), bytes).Trim();
        }
        var rest = $" [{Clean(id, 50)}]-{job[..8]}{(place > 0 ? "-" + place.ToString(System.Globalization.CultureInfo.InvariantCulture) : "")}";
        // Windows refuses paths of 260 characters and more unless it is set up for them: in a deep folder the title gives way.
        var room = OperatingSystem.IsWindows() ? Math.Clamp(255 - Path.GetFullPath(output).Length - 1 - rest.Length - extension.Length, 20, 90) : 90;
        var name = Clean(title, room);
        return (name.Length > 0 ? name : "video") + rest + extension;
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
        // Out of sight in Explorer. A network drive without such attributes saves just the same.
        if (OperatingSystem.IsWindows())
            try { File.SetAttributes(Path.GetDirectoryName(directory)!, File.GetAttributes(Path.GetDirectoryName(directory)!) | FileAttributes.Hidden); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    public static void CleanWorkDirectory(string output, string jobId)
    {
        var directory = new DirectoryInfo(WorkDirectory(output, jobId));
        if (!directory.Exists) return;
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) || directory.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(ClipDock.Core.Localization.Text("一時保存先を削除できません。"));
        directory.Delete(true);
    }

    // Removes work folders no save will use again, once nothing in them has changed for `untouched`: those of `finished`
    // saves whose clean-up failed, and those this copy of ClipDock wrote for an item no longer in `keep` (taken off the list,
    // dropped from the history). Another copy's, or one whose owner can't be told, stays. Only folders named as a job, never
    // through a link, and the folder of work folders itself when it is left empty.
    public static void SweepWorkDirectories(IEnumerable<string> outputs, IReadOnlySet<string> keep, IReadOnlySet<string> finished, TimeSpan untouched)
    {
        var every = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var output in outputs)
        {
            try
            {
                var root = new DirectoryInfo(Path.Combine(Path.GetFullPath(output), ".clipdock-work"));
                if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var folder in root.EnumerateDirectories())
                {
                    if (!Guid.TryParseExact(folder.Name, "N", out _) || keep.Contains(folder.Name)) continue;
                    if (!finished.Contains(folder.Name) && !WorkFolder.IsOwnedHere(folder.FullName)) continue;
                    var touched = folder.EnumerateFileSystemInfos("*", every).Select(entry => entry.LastWriteTimeUtc).Append(folder.LastWriteTimeUtc).Max();
                    if (DateTime.UtcNow - touched < untouched) continue;
                    try { CleanWorkDirectory(output, folder.Name); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (!root.EnumerateFileSystemInfos().Any()) root.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        }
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

// TotalBytes: the size of the whole file as the site tells it, also when a file is continued; 0 when it does not.
// InPieces: a segmented video (HLS, DASH), whose size is only estimated.
public sealed record DownloadProgress(double Percent, double BytesPerSecond, double? SecondsRemaining, bool Finished, string FileName = "",
    long TotalBytes = 0, bool InPieces = false)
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
            var exact = total is > 0 and < long.MaxValue ? (long)total : 0;
            if (total <= 0) total = Number("total_bytes_estimate");
            var done = root.TryGetProperty("status", out var status) && status.GetString() == "finished";
            var filename = root.TryGetProperty("filename", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "";
            return new DownloadProgress(total > 0 ? Math.Clamp(Number("downloaded_bytes") / total * 100, 0, 100) : 0,
                Number("speed"), Number("eta") > 0 ? Number("eta") : null, done, filename,
                exact, root.TryGetProperty("fragment_count", out _) || root.TryGetProperty("fragment_index", out _));
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}

// How far FFmpeg is with a conversion, which the engine itself says nothing about: the seconds that are done, and how many of
// them it does in one (0: not known).
public sealed record ConversionProgress(double Seconds, double Speed)
{
    public static ConversionProgress? Read(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // The newest report is at the end, a few hundred characters long.
            stream.Seek(-Math.Min(stream.Length, 2000), SeekOrigin.End);
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Reports of "name=value" lines, each closed by a line "progress=...".
    public static ConversionProgress? Parse(string text)
    {
        var end = text.LastIndexOf("progress=", StringComparison.Ordinal);
        if (end < 0) return null;
        double Last(string name)
        {
            var at = text.LastIndexOf(name, end, StringComparison.Ordinal);
            return at >= 0 && double.TryParse(text[(at + name.Length)..].Split('\n')[0].Trim().TrimEnd('x'), System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : 0;
        }
        var seconds = Last("out_time_us=") / 1_000_000;
        return seconds > 0 ? new(seconds, Math.Max(0, Last("speed="))) : null;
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
    // The places began anew: a feed of pages with several videos each. How many there are in all is not known.
    public bool SeveralLists { get; private set; }
    private bool started;

    public void StartEntry(string json)
    {
        try
        {
            using var value = JsonDocument.Parse(json);
            if (value.RootElement.ValueKind != JsonValueKind.Object) return;
            int Number(string key) => value.RootElement.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : 1;
            var entry = Math.Clamp(Number("playlist_index"), 1, 1000);
            SeveralLists |= started && entry <= Entry;
            (Entry, started) = (entry, true);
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
