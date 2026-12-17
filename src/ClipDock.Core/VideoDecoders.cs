using System.Runtime.InteropServices;

namespace ClipDock.Core;

// Whether the system's own players show HEVC (H.265). Every Mac does. Windows needs an extension for it that is sold in the
// Store and comes with some PCs only; without it a video has sound and a black picture.
public static class VideoDecoders
{
    public static bool Hevc => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() && WindowsHas("HEVC");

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
