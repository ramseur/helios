// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

/// <summary>
/// Path rules for the library. Everything a user can type or pick is checked here, so nothing can
/// point outside a library folder (no "..", no absolute paths, no links that lead elsewhere).
/// </summary>
public static class LibraryPaths
{
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Normalizes a root folder path. Returns null if it is empty, relative, or has invalid characters.</summary>
    public static string? NormalizeRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        try
        {
            var trimmed = path.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) return null;
            var full = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(full);
            if (root is not null && full.Length > root.Length)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Normalizes a path inside a root. Returns null if it is empty, rooted, or contains "..".</summary>
    public static string? NormalizeRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\0')) return null;
        var parts = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        if (Path.IsPathRooted(relative) || relative.TrimStart().StartsWith("//") || relative.TrimStart().StartsWith("\\\\")) return null;
        foreach (var part in parts)
        {
            var p = part.Trim();
            if (p.Length == 0 || p == "." || p == ".." || p.Contains(':') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
        }
        return string.Join(Path.DirectorySeparatorChar, parts.Select(p => p.Trim()));
    }

    /// <summary>
    /// Combines a root and a relative path and checks the result is still inside the root, including after
    /// following links. Returns null if it escapes or either input is invalid.
    /// </summary>
    public static string? Resolve(string root, string? relative)
    {
        var normalizedRoot = NormalizeRoot(root);
        var rel = NormalizeRelative(relative);
        if (normalizedRoot is null || rel is null) return null;

        var combined = Path.GetFullPath(Path.Combine(normalizedRoot, rel));
        if (!IsInside(normalizedRoot, combined)) return null;

        // A link can lead out of the root, so check where each existing part really points.
        var current = normalizedRoot;
        foreach (var part in rel.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists) break;
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (target is null || !IsInside(RealRoot(normalizedRoot), target)) return null;
            }
        }
        return combined;
    }

    public static bool IsInside(string root, string candidate)
    {
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(r, Comparison);
    }

    private static string RealRoot(string root)
    {
        var info = new DirectoryInfo(root);
        return info.LinkTarget is not null ? info.ResolveLinkTarget(true)?.FullName ?? root : root;
    }

    /// <summary>The name to show when none was typed: the file or folder name, without a file extension for files.</summary>
    public static string DefaultName(string relativePath, bool isFile)
    {
        var name = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? relativePath;
        return isFile ? Path.GetFileNameWithoutExtension(name) : name;
    }
}
