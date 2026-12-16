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
    // Only local files are read: what a site sent could name addresses to be opened.
    public static async Task<bool> IsCompleteAsync(string tools, string file, bool audio, bool sizeKnown, double toldSeconds)
    {
        var (exit, text, _) = await RunAsync(Path.Combine(tools, AppPaths.Executable("ffprobe")),
            ["-v", "error", "-protocol_whitelist", "file", "-show_entries", "stream=codec_type:format=duration,format_name", "-of", "json", file]);
        if (exit != 0) return false;
        double seconds;
        try
        {
            using var json = JsonDocument.Parse(text);
            var kinds = json.RootElement.TryGetProperty("streams", out var streams) ? streams.EnumerateArray().Select(s => s.TryGetProperty("codec_type", out var kind) ? kind.GetString() : null).ToArray() : [];
            if (!kinds.Contains("audio") && (audio || !kinds.Contains("video"))) return false;
            var hasFormat = json.RootElement.TryGetProperty("format", out var format);
            // A picture counts as a video of one frame.
            if (hasFormat && format.TryGetProperty("format_name", out var name) && name.GetString() is { } kind && (kind.EndsWith("_pipe", StringComparison.Ordinal) || kind.StartsWith("image2", StringComparison.Ordinal))) return false;
            seconds = hasFormat && format.TryGetProperty("duration", out var length) &&
                double.TryParse(length.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
        // A file without a length (some live recordings) can still be played.
        if (sizeKnown) return true;
        if (toldSeconds > 0 && seconds > 0 && seconds < toldSeconds * 0.9 - 2) return false;
        // The length is written at the beginning; when the end is missing, reading it fails.
        var (end, _, errors) = await RunAsync(Path.Combine(tools, AppPaths.Executable("ffmpeg")), ["-v", "error", "-nostdin", "-protocol_whitelist", "file", "-sseof", "-3", "-i", file, "-f", "null", "-"]);
        return end == 0 && !errors.Contains("partial file", StringComparison.OrdinalIgnoreCase) && !errors.Contains("ended prematurely", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int Exit, string Output, string Errors)> RunAsync(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException(Path.GetFileName(program));
        EngineJob.Add(process);
        try { process.StandardInput.Close(); } catch (IOException) { }
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(Limit);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            return (-1, "", "");
        }
        return (process.ExitCode, await output, await errors);
    }
}
