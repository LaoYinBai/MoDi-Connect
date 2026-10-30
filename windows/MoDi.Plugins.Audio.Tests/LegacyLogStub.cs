namespace MoDi.Core.Infrastructure;

// Test-only binding for the unchanged legacy source. Does not create a production dependency.
internal static class Log
{
    public static void E(string tag, string message) { }
    public static void W(string tag, string message) { }
    public static void I(string tag, string message) { }
}
