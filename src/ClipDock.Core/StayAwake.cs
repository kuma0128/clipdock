using System.Runtime.InteropServices;

namespace ClipDock.Core;

// Keeps the computer from falling asleep by itself while something is being saved: a save of an hour would stop halfway
// when nobody touches the computer. The screen still goes dark, and closing the lid or choosing sleep works as always.
// Windows and macOS end the request with the process, however that ends.
public static class StayAwake
{
    private const string Reason = "ClipDock is saving a video";
    private const string PowerManagement = "/System/Library/Frameworks/IOKit.framework/IOKit", Strings = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private static readonly object Gate = new();
    private static nint request;
    private static uint assertion;

    public static bool Held { get; private set; }

    public static void While(bool saving)
    {
        lock (Gate)
        {
            if (saving == Held) return;
            if (OperatingSystem.IsWindows()) Held = Windows(saving) && saving;
            else if (OperatingSystem.IsMacOS()) Held = Mac(saving) && saving;
        }
    }

    private static bool Windows(bool saving)
    {
        const int systemRequired = 1;
        if (request == 0)
        {
            var context = new RequestContext { Flags = 1, Reason = Reason }; // POWER_REQUEST_CONTEXT_SIMPLE_STRING
            request = PowerCreateRequest(ref context);
            if (request is 0 or -1) { request = 0; return false; }
        }
        return saving ? PowerSetRequest(request, systemRequired) : PowerClearRequest(request, systemRequired);
    }

    private static bool Mac(bool saving)
    {
        if (!saving) return IOPMAssertionRelease(assertion) == 0;
        const uint utf8 = 0x08000100, on = 255;
        var (kind, reason) = (CFStringCreateWithCString(0, "PreventUserIdleSystemSleep", utf8), CFStringCreateWithCString(0, Reason, utf8));
        try { return kind != 0 && reason != 0 && IOPMAssertionCreateWithName(kind, on, reason, out assertion) == 0; }
        finally
        {
            if (kind != 0) CFRelease(kind);
            if (reason != 0) CFRelease(reason);
        }
    }

    // REASON_CONTEXT; the unused fields stand for the larger kind of reason in the same place.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RequestContext
    {
        public uint Version, Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
        private nint unused1, unused2;
    }
    [DllImport("kernel32.dll")] private static extern nint PowerCreateRequest(ref RequestContext context);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PowerSetRequest(nint request, int kind);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PowerClearRequest(nint request, int kind);
    [DllImport(PowerManagement)] private static extern int IOPMAssertionCreateWithName(nint kind, uint level, nint reason, out uint assertion);
    [DllImport(PowerManagement)] private static extern int IOPMAssertionRelease(uint assertion);
    [DllImport(Strings)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(Strings)] private static extern void CFRelease(nint value);
}
