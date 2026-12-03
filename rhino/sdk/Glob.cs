using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace Rhino.AI.Paths;

internal record struct Glob(string GlobPath, bool IncludeDirs = true)
{

    private List<string>? PrivateTruePaths { get; set; }

    /// <summary>null if doesn't exist, otherwhise a string</summary>
    public IReadOnlyList<string> TruePaths => PrivateTruePaths ??= ResolveTruePaths();

    private readonly List<string> ResolveTruePaths()
    {
        if (string.IsNullOrEmpty(GlobPath)) return [];

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // macOS does not set USERPROFILE, which Definitions.json uses on both platforms.
        string globPath = Environment.ExpandEnvironmentVariables(GlobPath.Replace("~", home).Replace("%USERPROFILE%", home));
        string[] parts = globPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);

        List<string> paths = OperatingSystem.IsWindows() ? [""] : [Path.DirectorySeparatorChar.ToString()];
        for (int i = 0; i < parts.Length; i++)
        {
            string nextPart = parts[i];
            if (string.IsNullOrEmpty(nextPart)) continue;

            List<string> tempPaths = [];
            foreach (string path in paths)
            {
                try
                {
                    tempPaths.AddRange(ResolveGlobPath(path, nextPart));
                }
                catch { }
            }

            // Nothing found, it's a dead end
            if (tempPaths.Count == 0) return [];

            paths = tempPaths;
        }

        if (!IncludeDirs)
        {
            paths = paths.Where(p => File.Exists(p)).ToList();
        }

        // Most recently written first
        return paths.OrderByDescending(File.GetLastWriteTimeUtc).ToList();
    }

    private static List<string> ResolveGlobPath(string fullPath, string nextPart)
    {
        List<string> paths = [];
        if (string.IsNullOrEmpty(nextPart)) return paths;

        // Path.Combine("C:", "Users") is the drive-relative "C:Users", not "C:\Users".
        if (OperatingSystem.IsWindows() && fullPath.Length == 2 && fullPath[1] == ':')
            fullPath += Path.DirectorySeparatorChar;

        if (nextPart == "**")
        {
            paths.Add(fullPath);
            paths.AddRange(EnumerateDirectories(fullPath, "*", recurse: true));
            return paths;
        }

        if (!nextPart.Contains('*'))
        {
            string path = Path.Combine(fullPath, nextPart);
            if (File.Exists(path)) return [path];
            if (Directory.Exists(path)) return [path];
            return [];
        }

        foreach (string dir in EnumerateDirectories(fullPath, nextPart, recurse: false))
        {
            paths.Add(dir);
        }

        foreach (string file in EnumerateFiles(fullPath, nextPart))
        {
            paths.Add(file);
        }

        return paths;
    }

#if NET
    private static IEnumerable<string> EnumerateDirectories(string path, string pattern, bool recurse) =>
        Directory.EnumerateDirectories(path, pattern, Options(recurse));

    private static IEnumerable<string> EnumerateFiles(string path, string pattern) =>
        Directory.EnumerateFiles(path, pattern, Options(recurse: false));

    private static EnumerationOptions Options(bool recurse) => new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        MatchType = MatchType.Win32,
        RecurseSubdirectories = recurse,
    };
#else
    private static IEnumerable<string> EnumerateDirectories(string path, string pattern, bool recurse) =>
        Directory.EnumerateDirectories(path, pattern, recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);

    private static IEnumerable<string> EnumerateFiles(string path, string pattern) =>
        Directory.EnumerateFiles(path, pattern);
#endif
}
