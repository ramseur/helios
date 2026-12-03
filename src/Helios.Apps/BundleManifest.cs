// SPDX-License-Identifier: BUSL-1.1
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Helios.Apps;

public sealed record BundleLicense(string Id, string? TermsUrl, string? SourceUrl);

/// <param name="Target">"wasm64" or "wasm32".</param>
/// <param name="Requires">Browser features the build needs, for example "threads", "simd", "memory64".</param>
public sealed record BundleBuild(string Target, string File, IReadOnlyList<string> Requires, int? MaxMemoryMb);

/// <summary>One file the manifest lists. A large file lists a hash per chunk instead of one hash for the whole file.</summary>
public sealed record BundleFileEntry(string Path, long Size, string? Sha256, int? ChunkSize, IReadOnlyList<string>? Chunks);

/// <summary>
/// The description of a self-contained WebAssembly app: <c>build.json</c> in its folder, next to its <c>wasm/</c> and <c>app/</c> folders.
/// The license notice standard: an SPDX license expression, an https link to the license terms and one to the exact source, and a listed <c>notices</c>
/// file that names every component and carries its license text. Helios shows the license, the source link and the notices to everyone who opens the app.
/// </summary>
public sealed partial record BundleManifest(
    int SchemaVersion,
    string Name,
    string Version,
    string? Publisher,
    BundleLicense License,
    string Runtime,
    string Entry,
    IReadOnlyList<BundleBuild> Builds,
    IReadOnlyList<string> Network,
    IReadOnlyList<BundleFileEntry> Files,
    string? Notices = null,
    IReadOnlyList<string>? Arguments = null)
{
    /// <summary>
    /// A fingerprint of the build's <b>files</b> alone (each one's path, size and hash), not of <c>build.json</c>'s own values. Two builds with the same digest hold exactly the same files; they may
    /// differ only in what build.json says about them (its version, license, links or which file is the WebAssembly one).
    /// </summary>
    public static string FilesDigest(IEnumerable<BundleFileEntry> files)
    {
        var lines = files.Select(f => $"{f.Path}|{f.Size}|{f.Sha256}|{string.Join(',', f.Chunks ?? [])}").Order(StringComparer.Ordinal);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join((char)10, lines)))).ToLowerInvariant();
    }

    public const int CurrentSchema = 1;
    public const int MaxBytes = 8 * 1024 * 1024; // room for a game of several thousand files and a few thousand chunk hashes

    public sealed record ParseResult(BundleManifest? Manifest, IReadOnlyList<BundleIssue> Problems);

    public static ParseResult Parse(string json)
    {
        var problems = new List<BundleIssue>();
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException e) { return Fail("manifest-invalid", "build.json is not valid JSON: " + e.Message); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("manifest-invalid", "build.json must be a JSON object.");

            if (!root.TryGetProperty("schemaVersion", out var sv) || sv.ValueKind != JsonValueKind.Number || !sv.TryGetInt32(out var schema))
                return Fail("manifest-invalid", "build.json needs a schemaVersion number.");
            if (schema != CurrentSchema) return Fail("schema-unsupported", $"build.json uses schema {schema}; this Helios reads schema {CurrentSchema}.");

            string Need(string name, int max)
            {
                var value = Text(root, name);
                if (string.IsNullOrWhiteSpace(value)) problems.Add(new("manifest-invalid", $"build.json needs a \"{name}\".", null, true));
                else if (value.Length > max) problems.Add(new("manifest-invalid", $"\"{name}\" is longer than {max} characters.", null, true));
                return value ?? "";
            }

            var name = Need("name", 160);
            var version = Need("version", 40);
            var entry = Need("entry", 400);
            var runtime = Need("runtime", 20);
            if (runtime.Length > 0 && runtime != "wasm") return Fail("runtime-unsupported", $"This Helios runs \"wasm\" apps; build.json says \"{runtime}\".");

            BundleLicense? license = null;
            if (root.TryGetProperty("license", out var l) && l.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(Text(l, "id")))
                license = new BundleLicense(Text(l, "id")!, Text(l, "termsUrl"), Text(l, "sourceUrl"));
            else problems.Add(new("manifest-invalid", "build.json needs a \"license\" with an \"id\".", null, true));

            var builds = new List<BundleBuild>();
            if (root.TryGetProperty("builds", out var b) && b.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in b.EnumerateArray())
                {
                    var target = Text(item, "target");
                    var file = Text(item, "file");
                    if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(file))
                    {
                        problems.Add(new("manifest-invalid", "Every build needs a \"target\" and a \"file\".", null, true));
                        continue;
                    }

                    int? memory = item.TryGetProperty("maxMemoryMb", out var m) && m.TryGetInt32(out var mb) ? mb : null;
                    builds.Add(new BundleBuild(target, file, Strings(item, "requires"), memory));
                }

                // An empty list is allowed: an app whose engine loads from outside has no WebAssembly file of its own. Helios adds such an app only when an admin turns on
                // "Build with no WebAssembly file" for it (see OutsideOptions), so this is the build's description, and the decision is the admin's.
            }
            else problems.Add(new("manifest-invalid", "build.json needs a \"builds\" list.", null, true));

            var files = new List<BundleFileEntry>();
            if (root.TryGetProperty("files", out var f) && f.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in f.EnumerateArray())
                {
                    var path = Text(item, "path");
                    if (string.IsNullOrWhiteSpace(path) || !item.TryGetProperty("size", out var s) || !s.TryGetInt64(out var size) || size < 0)
                    {
                        problems.Add(new("manifest-invalid", "Every listed file needs a \"path\" and a \"size\".", path, true));
                        continue;
                    }

                    var sha = Text(item, "sha256");
                    var chunks = item.TryGetProperty("chunks", out var c) && c.ValueKind == JsonValueKind.Array ? Strings(item, "chunks") : null;
                    int? chunkSize = item.TryGetProperty("chunkSize", out var cs) && cs.TryGetInt32(out var csv) ? csv : null;
                    if (sha is null && chunks is null) { problems.Add(new("manifest-invalid", "A listed file needs a \"sha256\", or \"chunkSize\" and \"chunks\".", path, true)); continue; }
                    if (sha is not null && !Hex64().IsMatch(sha)) { problems.Add(new("manifest-invalid", "\"sha256\" must be 64 hexadecimal characters.", path, true)); continue; }
                    if (chunks is not null && (chunkSize is null || chunks.Any(x => !Hex64().IsMatch(x)))) { problems.Add(new("manifest-invalid", "Chunks need a \"chunkSize\" and 64-character hashes.", path, true)); continue; }
                    files.Add(new BundleFileEntry(path, size, sha?.ToLowerInvariant(), chunkSize, chunks?.Select(x => x.ToLowerInvariant()).ToList()));
                }
            }
            else problems.Add(new("manifest-invalid", "build.json needs a \"files\" list.", null, true));

            // Start-up arguments the app's page passes to its engine: a list of strings (what is allowed in them is checked by the validator).
            List<string>? arguments = null;
            if (root.TryGetProperty("arguments", out var args))
            {
                if (args.ValueKind != JsonValueKind.Array || args.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) problems.Add(new("manifest-invalid", "\"arguments\" must be a list of text values.", null, true));
                else arguments = Strings(root, "arguments");
            }

            if (problems.Count > 0) return new ParseResult(null, problems);
            return new ParseResult(new BundleManifest(schema, name, version, Text(root, "publisher"), license!, runtime, entry, builds, Strings(root, "network"), files, Text(root, "notices"), arguments), problems);
        }

        static ParseResult Fail(string code, string message) => new(null, [new BundleIssue(code, message, null, true)]);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static List<string> Strings(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList()
            : [];

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex Hex64();
}
