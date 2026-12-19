using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ClipDock.Core;

// Whether a finished file is what it is called. A site can send an error or sign-in page with success, and a transfer
// whose size was never told can end early without anyone noticing.
public static class MediaCheck
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    // sizeKnown: the site told how much there is and all of it came, so only its kind is in question. Otherwise the end is
    // looked at as well, and the length against the one the site told (0: none).
    // Only local files are read: what a site sent could name addresses to be opened. When the check itself cannot run, the
    // engine's word counts, as it fetched the file without an error.
    public static async Task<bool> IsCompleteAsync(string tools, string file, bool audio, bool sizeKnown, double toldSeconds)
    {
        if (await RunAsync(Path.Combine(tools, AppPaths.Executable("ffprobe")),
            ["-v", "error", "-protocol_whitelist", "file", "-show_entries", "stream=codec_type:format=duration,format_name", "-of", "json", file]) is not { } probe) return true;
        if (probe.Exit != 0) return false;
        double seconds;
        string?[] kinds;
        try
        {
            using var json = JsonDocument.Parse(probe.Output);
            kinds = json.RootElement.TryGetProperty("streams", out var streams) ? streams.EnumerateArray().Select(s => s.TryGetProperty("codec_type", out var kind) ? kind.GetString() : null).ToArray() : [];
            if (!kinds.Contains("audio") && (audio || !kinds.Contains("video"))) return false;
            var hasFormat = json.RootElement.TryGetProperty("format", out var format);
            // A picture counts as a video of one frame.
            if (hasFormat && format.TryGetProperty("format_name", out var name) && name.GetString() is { } kind && (kind.EndsWith("_pipe", StringComparison.Ordinal) || kind.StartsWith("image2", StringComparison.Ordinal))) return false;
            seconds = hasFormat && format.TryGetProperty("duration", out var length) &&
                double.TryParse(length.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
        // The same after it was converted.
        if (!kinds.Contains("audio") && seconds is > 0 and < 0.1) return false;
        // A file without a length (some live recordings) can still be played.
        if (sizeKnown) return true;
        if (IsCutMp4(file) || toldSeconds > 0 && seconds > 0 && seconds < toldSeconds * 0.9 - 2) return false;
        // Other kinds tell the length at the beginning; when the end is missing, reading it fails.
        return await RunAsync(Path.Combine(tools, AppPaths.Executable("ffmpeg")), ["-v", "error", "-nostdin", "-protocol_whitelist", "file", "-sseof", "-3", "-i", file, "-f", "null", "-"]) is not { } end ||
            end.Exit == 0 && !end.Errors.Contains("partial file", StringComparison.OrdinalIgnoreCase) && !end.Errors.Contains("ended prematurely", StringComparison.OrdinalIgnoreCase);
    }

    // The codec of the first picture, as FFmpeg names it, and the length; null for a file without a picture or one that can't
    // be read.
    public static async Task<(string Codec, double Seconds)?> VideoAsync(string tools, string file)
    {
        if (await RunAsync(Path.Combine(tools, AppPaths.Executable("ffprobe")),
            ["-v", "error", "-protocol_whitelist", "file", "-select_streams", "V:0", "-show_entries", "stream=codec_name:format=duration", "-of", "json", file]) is not { Exit: 0 } probe) return null;
        try
        {
            using var json = JsonDocument.Parse(probe.Output);
            var codec = json.RootElement.TryGetProperty("streams", out var streams) ? streams.EnumerateArray().Select(s => s.TryGetProperty("codec_name", out var name) ? name.GetString() : null).FirstOrDefault() : null;
            var seconds = json.RootElement.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var length) &&
                double.TryParse(length.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
            return codec is null ? null : (codec, seconds);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    // An MP4 is a row of boxes, each with its size in front. FFmpeg says nothing when the last one is cut short. What follows
    // the boxes it knows is left alone: files with something added at the end play well.
    public static bool IsCutMp4(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            var head = new byte[16];
            for (long at = 0; at + 8 <= stream.Length;)
            {
                stream.Position = at;
                var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (Encoding.Latin1.GetString(head, 4, 4) is not ("ftyp" or "moov" or "mdat" or "free" or "skip" or "wide" or "moof" or "mfra" or "sidx" or "ssix" or "styp" or "emsg" or "prft" or "meta" or "uuid")) return false;
                long size = BinaryPrimitives.ReadUInt32BigEndian(head);
                if (size == 1 && read == head.Length) size = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(8));
                // 0: up to the end of the file.
                if (size < 8) return false;
                if (size > stream.Length - at) return true;
                at += size;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Null: it did not start, took too long or ended without a word, as when something else ended it.
    private static async Task<(int Exit, string Output, string Errors)?> RunAsync(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try { process.Start(); } catch (System.ComponentModel.Win32Exception) { return null; }
        EngineJob.Add(process);
        try { process.StandardInput.Close(); } catch (IOException) { }
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(Limit);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            return null;
        }
        var (text, words) = (await output, await errors);
        return process.ExitCode != 0 && string.IsNullOrWhiteSpace(words) ? null : (process.ExitCode, text, words);
    }
}
