using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Rhino.AI.Paths;

// Non-elevated users cannot list C:\Program Files\WindowsApps, so an MSIX app's folder can only be found by asking Windows for the WinApp.
internal static class WinAppPaths
{

    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;

    private static Regex Token { get; } = new("%WINAPP:([^%]+)%", RegexOptions.IgnoreCase);

    /// <summary>Replaces each %WINAPP:family% with that WinApp's install folder; null when one is not installed.</summary>
    public static string? Expand(string path)
    {
        bool missing = false;
        string expanded = Token.Replace(path, match =>
        {
            string? folder = InstallFolder(match.Groups[1].Value);
            missing |= folder is null;
            return folder ?? "";
        });
        return missing ? null : expanded;
    }

    public static string? InstallFolder(string familyName)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            return NewestFullName(familyName) is string fullName ? PathOf(fullName) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    // During an update a family can briefly hold two versions.
    internal static string? Newest(string[] fullNames)
        => fullNames.OrderByDescending(VersionOf).FirstOrDefault();

    private static Version VersionOf(string fullName)
    {
        string[] parts = fullName.Split('_');
        return parts.Length > 1 && Version.TryParse(parts[1], out Version? version) ? version : new Version();
    }

    private static string? NewestFullName(string familyName)
    {
        uint count = 0, bufferLength = 0;
        if (GetPackagesByPackageFamily(familyName, ref count, null, ref bufferLength, IntPtr.Zero) != ErrorInsufficientBuffer || count == 0)
            return null;

        IntPtr[] names = new IntPtr[count];
        // The names point into this buffer, so it must stay put until they are read.
        IntPtr buffer = Marshal.AllocHGlobal((int)bufferLength * sizeof(char));
        try
        {
            if (GetPackagesByPackageFamily(familyName, ref count, names, ref bufferLength, buffer) != ErrorSuccess)
                return null;

            return Newest([.. names.Take((int)count).Select(name => Marshal.PtrToStringUni(name) ?? "")]);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? PathOf(string fullName)
    {
        uint length = 0;
        if (GetPackagePathByFullName(fullName, ref length, null) != ErrorInsufficientBuffer) return null;

        StringBuilder path = new((int)length);
        return GetPackagePathByFullName(fullName, ref length, path) == ErrorSuccess ? path.ToString() : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagesByPackageFamily(string packageFamilyName, ref uint count, [Out] IntPtr[]? packageFullNames, ref uint bufferLength, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, [Out] StringBuilder? path);
}
