// SPDX-License-Identifier: BUSL-1.1
using System.Text.Json;
using System.Text.RegularExpressions;
using Helios.Domain;

namespace Helios.Apps;

/// <summary>What an <c>emcc</c> recipe asks Emscripten to compile. Only these structured fields exist: no free-form compiler flags reach the command.</summary>
/// <param name="Sources">C or C++ files inside the project.</param>
/// <param name="Includes">Folders inside the project searched for headers.</param>
/// <param name="Defines">Preprocessor definitions, NAME or NAME=value.</param>
/// <param name="Optimize">O0, O1, O2, O3, Os or Oz.</param>
/// <param name="MaximumMemoryMb">Upper limit for memory growth, or null for the compiler's default.</param>
/// <param name="Memory64">Build for 64-bit addressing (wasm64, Memory64): memory can grow past 4 GB, up to 16 GB. Needs a browser with Memory64.</param>
/// <param name="Shell">An HTML page inside the project to use instead of Emscripten's default.</param>
/// <param name="Preload">Files or folders inside the project packed into the app as its read-only data.</param>
public sealed record EmccRecipe(
    IReadOnlyList<string> Sources, IReadOnlyList<string> Includes, IReadOnlyList<string> Defines, string Optimize,
    bool MemoryGrowth, int? MaximumMemoryMb, bool Memory64, string? Shell, IReadOnlyList<string> Preload);

/// <summary>
/// <c>helios-build.json</c>: how a project says how to build itself for Build from source, plus what the license notice standard needs about the result.
/// The first recipe is "emcc": Helios assembles the compiler command itself from these fields (never a shell, never a string from the file passed as-is),
/// and accepts only paths inside the project. Every path is checked by <see cref="Check"/> against the project folder before anything runs.
/// </summary>
public sealed partial record BuildRecipe(
    int SchemaVersion, string Name, string Version, string? Publisher, string License, string? TermsUrl, string? SourceUrl,
    string? Notices, IReadOnlyList<string> Network, string Recipe, EmccRecipe Emcc, IReadOnlyList<string>? Arguments = null)
{
    public const string FileName = "helios-build.json";
    public const int CurrentSchema = 1;
    public const int MaxBytes = 256 * 1024;
    private static readonly string[] Levels = ["O0", "O1", "O2", "O3", "Os", "Oz"];
    private static readonly string[] SourceExtensions = [".c", ".cc", ".cpp", ".cxx", ".c++"];

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(=[A-Za-z0-9_.\-]{0,64})?$")]
    private static partial Regex DefinePattern();

    public sealed record ParseResult(BuildRecipe? Recipe, IReadOnlyList<BundleIssue> Problems);

    public static ParseResult Parse(string json)
    {
        var problems = new List<BundleIssue>();
        void Bad(string message) => problems.Add(new("recipe-invalid", message, null, true));

        if (json.Length > MaxBytes) return new(null, [new("recipe-invalid", $"{FileName} is larger than {MaxBytes / 1024} KB.", null, true)]);
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }); }
        catch (JsonException e) { return new(null, [new("recipe-invalid", $"{FileName} is not valid JSON: {e.Message}", null, true)]); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(null, [new("recipe-invalid", $"{FileName} must be a JSON object.", null, true)]);

            if (!root.TryGetProperty("schemaVersion", out var sv) || !sv.TryGetInt32(out var schema)) Bad("It needs a schemaVersion number.");
            else if (schema != CurrentSchema) Bad($"It uses schema {schema}; this Helios reads schema {CurrentSchema}.");

            string Need(JsonElement from, string name, int max)
            {
                var value = Text(from, name);
                if (string.IsNullOrWhiteSpace(value)) Bad($"It needs a \"{name}\".");
                else if (value.Length > max) Bad($"\"{name}\" is longer than {max} characters.");
                return value ?? "";
            }

            var name = Need(root, "name", 100);
            var version = Need(root, "version", 50);
            var license = Need(root, "license", 200);
            var recipe = Need(root, "recipe", 20);
            if (recipe.Length > 0 && recipe != "emcc") Bad($"The recipe \"{recipe}\" isn't supported; only \"emcc\" is.");

            EmccRecipe? emcc = null;
            if (root.TryGetProperty("emcc", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var sources = List(e, "sources", problems);
                if (sources.Count == 0) Bad("\"emcc.sources\" must list at least one source file.");
                var optimize = Text(e, "optimize") ?? "O2";
                if (!Levels.Contains(optimize)) Bad($"\"emcc.optimize\" must be one of {string.Join(", ", Levels)}.");
                int? maximum = e.TryGetProperty("maximumMemoryMb", out var mm) && mm.TryGetInt32(out var mb) ? mb : null;
                if (maximum is < 16 or > 16384) Bad("\"emcc.maximumMemoryMb\" must be between 16 and 16384.");
                var memory64 = e.TryGetProperty("memory64", out var m64) && m64.ValueKind == JsonValueKind.True;
                if (e.TryGetProperty("memory64", out var m64Raw) && m64Raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Bad("\"emcc.memory64\" must be true or false.");
                if (!memory64 && maximum > 4096) Bad("\"emcc.maximumMemoryMb\" above 4096 needs \"memory64\": true (a 32-bit build cannot address more than 4 GB).");
                var defines = List(e, "defines", problems);
                foreach (var d in defines.Where(d => !DefinePattern().IsMatch(d))) Bad($"The definition \"{d}\" isn't allowed: use NAME or NAME=value with letters, digits, _ . -.");
                emcc = new EmccRecipe(sources, List(e, "includes", problems), defines, optimize, !e.TryGetProperty("memoryGrowth", out var g) || g.ValueKind != JsonValueKind.False,
                    maximum, memory64, Text(e, "shell"), List(e, "preload", problems));
            }
            else if (recipe == "emcc") Bad("It needs an \"emcc\" section.");

            if (problems.Count > 0 || emcc is null) return new(null, problems);
            return new(new BuildRecipe(CurrentSchema, name, version, Text(root, "publisher"), license, Text(root, "termsUrl"), Text(root, "sourceUrl"),
                Text(root, "notices"), List(root, "network", problems), recipe, emcc, root.TryGetProperty("arguments", out _) ? List(root, "arguments", problems) : null), problems);
        }
    }

    /// <summary>Checks every path against the project folder: inside it, not a link, and (for sources and the shell) an existing file of the right kind.</summary>
    public IReadOnlyList<BundleIssue> Check(string projectFolder)
    {
        var issues = new List<BundleIssue>();
        var root = LibraryPaths.NormalizeRoot(projectFolder);
        if (root is null || !Directory.Exists(root)) return [new("folder-missing", "The project folder wasn't found.", null, true)];

        void Path_(string relative, string what, bool file, bool dir, string[]? extensions = null)
        {
            var full = LibraryPaths.Resolve(root, relative);
            if (full is null) { issues.Add(new("path-unsafe", $"{what} \"{relative}\" is not allowed: it is absolute, goes up a folder, or leads out of the project.", relative, true)); return; }
            if (new FileInfo(full).LinkTarget is not null || new DirectoryInfo(full).LinkTarget is not null) { issues.Add(new("path-unsafe", $"{what} \"{relative}\" is a link.", relative, true)); return; }
            if (file && File.Exists(full))
            {
                if (extensions is not null && !extensions.Contains(System.IO.Path.GetExtension(full).ToLowerInvariant()))
                    issues.Add(new("source-type", $"{what} \"{relative}\" isn't a type Helios compiles ({string.Join(" ", extensions)}).", relative, true));
                return;
            }
            if (dir && Directory.Exists(full)) return;
            issues.Add(new("path-missing", $"{what} \"{relative}\" wasn't found in the project.", relative, true));
        }

        foreach (var s in Emcc.Sources) Path_(s, "The source file", file: true, dir: false, SourceExtensions);
        foreach (var i in Emcc.Includes) Path_(i, "The include folder", file: false, dir: true);
        foreach (var p in Emcc.Preload) Path_(p, "The preload path", file: true, dir: true);
        if (Emcc.Shell is { } shell) Path_(shell, "The shell page", file: true, dir: false, [".html", ".htm"]);
        if (Notices is { } notices) Path_(notices, "The notices file", file: true, dir: false);
        return issues;
    }

    /// <summary>
    /// The compiler's arguments. Paths are relative to the project folder (the compiler runs there), the output is an absolute path in the build's own
    /// folder. Each path is given a "./" prefix so one that begins with "-" can never be read as a flag.
    /// </summary>
    public IReadOnlyList<string> EmccArguments(string outputHtml)
    {
        var args = new List<string>();
        foreach (var s in Emcc.Sources) args.Add(Dot(s));
        args.Add("-" + Emcc.Optimize);
        foreach (var i in Emcc.Includes) args.Add("-I" + Dot(i));
        foreach (var d in Emcc.Defines) args.Add("-D" + d);
        if (Emcc.Memory64) args.Add("-sMEMORY64=1");
        if (Emcc.MemoryGrowth) args.Add("-sALLOW_MEMORY_GROWTH=1");
        if (Emcc.MaximumMemoryMb is { } mb) args.Add($"-sMAXIMUM_MEMORY={mb}mb");
        if (Emcc.Shell is { } shell) { args.Add("--shell-file"); args.Add(Dot(shell)); }
        foreach (var p in Emcc.Preload) { args.Add("--preload-file"); args.Add(Dot(p)); }
        args.Add("-o");
        args.Add(outputHtml);
        return args;
    }

    private static string Dot(string relative) => "./" + (LibraryPaths.NormalizeRelative(relative) ?? throw new ArgumentException("Check the recipe first.")).Replace('\\', '/');

    private static string? Text(JsonElement from, string name) => from.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static List<string> List(JsonElement from, string name, List<BundleIssue> problems)
    {
        var list = new List<string>();
        if (!from.TryGetProperty(name, out var array)) return list;
        if (array.ValueKind != JsonValueKind.Array) { problems.Add(new("recipe-invalid", $"\"{name}\" must be a list of text.", null, true)); return list; }
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 and <= 300 } text && list.Count < 500) list.Add(text);
            else problems.Add(new("recipe-invalid", $"\"{name}\" must hold only short text values.", null, true));
        }
        return list;
    }
}
