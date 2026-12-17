using System.Runtime.InteropServices;

namespace ClipDock.Core;

// What the system's own players show, as beginnings of the names yt-dlp has for it. H.264 plays everywhere. Every Mac plays
// HEVC (H.265), while Windows needs an extension for it that is sold in the Store and comes with some PCs only; without it a
// video has sound and a black picture. VP9 and AV1 come with Windows 11 as extensions and can be missing as well.
public static class VideoDecoders
{
    public static string Playable => string.Join('|', new[] { ("avc|h264", true), ("hvc|h265", OperatingSystem.IsMacOS() || Has("HEVC")), ("vp0?9", Has("VP90")), ("av0?1", Has("AV01")) }
        .Where(codec => codec.Item2).Select(codec => codec.Item1));
    private static bool Has(string fourCharacters) => OperatingSystem.IsWindows() && WindowsHas(fourCharacters);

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
