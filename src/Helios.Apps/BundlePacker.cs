// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text.Json;
using Helios.Domain;

namespace Helios.Apps;

public sealed record PackBuild(string Target, string File);

/// <summary>What the person packing a prebuilt app says about it; the file list, sizes and hashes are worked out from the folder.</summary>
public sealed record PackRequest(
    string Name,
    string Version,
    string? Publisher,
    string License,
    string? TermsUrl,
    string? SourceUrl,
    string Entry,
    IReadOnlyList<PackBuild> Builds,
    IReadOnlyList<string> Network,
    string? Notices,
    long ChunkOverBytes = BundlePacker.DefaultChunkOverBytes,
    int ChunkSize = BundlePacker.DefaultChunkSize,
    IReadOnlyList<string>? Arguments = null);

/// <summary>
/// Writes <c>build.json</c> for a folder that already holds a ready-made web app in <c>wasm/</c> and <c>app/</c>, listing every file there with its size and hash,
/// then validates the result. The files themselves are never changed: a third party's app is served as published.
/// </summary>
public static class BundlePacker
{
    private static readonly string[] BundleFolders = ["wasm", "app"];

    /// <summary>A file larger than this is listed in chunks, each with its own hash, so Helios can serve and check it in pieces.</summary>
    public const long DefaultChunkOverBytes = 64L * 1024 * 1024;
    public const int DefaultChunkSize = 16 * 1024 * 1024;

    /// <param name="progress">Called with the bytes read so far and the total, as files are hashed.</param>
    /// <param name="ct">Cancelling leaves the folder as it was: build.json is only written once every file has been read.</param>
    public static BundleReport Pack(string folder, PackRequest request, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        var root = LibraryPaths.NormalizeRoot(folder);
        if (root is null || !Directory.Exists(root)) return BundleValidator.Validate(folder);

        var paths = new List<string>();
        foreach (var name in BundleFolders)
        {
            var start = Path.Combine(root, name);
            if (!Directory.Exists(start)) continue;
            paths.AddRange(Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).Where(p => new FileInfo(p).LinkTarget is null)); // a link is not packed; the validator reports it
        }

        var total = paths.Sum(p => new FileInfo(p).Length);
        long done = 0;
        progress?.Invoke(0, total);
        void Add(long bytes) => progress?.Invoke(Interlocked.Add(ref done, bytes), total);

        var chunkSize = Math.Clamp(request.ChunkSize, BundleValidator.MinChunkSize, BundleValidator.MaxChunkSize);

        // Reading the files is nearly all the time, and they are independent, so several are hashed at once; the manifest keeps the sorted order.
        // A big file is hashed piece by piece (the pieces are read in parallel too), so its chunks are listed instead of one hash over several gigabytes.
        var files = paths.AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount, 1, 8)).WithCancellation(ct).Select(path =>
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            var size = new FileInfo(path).Length;
            if (size > request.ChunkOverBytes)
                return (object)new { path = relative, size, chunkSize, chunks = BundleValidator.HashChunks(path, size, chunkSize, Add, ct) };
            using var stream = File.OpenRead(path);
            var sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            Add(size);
            return (object)new { path = relative, size, sha256 };
        }).ToList();

        var manifest = new Dictionary<string, object?>
        {
            ["schemaVersion"] = BundleManifest.CurrentSchema,
            ["name"] = request.Name,
            ["version"] = request.Version,
            ["publisher"] = request.Publisher,
            ["license"] = new { id = request.License, termsUrl = request.TermsUrl, sourceUrl = request.SourceUrl },
            ["runtime"] = "wasm",
            ["entry"] = request.Entry,
            ["builds"] = request.Builds.Select(b => new { target = b.Target, file = b.File }).ToList(),
            ["network"] = request.Network,
            ["files"] = files,
        };
        if (request.Notices is not null) manifest["notices"] = request.Notices;
        if (request.Arguments is { Count: > 0 }) manifest["arguments"] = request.Arguments;

        ct.ThrowIfCancellationRequested();

        // Written under a temporary name and then renamed, so a stopped or failed run never leaves half a file. If what was written turns out not to be valid,
        // the folder goes back to how it was (the old build.json, or none).
        var target = Path.Combine(root, BundleValidator.ManifestFile);
        var temporary = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var backup = File.Exists(target) ? File.ReadAllBytes(target) : null;
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = false, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }

        var report = BundleValidator.Validate(root);
        if (!report.IsValid)
        {
            if (backup is null) File.Delete(target); else File.WriteAllBytes(target, backup);
        }
        return report;

    }
}
