// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;

namespace Helios.Apps;

/// <summary>
/// A cheap fingerprint of what is on disk in an app's folder: the manifest and every file under <c>wasm/</c> and <c>app/</c>, by path, size and time last
/// written, with no file content read. Checking an app's whole build means reading every byte, which for a big app takes minutes; when this signature is
/// the same as when the build last passed that check, nothing has been written since, so the check need not be repeated.
/// </summary>
public static class BundleSignature
{
    private static readonly string[] Folders = ["wasm", "app"];

    /// <summary>The same kind of signature for the app's files alone, when there is no manifest yet (a folder being set up): null only if the folder can't be read.</summary>
    public static string? OfFiles(string folder)
    {
        try
        {
            var root = Path.GetFullPath(folder);
            var lines = new List<string>();
            foreach (var name in Folders)
            {
                var start = Path.Combine(root, name);
                if (!Directory.Exists(start)) continue;
                foreach (var file in new DirectoryInfo(start).EnumerateFiles("*", SearchOption.AllDirectories))
                    lines.Add($"{Path.GetRelativePath(root, file.FullName)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{(int)file.Attributes}");
            }
            lines.Sort(StringComparer.Ordinal);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The signature, or null if the folder or its manifest can't be read.</summary>
    public static string? Compute(string folder)
    {
        try
        {
            var root = Path.GetFullPath(folder);
            var manifest = new FileInfo(Path.Combine(root, BundleValidator.ManifestFile));
            if (!manifest.Exists) return null;

            var lines = new List<string> { $"{BundleValidator.ManifestFile}|{manifest.Length}|{manifest.LastWriteTimeUtc.Ticks}" };
            foreach (var name in Folders)
            {
                var start = Path.Combine(root, name);
                if (!Directory.Exists(start)) continue;
                foreach (var file in new DirectoryInfo(start).EnumerateFiles("*", SearchOption.AllDirectories))
                    lines.Add($"{Path.GetRelativePath(root, file.FullName)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{(int)file.Attributes}");
            }
            lines.Sort(StringComparer.Ordinal);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
