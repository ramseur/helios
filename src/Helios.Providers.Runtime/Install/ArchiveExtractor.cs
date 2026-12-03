// SPDX-License-Identifier: BUSL-1.1
using System.Formats.Tar;
using System.IO.Compression;
using Helios.Domain;

namespace Helios.Providers.Runtime.Install;

/// <summary>
/// Unpacks a downloaded archive into an empty folder. Entries that would land outside it are rejected, links
/// and special files are skipped, and entry count and total size are capped (the sizes in an archive's
/// headers can lie, so bytes are counted as they are written).
/// </summary>
public static class ArchiveExtractor
{
    public const int MaxEntries = 20_000;
    public const long MaxTotalBytes = 4L * 1024 * 1024 * 1024;

    public static void Extract(string archivePath, string destination, long maxTotalBytes = MaxTotalBytes)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination);
        var name = archivePath.ToLowerInvariant();

        if (name.EndsWith(".zip", StringComparison.Ordinal)) ExtractZip(archivePath, root, maxTotalBytes);
        else if (name.EndsWith(".tar.gz", StringComparison.Ordinal) || name.EndsWith(".tgz", StringComparison.Ordinal)) ExtractTarGz(archivePath, root, maxTotalBytes);
        else throw new InstallException(InstallFailure.ArchiveRejected, "Only .zip and .tar.gz archives are supported.");
    }

    private static void ExtractZip(string archivePath, string root, long maxBytes)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        if (zip.Entries.Count > MaxEntries) throw Reject("The archive has too many files.");

        long written = 0;
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
            var target = SafePath(root, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            written += Copy(input, output, maxBytes - written);
        }
    }

    private static void ExtractTarGz(string archivePath, string root, long maxBytes)
    {
        using var file = File.OpenRead(archivePath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);

        long written = 0;
        var count = 0;
        while (tar.GetNextEntry() is { } entry)
        {
            if (++count > MaxEntries) throw Reject("The archive has too many files.");
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null) continue;

            var target = SafePath(root, entry.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            written += Copy(entry.DataStream, output, maxBytes - written);
        }
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static string SafePath(string root, string entryName)
    {
        // On Windows "name:stream" writes a hidden stream of another file, a device name opens a device, and a trailing dot or space is dropped, so none of
        // them are ever a plain file in the folder. Refused on every system so an archive means the same everywhere.
        foreach (var part in entryName.Split('/', '\\'))
        {
            if (part.Contains(':') || part.EndsWith('.') && part != "." && part != ".." || part.EndsWith(' ') || ReservedNames.Contains(Path.GetFileNameWithoutExtension(part)))
                throw Reject($"The archive contains a name that isn't a plain file name ('{entryName}').");
        }

        var target = Path.GetFullPath(Path.Combine(root, entryName.Replace('\\', '/')));
        if (!LibraryPaths.IsInside(root, target))
            throw Reject($"The archive contains a file outside its folder ('{entryName}').");
        return target;
    }

    private static long Copy(Stream input, Stream output, long remaining)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > remaining) throw Reject("The archive unpacks to more than the allowed size.");
            output.Write(buffer, 0, read);
        }

        return total;
    }

    private static InstallException Reject(string message) => new(InstallFailure.ArchiveRejected, message);
}
