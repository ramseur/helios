// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;
using Helios.Domain;

namespace Helios.Apps;

/// <summary>What a scan of a data folder found: each servable file with its size, the total, a fingerprint over all of it, and what is wrong (if anything).</summary>
public sealed record DataReport(IReadOnlyDictionary<string, long> Files, long Bytes, string? Fingerprint, IReadOnlyList<BundleIssue> Issues)
{
    public bool IsValid => Fingerprint is not null && Issues.All(i => !i.IsError);
    public string Describe(int take = 3) => BundleIssue.Describe(Issues, take);
}

/// <summary>
/// An app's optional data folder (plan W16 step 2): files the owner already has, such as an install of a game, served to the app read-only under <c>/data/</c> without
/// being copied. Nothing lists them in advance, so Helios reads the folder itself: every file that could be served (not hidden, not a link, no unusual name) is
/// listed with its size and SHA-256, and the fingerprint over that list is what an admin approves. A file added, changed or removed afterwards changes the fingerprint.
/// </summary>
public static class DataFolder
{
    /// <summary>The most files a data folder may hold, the same limit as an app's own build.</summary>
    public const int MaxFiles = BundleValidator.MaxListedFiles;

    /// <summary>The folder name an app's page uses to reach the data folder: <c>/data/...</c> on the app's address.</summary>
    public const string UrlPrefix = "data";

    /// <summary>True for a file or folder name that may be served: not hidden by a leading dot, and nothing the address rules refuse.</summary>
    public static bool IsServableName(string name) =>
        name.Length > 0 && name[0] != '.' && name.IndexOfAny(['\\', ':', '/', '\0']) < 0 && !name.Any(char.IsControl);

    private static IEnumerable<(string Relative, FileInfo File)> Servable(string root, List<BundleIssue>? issues)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.Count > 0)
        {
            var directory = stack.Pop();
            List<FileSystemInfo> entries;
            try { entries = directory.EnumerateFileSystemInfos().ToList(); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                issues?.Add(new("folder-unreadable", "Helios isn't allowed to read this folder.", Path.GetRelativePath(root, directory.FullName).Replace('\\', '/'), true));
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || entry.Attributes.HasFlag(FileAttributes.Hidden) || entry.Attributes.HasFlag(FileAttributes.System) || !IsServableName(entry.Name)) continue;
                if (entry is DirectoryInfo sub) stack.Push(sub);
                else if (entry is FileInfo file) yield return (Path.GetRelativePath(root, file.FullName).Replace(Path.DirectorySeparatorChar, '/'), file);
            }
        }
    }

    /// <summary>
    /// A cheap picture of what is on disk: every servable file by path, size and time last written, with no content read. When it is the same as when the folder last passed
    /// <see cref="Scan"/>, nothing has been written since and the scan need not be repeated. Null if the folder can't be read.
    /// </summary>
    public static string? Signature(string folder)
    {
        try
        {
            var root = Path.GetFullPath(folder);
            if (!Directory.Exists(root)) return null;
            var lines = Servable(root, null).Select(f => $"{f.Relative}|{f.File.Length}|{f.File.LastWriteTimeUtc.Ticks}").ToList();
            lines.Sort(StringComparer.Ordinal);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <param name="progress">Called with (bytes read so far, bytes to read in all) from several threads; it must be quick and thread-safe.</param>
    public static DataReport Scan(string folder, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        var issues = new List<BundleIssue>();
        var none = new Dictionary<string, long>();
        var root = LibraryPaths.NormalizeRoot(folder);
        if (root is null || !Directory.Exists(root)) { issues.Add(new("data-folder-missing", "The data folder does not exist or cannot be read.", null, true)); return new(none, 0, null, issues); }

        var found = new List<(string Relative, FileInfo File)>();
        foreach (var file in Servable(root, issues))
        {
            ct.ThrowIfCancellationRequested();
            if (found.Count >= MaxFiles) { issues.Add(new("data-too-large", $"The data folder has more than {MaxFiles:N0} files, which is more than Helios will check.", null, true)); break; }
            found.Add(file);
        }
        if (found.Count == 0 && issues.Count == 0) issues.Add(new("data-empty", "The data folder has no files Helios can serve (hidden files, links and unusual names are left out).", null, true));
        if (issues.Any(i => i.IsError)) return new(none, 0, null, issues);

        var total = found.Sum(f => f.File.Length);
        var hashes = new string[found.Count];
        long done = 0;
        progress?.Invoke(0, total);
        try
        {
            Parallel.For(0, found.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken = ct }, i =>
                hashes[i] = BundleValidator.HashFile(found[i].File.FullName, progress is null ? null : n => progress(Interlocked.Add(ref done, n), total), ct));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            issues.Add(new("data-unreadable", "A file in the data folder could not be read: " + e.Message, null, true));
            return new(none, 0, null, issues);
        }

        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        var text = new StringBuilder("helios-data-v1\n");
        foreach (var i in Enumerable.Range(0, found.Count).OrderBy(i => found[i].Relative.ToLowerInvariant(), StringComparer.Ordinal))
        {
            files[found[i].Relative] = found[i].File.Length;
            text.Append(found[i].Relative.ToLowerInvariant()).Append('\t').Append(found[i].File.Length).Append('\t').Append(hashes[i]).Append('\n');
        }
        return new(files, total, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant(), issues);
    }

    /// <summary>The one fingerprint an admin approves for an app with a data folder: the build's and the data's together, so changing either needs a new approval.</summary>
    public static string Combine(string buildFingerprint, string dataFingerprint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"helios-app-v1\n{buildFingerprint}\n{dataFingerprint}"))).ToLowerInvariant();

    /// <summary>True when the app's data folder and its own folder overlap (one inside the other, or the same), which would serve a folder to itself.</summary>
    public static bool Overlaps(string appFolder, string dataFolder) =>
        string.Equals(appFolder.TrimEnd(Path.DirectorySeparatorChar), dataFolder.TrimEnd(Path.DirectorySeparatorChar), LibraryPaths.Comparison)
        || LibraryPaths.IsInside(appFolder, dataFolder) || LibraryPaths.IsInside(dataFolder, appFolder);
}
