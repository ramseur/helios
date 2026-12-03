// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Helios.Domain;

namespace Helios.Apps;

/// <param name="Code">A stable short name, for example "hash-mismatch".</param>
/// <param name="IsError">False for a warning: the bundle can still be used.</param>
public sealed record BundleIssue(string Code, string Message, string? Path, bool IsError)
{
    /// <summary>The problem as one sentence for a person: "path: message", or just the message when it isn't about one file.</summary>
    public string Text => Path is null ? Message : $"{Path}: {Message}";

    /// <summary>The first few problems that stop a build from being used, joined into one line.</summary>
    public static string Describe(IEnumerable<BundleIssue> issues, int take = 3) => string.Join(" ", issues.Where(i => i.IsError).Take(take).Select(i => i.Text));
}

/// <param name="Fingerprint">Set only when the bundle is valid: a SHA-256 over the manifest and every listed file, to approve once and re-check before each open.</param>
public sealed record BundleReport(BundleManifest? Manifest, IReadOnlyList<BundleIssue> Issues, string? Fingerprint, int FilesChecked)
{
    public bool IsValid => Manifest is not null && Issues.All(i => !i.IsError);

    /// <summary>The first few problems, as one line.</summary>
    public string Describe(int take = 3) => BundleIssue.Describe(Issues, take);
}

/// <summary>
/// Checks an app's own build folder before Helios serves it. Nothing in the folder is run. A bundle is <c>build.json</c> plus the <c>wasm/</c> and
/// <c>app/</c> folders: every file in those two folders must be listed with its size and hash, and every listed file must be where the manifest says,
/// the right size, and match its hash (or each of its chunks). Everything else in the folder is the app's own data and is not part of the bundle.
/// </summary>
public static partial class BundleValidator
{
    public const string ManifestFile = "build.json";
    public const int MaxListedFiles = 20_000;
    public const long MaxBundleBytes = 2L * 1024 * 1024 * 1024; // the bundle's own files, not chunked data
    public const int MinChunkSize = 4096;
    public const int MaxChunkSize = 256 * 1024 * 1024;
    private static readonly string[] BundleFolders = ["wasm", "app"];

    /// <summary>
    /// The fingerprint the full check would give, worked out from the manifest alone (the files are not read), or null if the manifest is missing, invalid, lists an
    /// unsafe or repeated path, or is too large. It tells quickly whether the build is still the one that was approved; opening the app still reads every file.
    /// </summary>
    public static string? ManifestFingerprint(string folder)
    {
        var root = LibraryPaths.NormalizeRoot(folder);
        if (root is null) return null;
        var manifestPath = Path.Combine(root, ManifestFile);
        var info = new FileInfo(manifestPath);
        if (!info.Exists || info.Length > BundleManifest.MaxBytes) return null;

        var manifestBytes = File.ReadAllBytes(manifestPath);
        var manifest = BundleManifest.Parse(Encoding.UTF8.GetString(manifestBytes)).Manifest;
        if (manifest is null || manifest.Files.Count > MaxListedFiles) return null;

        var comparer = LibraryPaths.Comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var listed = new Dictionary<string, BundleFileEntry>(comparer);
        foreach (var entry in manifest.Files)
        {
            var relative = LibraryPaths.NormalizeRelative(entry.Path);
            if (relative is null || LibraryPaths.Resolve(root, relative) is null) return null;
            if (!listed.TryAdd(relative.Replace(Path.DirectorySeparatorChar, '/'), entry)) return null;
        }
        return Fingerprint(manifestBytes, listed);
    }

    /// <param name="progress">Called with (bytes read so far, bytes to read in all) as files are hashed, from several threads; it must be quick and thread-safe.</param>
    /// <param name="ct">Stops the check part-way (an <see cref="OperationCanceledException"/>).</param>
    public static BundleReport Validate(string folder, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        var issues = new List<BundleIssue>();
        BundleReport Done(BundleManifest? manifest = null, string? fingerprint = null, int checkedFiles = 0) => new(manifest, issues, fingerprint, checkedFiles);

        var root = LibraryPaths.NormalizeRoot(folder);
        if (root is null || !Directory.Exists(root)) { issues.Add(new("folder-missing", "The folder does not exist or cannot be read.", null, true)); return Done(); }

        var manifestPath = Path.Combine(root, ManifestFile);
        if (!File.Exists(manifestPath)) { issues.Add(new("manifest-missing", $"There is no {ManifestFile} in this folder.", ManifestFile, true)); return Done(); }
        if (new FileInfo(manifestPath).Length > BundleManifest.MaxBytes) { issues.Add(new("manifest-invalid", $"{ManifestFile} is larger than {BundleManifest.MaxBytes / 1024} KB.", ManifestFile, true)); return Done(); }

        var manifestBytes = File.ReadAllBytes(manifestPath);
        var parsed = BundleManifest.Parse(Encoding.UTF8.GetString(manifestBytes));
        if (parsed.Manifest is null) { issues.AddRange(parsed.Problems); return Done(); }
        var manifest = parsed.Manifest;

        // ---- the listed files
        var comparer = LibraryPaths.Comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var listed = new Dictionary<string, BundleFileEntry>(comparer);
        var checkedFiles = 0;
        long bundleBytes = 0;
        var toHash = new List<(string Full, string Key, BundleFileEntry Entry)>(); // read in parallel after the cheap checks, since reading is nearly all the time
        if (manifest.Files.Count > MaxListedFiles) issues.Add(new("too-large", $"The manifest lists more than {MaxListedFiles} files.", null, true));

        foreach (var entry in manifest.Files.Take(MaxListedFiles))
        {
            var relative = LibraryPaths.NormalizeRelative(entry.Path);
            var full = relative is null ? null : LibraryPaths.Resolve(root, relative);
            if (relative is null || full is null) { issues.Add(new("path-unsafe", "This path is not allowed: it is absolute, goes up a folder, or leads out of the folder.", entry.Path, true)); continue; }

            var key = relative.Replace(Path.DirectorySeparatorChar, '/');
            if (!listed.TryAdd(key, entry)) { issues.Add(new("file-duplicate", "This file is listed more than once.", key, true)); continue; }

            if (!File.Exists(full)) { issues.Add(new("file-missing", "A listed file is not in the folder.", key, true)); continue; }
            var info = new FileInfo(full);
            if (info.Length != entry.Size) { issues.Add(new("size-mismatch", $"It is {info.Length} bytes, but the manifest says {entry.Size}.", key, true)); continue; }
            checkedFiles++;

            if (entry.Chunks is null) bundleBytes += info.Length;
            toHash.Add((full, key, entry));
        }

        // Every listed file is read and hashed. Files are independent, so several are read at once; the problems come back in the manifest's order.
        var found = new List<BundleIssue>[toHash.Count];
        var total = toHash.Sum(t => t.Entry.Size);
        long done = 0;
        Action<long>? onBytes = progress is null ? null : n => progress(Interlocked.Add(ref done, n), total);
        progress?.Invoke(0, total);
        Parallel.For(0, toHash.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken = ct }, i =>
        {
            var (full, key, entry) = toHash[i];
            var mine = new List<BundleIssue>();
            if (entry.Chunks is not null) CheckChunks(full, key, entry, mine, onBytes, ct);
            else if (!HashFile(full, onBytes, ct).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                mine.Add(new("hash-mismatch", "Its content does not match the hash in the manifest.", key, true));
            found[i] = mine;
        });
        foreach (var mine in found) issues.AddRange(mine);

        if (bundleBytes > MaxBundleBytes) issues.Add(new("too-large", "The bundle's own files are larger than 2 GB. Put large data in chunks.", null, true));

        // ---- nothing unlisted in wasm/ or app/, and no links inside the bundle
        foreach (var name in BundleFolders)
        {
            var start = Path.Combine(root, name);
            if (Directory.Exists(start)) Walk(new DirectoryInfo(start), root, listed, issues);
        }

        // ---- builds
        var targets = new HashSet<string>();
        foreach (var build in manifest.Builds)
        {
            if (build.Target is not ("wasm32" or "wasm64")) { issues.Add(new("build-target-unknown", $"The target \"{build.Target}\" is not wasm32 or wasm64.", build.File, true)); continue; }
            if (!targets.Add(build.Target)) { issues.Add(new("build-duplicate", $"There is more than one {build.Target} build.", build.File, true)); continue; }
            var key = LibraryPaths.NormalizeRelative(build.File)?.Replace(Path.DirectorySeparatorChar, '/');
            if (key is null || !listed.ContainsKey(key)) issues.Add(new("build-file-unlisted", "A build's file is not in the manifest's file list.", build.File, true));
        }

        if (manifest.Builds.Count > 0 && !targets.Contains("wasm32"))
            issues.Add(new("wasm32-fallback-missing", "There is no wasm32 build, so browsers without large-memory support cannot run it.", null, false));

        // every .wasm file the bundle lists must be a well-formed module
        foreach (var (key, _) in listed.Where(l => l.Key.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase)))
        {
            var full = LibraryPaths.Resolve(root, key);
            if (full is null || !File.Exists(full)) continue;
            using var stream = File.OpenRead(full);
            var problem = WasmModule.Check(stream);
            if (problem is not null) issues.Add(new("wasm-invalid", "Not a valid WebAssembly module: " + problem + ".", key, true));
        }

        // ---- entry page and network hosts
        var entryKey = LibraryPaths.NormalizeRelative(manifest.Entry)?.Replace(Path.DirectorySeparatorChar, '/');
        if (entryKey is null || !entryKey.StartsWith("app/", StringComparison.OrdinalIgnoreCase) || !listed.ContainsKey(entryKey))
            issues.Add(new("entry-missing", "The entry page must be a listed file inside the app folder.", manifest.Entry, true));

        foreach (var host in manifest.Network)
            if (!HostName().IsMatch(host)) issues.Add(new("network-invalid", "A network entry must be a plain host name, optionally with a port.", host, true));

        // ---- start-up arguments: a short list of plain text, nothing that could be read as anything but text
        CheckArguments(manifest.Arguments, issues);

        // ---- the license notice standard
        if (!LicenseExpression().IsMatch(manifest.License.Id))
            issues.Add(new("license-invalid", "The license must be an SPDX license expression such as MIT or CC0-1.0 AND MIT (letters, digits, dots, dashes, plus, brackets and spaces).", manifest.License.Id, true));
        // A proprietary app (a custom license such as LicenseRef-Proprietary, run by someone who has the right to run it) has no public source and often no public
        // terms, so nothing is asked for. Any link it does give must still be https.
        var proprietary = IsCustomLicense(manifest.License.Id);
        CheckLink(manifest.License.TermsUrl, "terms-link-missing", "There is no link to the license terms.", issues, warnIfMissing: !proprietary);
        CheckLink(manifest.License.SourceUrl, "source-link-missing", "There is no link to the source this was built from.", issues, warnIfMissing: !proprietary);
        if (manifest.Notices is null)
        {
            if (!proprietary) issues.Add(new("notices-not-provided", "The bundle has no notices file naming its components and carrying their license texts.", null, false));
        }
        else
        {
            var noticesKey = LibraryPaths.NormalizeRelative(manifest.Notices)?.Replace(Path.DirectorySeparatorChar, '/');
            if (noticesKey is null || !listed.ContainsKey(noticesKey))
                issues.Add(new("notices-missing", "The notices file is not in the manifest's file list.", manifest.Notices, true));
        }

        var report = new BundleReport(manifest, issues, null, checkedFiles);
        return report.IsValid ? report with { Fingerprint = Fingerprint(manifestBytes, listed) } : report;
    }

    public const int MaxArguments = 64;
    public const int MaxArgumentLength = 256;
    public const int MaxArgumentsTotal = 4096;

    /// <summary>The start-up arguments an app may carry: up to 64, each 1 to 256 characters with no control characters, 4,096 characters in all.</summary>
    public static void CheckArguments(IReadOnlyList<string>? arguments, List<BundleIssue> issues)
    {
        if (arguments is null) return;
        if (arguments.Count > MaxArguments) issues.Add(new("arguments-invalid", $"There are {arguments.Count} start-up arguments; at most {MaxArguments} are allowed.", null, true));
        if (arguments.Sum(a => a.Length) > MaxArgumentsTotal) issues.Add(new("arguments-invalid", $"The start-up arguments are longer than {MaxArgumentsTotal} characters in all.", null, true));
        foreach (var argument in arguments)
        {
            if (argument.Length == 0) issues.Add(new("arguments-invalid", "A start-up argument cannot be empty.", null, true));
            else if (argument.Length > MaxArgumentLength) issues.Add(new("arguments-invalid", $"A start-up argument is longer than {MaxArgumentLength} characters.", argument[..40] + "...", true));
            else if (argument.Any(char.IsControl) || argument.Any(char.IsSurrogate)) issues.Add(new("arguments-invalid", "A start-up argument cannot contain control or unusual characters.", argument, true));
        }
    }

    /// <summary>A license that is not a published one: an SPDX custom identifier (<c>LicenseRef-...</c>), used for software its owner does not publish the source of.</summary>
    public static bool IsCustomLicense(string licenseId) => licenseId.Contains("LicenseRef-", StringComparison.OrdinalIgnoreCase);

    private static void CheckLink(string? link, string missingCode, string missingMessage, List<BundleIssue> issues, bool warnIfMissing = true)
    {
        if (string.IsNullOrWhiteSpace(link)) { if (warnIfMissing) issues.Add(new(missingCode, missingMessage, null, false)); return; }
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            issues.Add(new("link-invalid", "A license or source link must be an https address.", link, true));
    }

    private static void CheckChunks(string full, string key, BundleFileEntry entry, List<BundleIssue> issues, Action<long>? onBytes, CancellationToken ct)
    {
        var size = entry.ChunkSize ?? 0;
        if (size < MinChunkSize || size > MaxChunkSize) { issues.Add(new("chunks-invalid", $"The chunk size must be between {MinChunkSize} and {MaxChunkSize} bytes.", key, true)); return; }
        var expected = (int)((entry.Size + size - 1) / size);
        if (entry.Chunks!.Count != expected) { issues.Add(new("chunks-invalid", $"A {entry.Size}-byte file in {size}-byte chunks has {expected} chunks, but {entry.Chunks.Count} are listed.", key, true)); return; }

        var actual = HashChunks(full, entry.Size, size, onBytes, ct);
        for (var i = 0; i < expected; i++)
            if (!actual[i].Equals(entry.Chunks[i], StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new("chunk-mismatch", $"chunk {i + 1} of {expected} does not match its hash.", key, true));
                return;
            }
    }

    /// <summary>
    /// The lowercase SHA-256 of each <paramref name="chunkSize"/>-byte piece of a file (the last may be shorter). Pieces are read in small blocks, so memory use does not grow
    /// with the chunk size, and several pieces are read at once (each with its own file handle), which is where a multi-gigabyte file spends nearly all its time.
    /// </summary>
    public static string[] HashChunks(string path, long size, int chunkSize, Action<long>? onBytes = null, CancellationToken ct = default)
    {
        var count = (int)((size + chunkSize - 1) / chunkSize);
        var hashes = new string[count];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4), CancellationToken = ct }, () => (Stream: new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan), Block: new byte[1 << 20]),
            (i, _, state) =>
            {
                var remaining = Math.Min(chunkSize, size - (long)i * chunkSize);
                state.Stream.Position = (long)i * chunkSize;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (remaining > 0)
                {
                    var read = state.Stream.Read(state.Block, 0, (int)Math.Min(state.Block.Length, remaining));
                    if (read <= 0) break;
                    ct.ThrowIfCancellationRequested();
                    hash.AppendData(state.Block, 0, read);
                    remaining -= read;
                    onBytes?.Invoke(read);
                }
                hashes[i] = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                return state;
            },
            state => state.Stream.Dispose());
        return hashes;
    }

    /// <summary>The lowercase SHA-256 of a whole file, read in small blocks so progress can be reported and the check can be stopped.</summary>
    internal static string HashFile(string path, Action<long>? onBytes, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[1 << 20];
        int read;
        while ((read = stream.Read(block, 0, block.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(block, 0, read);
            onBytes?.Invoke(read);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Walk(DirectoryInfo directory, string root, Dictionary<string, BundleFileEntry> listed, List<BundleIssue> issues)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            var relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
            if (entry.LinkTarget is not null) { issues.Add(new("path-unsafe", "A link inside the bundle is not allowed.", relative, true)); continue; }
            if (entry is DirectoryInfo sub) { Walk(sub, root, listed, issues); continue; }
            if (!listed.ContainsKey(relative)) issues.Add(new("file-unlisted", "This file is in the bundle but the manifest does not list it, so it would be served unchecked.", relative, true));
        }
    }

    /// <summary>One SHA-256 over the manifest bytes and, in a fixed order, every listed file's path, size and hash (or chunk hashes).</summary>
    public static string Fingerprint(byte[] manifestBytes, IReadOnlyDictionary<string, BundleFileEntry> listed)
    {
        var text = new StringBuilder("helios-bundle-v1\n").Append(Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant()).Append('\n');
        foreach (var (path, entry) in listed.OrderBy(l => l.Key.ToLowerInvariant(), StringComparer.Ordinal))
            text.Append(path.ToLowerInvariant()).Append('\t').Append(entry.Size).Append('\t')
                .Append(entry.Sha256 ?? "chunks:" + string.Join(',', entry.Chunks!)).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?(:\d{1,5})?$")]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[A-Za-z0-9.+\-() ]{1,200}\z")]
    private static partial Regex LicenseExpression();
}
