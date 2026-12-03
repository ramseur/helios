// SPDX-License-Identifier: BUSL-1.1
using System.Text.RegularExpressions;

namespace Helios.Apps;

/// <summary>A WebAssembly file found in a folder and whether its memory is 32 or 64 bit.</summary>
public sealed record FoundWasm(string Path, int Bits)
{
    public string Target => Bits == 64 ? "wasm64" : "wasm32";
}

/// <summary>What Helios found when it looked inside a folder that holds a ready-made web app, so it asks only what it cannot know.</summary>
/// <param name="Problem">Why the folder cannot be set up (no app folder inside, nothing to open), or null.</param>
/// <param name="Pages">The pages (<c>.html</c>) in the app folder, the likeliest first, as paths such as <c>app/index.html</c>.</param>
/// <param name="Notices">Files that look like a notices or license file.</param>
/// <param name="OutsideHosts">Hosts the pages ask for scripts, styles or other files (never contacted: only read from the pages' text).</param>
public sealed record FolderFinding(
    string Root, string? Problem, bool HasBuildJson, int Files, long Bytes, IReadOnlyList<string> Pages, IReadOnlyList<FoundWasm> Wasm,
    IReadOnlyList<string> Notices, int Links, int Hidden, IReadOnlyList<string> OutsideHosts, IReadOnlyList<string> OutsideFiles)
{
    public string SuggestedName => new DirectoryInfo(Root).Name;
}

/// <summary>Reads a folder (names, sizes, the start of each WebAssembly file, the text of the pages) and runs nothing in it.</summary>
public static partial class FolderScan
{
    private static readonly string[] BundleFolders = ["wasm", "app"];
    private const long MaxPageBytes = 2L * 1024 * 1024;
    private const int MaxHosts = 12;

    [GeneratedRegex(@"(?:src|href)\s*=\s*[""']\s*(?:https?:)?//([A-Za-z0-9.\-]+(?::\d+)?)(/[^""'\s>]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex Reference();

    public static FolderFinding Scan(string root)
    {
        var folders = BundleFolders.Select(n => Path.Combine(root, n)).Where(Directory.Exists).ToList();
        var hasManifest = File.Exists(Path.Combine(root, BundleValidator.ManifestFile));
        if (!folders.Any(f => string.Equals(Path.GetFileName(f), "app", StringComparison.OrdinalIgnoreCase)))
            return new(root, "This folder has no app folder inside. Helios needs the app's own files in a folder called app (and any extra WebAssembly files in one called wasm). Move them there, or choose the folder that holds it.",
                hasManifest, 0, 0, [], [], [], 0, 0, [], []);

        long bytes = 0; var files = 0; var links = 0; var hidden = 0;
        var pages = new List<string>(); var wasm = new List<FoundWasm>(); var notices = new List<string>();
        var references = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); var outsideFiles = new List<string>();

        foreach (var path in folders.SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories)).OrderBy(p => p, StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (info.LinkTarget is not null) { links++; continue; }
            if (info.Attributes.HasFlag(FileAttributes.Hidden) || info.Name.StartsWith('.')) hidden++;
            files++; bytes += info.Length;

            if (info.Extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || info.Extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            {
                if (relative.StartsWith("app/", StringComparison.OrdinalIgnoreCase)) pages.Add(relative);
                if (info.Length <= MaxPageBytes)
                    foreach (Match m in Reference().Matches(File.ReadAllText(path)))
                    {
                        var host = m.Groups[1].Value.ToLowerInvariant();
                        references[host] = references.GetValueOrDefault(host) + 1;
                        if (outsideFiles.Count < 40) outsideFiles.Add(host + m.Groups[2].Value);
                    }
            }
            else if (info.Extension.Equals(".wasm", StringComparison.OrdinalIgnoreCase))
            {
                // Any file that is a well-formed module is a build, whether its memory is its own or imported; one with no memory to read is taken as 32-bit.
                try
                {
                    using var s = info.OpenRead();
                    if (WasmModule.Check(s) is null) { s.Position = 0; wasm.Add(new(relative, WasmModule.Bits(s) ?? 32)); }
                }
                catch (IOException) { }
            }
            else if (Regex.IsMatch(info.Name, @"^(NOTICE|NOTICES|LICENSE|LICENCE|COPYING)", RegexOptions.IgnoreCase) && info.Length < 4 * 1024 * 1024)
                notices.Add(relative);
        }

        pages = pages.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(p => p, StringComparer.Ordinal).ToList();
        wasm = wasm.OrderBy(w => w.Path.StartsWith("app/", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(w => w.Path, StringComparer.Ordinal).ToList();
        notices = notices.OrderBy(n => n.Count(c => c == '/')).ThenBy(n => n, StringComparer.Ordinal).ToList();

        string? problem = null;
        if (pages.Count == 0) problem = "There is no page to open in the app folder: Helios needs an .html file in it, such as app/index.html.";
        return new(root, problem, hasManifest, files, bytes, pages, wasm, notices, links, hidden, references.OrderByDescending(r => r.Value).Take(MaxHosts).Select(r => r.Key).ToList(), outsideFiles);
    }
}
