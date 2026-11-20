using System;
using System.Security.Cryptography;

namespace MoDi.Desktop.Platform.Storage;

internal static class WindowsIdentityProtection
{
    private static readonly byte[] Purpose = "MoDi.NextCore2.Identity.1"u8.ToArray();

    internal static byte[] Protect(byte[] seed)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProtectedData.Protect(seed, Purpose, DataProtectionScope.CurrentUser);
    }

    internal static byte[] Unprotect(byte[] blob)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ProtectedData.Unprotect(blob, Purpose, DataProtectionScope.CurrentUser);
    }
}
