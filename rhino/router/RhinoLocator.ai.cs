using System.Runtime.InteropServices;

namespace Rhino.AI.Router;

// Resolves a full path to Rhino.exe (Windows), the Rhinoceros app bundle (macOS)
// or the rhino-mcp-host executable (Linux) for a given version token. Accepted tokens are exactly the keys of VersionMap
// below: "8" | "9" | "WIP". "9" and "WIP" are aliases for the Rhino 9 family; both
// probe the release, then BETA, then WIP install dirs in that preference order.
// Rhino 9 ships concurrently as release candidate, BETA, and WIP, and a user-opened
// build of any of them announces itself as "9", so all three resolve identically.
// Linux has no desktop Rhino: a slot there is a headless RhinoCore process,
// rhino-mcp-host, which the rhino3d package installs next to libRhinoCore.so.
public static class RhinoLocator
{
    // The single canonical version-token-to-install mapping, shared by both the
    // platform resolve branches and ListInstalledVersions so a token can never
    // mean one thing on disk and another in the advertised list. Each token lists
    // the install folder names to probe, in preference order: the Windows entries
    // are subfolders of C:\Program Files, the macOS entries app bundles under
    // /Applications, the Linux entries full paths to rhino-mcp-host.
    private sealed record VersionInstall(string[] WindowsFolders, string[] MacBundles, string[] LinuxHosts);

    // The Rhino 9 family probes release -> BETA -> WIP, preferring the most stable.
    private static readonly string[] Rhino9WindowsFolders = ["Rhino 9", "Rhino 9 BETA", "Rhino 9 WIP"];
    private static readonly string[] Rhino9MacBundles = ["Rhino 9.app", "RhinoBETA.app", "RhinoWIP.app"];

    // The Linux host executable, also the name looked for inside a directory override.
    public const string LinuxHostFileName = "rhino-mcp-host";

    // One rhino3d package serves the whole Rhino 9 family on Linux, and Rhino 8 never
    // shipped there, so "8" probes nothing.
    private static readonly string[] Rhino9LinuxHosts = ["/usr/lib/rhino3d/" + LinuxHostFileName];

    private static IReadOnlyDictionary<string, VersionInstall> VersionMap { get; } =
        new Dictionary<string, VersionInstall>(StringComparer.OrdinalIgnoreCase)
        {
            ["8"] = new VersionInstall(["Rhino 8"], ["Rhino 8.app"], []),
            ["9"] = new VersionInstall(Rhino9WindowsFolders, Rhino9MacBundles, Rhino9LinuxHosts),
            ["WIP"] = new VersionInstall(Rhino9WindowsFolders, Rhino9MacBundles, Rhino9LinuxHosts),
            ["BETA"] = new VersionInstall(Rhino9WindowsFolders, Rhino9MacBundles, Rhino9LinuxHosts),
        };

    public static string ResolveRhinoExe(string version, IReadOnlyDictionary<string, string>? overrides = null)
    {
        if (TryResolve(version, overrides, out string path))
            return path;

        throw new FileNotFoundException(
            $"Could not locate Rhino executable for version '{version}'. " +
            $"Installed versions found: {string.Join(", ", ListInstalledVersions())}");
    }

    // True when a configured path override supplies the exe for this version. The
    // manager uses this to force a new macOS instance: a debug build shares the
    // release bundle id, so `open -a` alone would just activate a running release.
    public static bool IsOverride(string version, IReadOnlyDictionary<string, string>? overrides) =>
        TryOverride(version, overrides, out _);

    // A configured path override (e.g. a from-source debug build) wins over the
    // installed Rhino. The compat fallback means a `9=` override also serves a
    // "WIP" spawn and vice versa (a Rhino 9 build is the WIP; GH2 tools pin "WIP").
    // Value is a Rhino.exe (Windows), a .app bundle dir (macOS), or on Linux either
    // rhino-mcp-host itself or the build output folder holding it (src4/bin/ReleaseLinux).
    private static bool TryOverride(string version, IReadOnlyDictionary<string, string>? overrides, out string path)
    {
        path = string.Empty;
        if (overrides is null)
            return false;

        foreach ((string key, string candidate) in overrides)
        {
            if (!VersionMatch.IsCompatible(key, version))
                continue;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                // A folder is only an override when the host is in it; launching a
                // folder would fail late, after the full startup timeout.
                string host = Directory.Exists(candidate) ? Path.Combine(candidate, LinuxHostFileName) : candidate;
                if (File.Exists(host))
                {
                    path = host;
                    return true;
                }
                continue;
            }

            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                path = candidate;
                return true;
            }
        }
        return false;
    }

    private static bool TryResolve(string version, IReadOnlyDictionary<string, string>? overrides, out string path)
    {
        if (TryOverride(version, overrides, out path))
            return true;

        path = string.Empty;

        if (!VersionMap.TryGetValue(version, out VersionInstall? install))
            return false;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            foreach (string folder in install.WindowsFolders)
            {
                string candidate = Path.Combine(@"C:\Program Files", folder, "System", "Rhino.exe");
                if (File.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
            return false;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // Each candidate is a concrete bundle name, so an unknown version can't
            // resolve to a bare "/Applications/" (the VersionMap miss above already
            // bailed) and trigger a doomed `open -a /Applications/` that burns the
            // full spawn timeout before failing.
            foreach (string bundle in install.MacBundles)
            {
                string candidate = Path.Combine("/Applications", bundle);
                if (Directory.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
            return false;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (string candidate in install.LinuxHosts)
            {
                if (File.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
            return false;
        }

        return false;
    }

    // The version tokens this locator understands, in advertised order. Kept as a
    // pure, internal seam so the token set (the source of a past mismatch between
    // the documented tokens and what was actually advertised) is unit-testable
    // without a real Rhino install on disk.
    internal static IReadOnlyList<string> KnownVersionTokens => [.. VersionMap.Keys];

    public static IEnumerable<string> ListInstalledVersions()
    {
        foreach (string version in KnownVersionTokens)
        {
            if (TryResolve(version, null, out _))
                yield return version;
        }
    }
}
