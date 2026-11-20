using System.Runtime.InteropServices;

namespace MoDi.Desktop.Platform.Runtime;

internal static class WindowsProtocolClock
{
    internal static long NowUs() => checked((long)GetTickCount64() * 1_000);

    // Use the Win32 boot counter so suspend remains included across .NET runtime upgrades.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ulong GetTickCount64();
}
