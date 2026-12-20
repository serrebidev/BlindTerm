using System.Runtime.InteropServices;

namespace BlindTerm.Core;

/// <summary>
/// Whether the Microsoft Store installed this copy, as an MSIX package. Such a copy cannot
/// replace its own files, because the Store delivers its updates, and what it writes under
/// <c>HKCU\Console</c> and <c>HKCU\Software\Classes</c> is private to the package, so Windows
/// never sees it.
/// </summary>
public static class StoreCopy
{
    /// <summary>The Store's page for installing updates.</summary>
    public const string UpdatesPage = "ms-windows-store://downloadsandupdates";

    private const int InsufficientBuffer = 122;

    public static bool IsInstalled { get; } = OperatingSystem.IsWindows() && HasPackage();

    private static bool HasPackage()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, IntPtr.Zero) == InsufficientBuffer;
    }

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref uint length, IntPtr name);
}
