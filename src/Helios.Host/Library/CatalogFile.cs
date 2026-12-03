// SPDX-License-Identifier: BUSL-1.1
using System.Text.Json;
using System.Text.RegularExpressions;
using Helios.Apps;

namespace Helios.Host.Library;

/// <summary>
/// One file of a catalog app. Most are downloaded: where it is (<c>Url</c>), how big it must be and the SHA-256 it must have; nothing is added unless every file matches. A file Helios
/// itself provides (a small page that makes a library usable as an app) carries its text in the catalog (<c>Text</c>, no <c>Url</c>); its size and SHA-256 must still match the text.
/// </summary>
public sealed record CatalogFileEntry(string Path, string? Url, long Size, string Sha256, string? Text = null);

/// <summary>
/// What Helios needs about a catalog app beyond what the desktop Catalog app reads from the same file. An entry is one of three kinds: <b>downloaded</b> (it has <c>Files</c>),
/// <b>local</b> (it ships beside Helios, such as Helios Check) or <b>blocked</b> (listed, with the reason it cannot be added yet). <c>Needs</c> names the outside access options the app asks for
/// (the review offers them, ticked, for the admin to approve with the build). <c>Conditions</c> is the plain-words summary of what the license asks of whoever runs the app
/// (a credit, where its files must come from), shown on the review with a link to the terms.
/// </summary>
public sealed record CatalogHelios(
    string? Category, string? Name, string? TermsUrl, string? SourceUrl, string? Entry, IReadOnlyList<BundleBuild>? Builds, IReadOnlyList<string>? Network,
    string? Notices, IReadOnlyList<CatalogFileEntry>? Files, string? Blocked, string? Local, IReadOnlyList<string>? Needs = null, string? Conditions = null);

/// <summary>One item of <c>catalog.json</c>. The desktop Catalog app reads the same file and ignores the <c>helios</c> section; Helios ignores the fields it does not know.</summary>
public sealed record CatalogItem(
    string Id, string Title, string Tagline, string Genre, string? Publisher, string? Version, string License, long SizeBytes, CatalogHelios Helios)
{
    public bool IsLocal => Helios.Local is not null;
    public bool IsBlocked => Helios.Blocked is not null;
    public string Category => Helios.Category ?? Genre;
    public string AppName => Helios.Name ?? Title;

    /// <summary>The hosts the files come from. A redirect is followed only to one of these.</summary>
    public IReadOnlySet<string> Hosts => (Helios.Files ?? []).Where(f => f.Url is not null).Select(f => new Uri(f.Url!).Host).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The total size of the files to download (what the entry says when it has none, for a blocked one).</summary>
    public long DownloadBytes => Helios.Files is { Count: > 0 } files ? files.Sum(f => f.Size) : SizeBytes;
}

/// <summary>Reads the catalog that ships with Helios. An entry that is not complete or safe is left out and said so in the log, so one bad entry does not hide the rest.</summary>
public sealed partial class CatalogFile
{
    public const string FileName = "catalog.json";
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha();

    public IReadOnlyList<CatalogItem> Items { get; }
    public IReadOnlyList<string> Problems { get; }

    public CatalogFile(IReadOnlyList<CatalogItem> items, IReadOnlyList<string> problems)
    {
        Items = items;
        Problems = problems;
    }

    public CatalogItem? Find(string? id) => Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));

    public static CatalogFile Empty => new([], []);

    public static CatalogFile Load(string path)
    {
        if (!File.Exists(path)) return Empty;
        try { return Parse(File.ReadAllText(path)); }
        catch (IOException e) { return new([], [$"The catalog could not be read: {e.Message}"]); }
    }

    public static CatalogFile Parse(string json)
    {
        List<CatalogItem>? read;
        try { read = JsonSerializer.Deserialize<List<CatalogItem>>(json, Options); }
        catch (JsonException e) { return new([], [$"The catalog is not valid JSON: {e.Message}"]); }

        var items = new List<CatalogItem>();
        var problems = new List<string>();
        foreach (var item in read ?? [])
        {
            if (Check(item, items) is { } problem) problems.Add($"{item?.Id ?? "(no id)"}: {problem}");
            else items.Add(item!);
        }

        return new(items, problems);
    }

    private static string? Check(CatalogItem? item, List<CatalogItem> seen)
    {
        if (item is null || item.Helios is null) return "it has no helios section.";
        if (!IdPattern().IsMatch(item.Id ?? "")) return "the id must be lower case letters, digits and dashes.";
        if (seen.Any(s => s.Id == item.Id)) return "the id is used twice.";
        if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.License)) return "it needs a title and a license.";
        if (item.IsLocal || (item.IsBlocked && item.Helios.Files is not { Count: > 0 })) return null;   // a blocked entry may list its files already; if it does they are checked like any other

        var h = item.Helios;
        if (h.Needs?.FirstOrDefault(n => Helios.Domain.OutsideOptions.Find(n) is not { Built: true }) is { } unknown) return $"it needs \"{unknown}\", which is not an outside access option Helios has.";
        if (h.Files is not { Count: > 0 } files) return "it lists no files to download.";
        if (string.IsNullOrWhiteSpace(h.Entry) || h.Builds is null) return "it needs an entry page and its builds.";
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            if (!Sha().IsMatch(f.Sha256 ?? "")) return $"{f.Path}: it needs a SHA-256.";
            if (f.Text is not null)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(f.Text);
                if (f.Url is not null) return $"{f.Path}: a file that carries its text has no address.";
                if (bytes.Length != f.Size || !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) return $"{f.Path}: its size or SHA-256 does not match its text.";
            }
            else if (!Uri.TryCreate(f.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return $"{f.Path}: the address must be https.";
            if (f.Size < 0) return $"{f.Path}: the size is not valid.";
            var relative = Helios.Domain.LibraryPaths.NormalizeRelative(f.Path)?.Replace('\\', '/');
            if (relative is null || !(relative.StartsWith("app/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("wasm/", StringComparison.OrdinalIgnoreCase))) return $"{f.Path}: files go in the app or wasm folder.";
            if (!paths.Add(relative)) return $"{f.Path}: listed twice.";
        }

        return null;
    }
}
