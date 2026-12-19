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

    internal static bool MacHasAv1()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try { return VTIsHardwareDecodeSupported(0x61763031); } // 'av01'
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }
    [DllImport("/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool VTIsHardwareDecodeSupported(uint codecType);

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
