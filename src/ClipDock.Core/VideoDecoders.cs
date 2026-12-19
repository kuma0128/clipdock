using System.Runtime.InteropServices;

namespace ClipDock.Core;

// What the system's own players show, as beginnings of the names yt-dlp has for it. H.264 plays everywhere. Every Mac plays
// HEVC (H.265), while Windows needs an extension for it that is sold in the Store and comes with some PCs only; without it a
// video has sound and a black picture. VP9 and AV1 come with Windows 11 as extensions and can be missing as well. Macs from
// the M3 on show AV1, older ones don't; QuickTime shows no VP9 in an MP4.
public static class VideoDecoders
{
    public static string Playable => Override ?? string.Join('|', new[] { ("avc|h264", true), ("hvc|h265", OperatingSystem.IsMacOS() || Has("HEVC")), ("vp0?9", Has("VP90")), ("av0?1", Has("AV01")) }
        .Where(codec => codec.Item2).Select(codec => codec.Item1));
    // For the checks: a computer that shows only these.
    internal static string? Override { get; set; }

    // Whether a video in this codec, as FFmpeg names it, shows a picture here. Any other than these four is left as it is.
    public static bool Plays(string codec) => codec switch
    {
        "hevc" => Playable.Contains("hvc", StringComparison.Ordinal),
        "vp9" => Playable.Contains("vp0?9", StringComparison.Ordinal),
        "av1" => Playable.Contains("av0?1", StringComparison.Ordinal),
        _ => true
    };
    private static bool Has(string fourCharacters) => OperatingSystem.IsWindows() ? WindowsHas(fourCharacters) : fourCharacters == "AV01" && MacHasAv1();

    // Told by the chip: VideoToolbox answers yes for AV1 on an M1 as well, whose QuickTime shows no picture.
    internal static bool MacHasAv1() => OperatingSystem.IsMacOS() && ChipHasAv1(MacChip());
    internal static bool ChipHasAv1(string chip) =>
        System.Text.RegularExpressions.Regex.Match(chip, @"^Apple M(\d+)\b") is { Success: true } match && int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= 3;
    internal static string MacChip()
    {
        try
        {
            nint length = 0;
            if (sysctlbyname("machdep.cpu.brand_string", null, ref length, 0, 0) != 0 || length <= 0) return "";
            var text = new byte[length];
            return sysctlbyname("machdep.cpu.brand_string", text, ref length, 0, 0) == 0 ? System.Text.Encoding.UTF8.GetString(text, 0, (int)length).TrimEnd('\0') : "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return ""; }
    }
    [DllImport("libc", CharSet = CharSet.Ansi)]
    private static extern int sysctlbyname(string name, byte[]? value, ref nint length, nint newValue, nint newLength);

    internal static bool WindowsHas(string fourCharacters)
    {
        var code = fourCharacters.Select((letter, index) => (uint)letter << 8 * index).Aggregate((all, part) => all | part);
        var video = new MediaType { Major = Kind(0x73646976), Minor = Kind(code) };
        const uint every = 0x3F;
        try
        {
            if (MFTEnumEx(new("d6c02d4b-6833-45b4-971a-05a4b04bab91"), every, in video, 0, out var found, out var count) != 0) return false;
            for (var index = 0; index < count; index++) Marshal.Release(Marshal.ReadIntPtr(found, index * nint.Size));
            Marshal.FreeCoTaskMem(found);
            return count > 0;
        }
        // Editions of Windows without its media parts.
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    // Media types are named by four characters in a fixed identifier.
    private static Guid Kind(uint code) => new(code, 0, 0x10, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71);

    [StructLayout(LayoutKind.Sequential)]
    private struct MediaType { public Guid Major, Minor; }
    [DllImport("mfplat.dll")] private static extern int MFTEnumEx(Guid category, uint flags, in MediaType input, nint output, out nint found, out uint count);
}
