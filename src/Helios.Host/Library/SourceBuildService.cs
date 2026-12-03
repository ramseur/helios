// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;
using Helios.Providers.Runtime.Install;
using static Helios.Providers.Runtime.Install.FolderCleanup;

namespace Helios.Host.Library;

/// <summary>Where builds happen: one folder per build under <paramref name="Root"/> (<c>data/builds</c>), never inside a library folder.</summary>
public sealed record BuildOptions(string Root);

public sealed record BuildResult(
    bool Succeeded, string Message, string? BundleFolder, string? Fingerprint, string? SourceFolder, string? LogPath, IReadOnlyList<BundleIssue> Issues);

/// <summary>
/// Build from source, first recipe ("emcc"). A project folder an admin owns or is licensed to build is read for its <c>helios-build.json</c>; every path in it
/// is checked; the project is copied into an isolated folder of its own (the exact source stays there, for the license notice standard); the framework's
/// compiler is run on the copy with arguments Helios assembles itself (no shell, a scrubbed environment, a time limit, output logged); and the result is
/// packed into a bundle and checked by the same validator every app goes through. <b>This is not a security boundary</b>: the compiler runs as the Helios
/// account, so the admin must trust the source. Limits for memory and processes are not set yet (doc/plan.md).
/// </summary>
public sealed class SourceBuildService(BuildOptions options, IProcessRunner processes, TimeProvider clock)
{
    public static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(15);
    public const int MaxProjectFiles = 20_000;
    public const long MaxProjectBytes = 500L * 1024 * 1024;
    public const long MaxOutputBytes = 1024L * 1024 * 1024;

    /// <param name="onStep">Told when the build moves on: 1 copy the project, 2 compile, 3 check and pack the result.</param>
    /// <param name="onLog">Told where the compiler's output is being written, before the compiler starts, so a page can show its latest lines while it runs.</param>
    public async Task<BuildResult> BuildAsync(string projectFolder, string frameworkDir, CancellationToken ct, Action<int>? onStep = null, Action<string>? onLog = null)
    {
        BuildResult Fail(string message, IReadOnlyList<BundleIssue>? issues = null, string? log = null, string? source = null) =>
            new(false, message, null, null, source, log, issues ?? []);

        var project = LibraryPaths.NormalizeRoot(projectFolder);
        if (project is null || !Directory.Exists(project)) return Fail("The project folder wasn't found.");
        if (LibraryPaths.IsInside(project, Path.GetFullPath(options.Root)))
            return Fail("The project folder can't contain Helios's builds folder.");

        // ---- the recipe, and every path in it
        var file = Path.Combine(project, BuildRecipe.FileName);
        if (!File.Exists(file) || new FileInfo(file).LinkTarget is not null) return Fail($"The project has no {BuildRecipe.FileName}.");
        if (new FileInfo(file).Length > BuildRecipe.MaxBytes) return Fail($"{BuildRecipe.FileName} is too large.");
        var parsed = BuildRecipe.Parse(await File.ReadAllTextAsync(file, ct));
        if (parsed.Recipe is not { } recipe) return Fail($"{BuildRecipe.FileName} has problems: {BundleIssue.Describe(parsed.Problems)}", parsed.Problems);
        var problems = recipe.Check(project);
        if (problems.Count > 0) return Fail($"The recipe points at things that aren't allowed or aren't there: {BundleIssue.Describe(problems)}", problems);

        // ---- the framework
        var layout = FrameworkLayout.Find(frameworkDir);
        if (layout is null) return Fail("Emscripten isn't installed, or its folder is incomplete. Install it under Providers first.");

        // ---- an isolated folder for this build, holding a copy of the source
        var id = $"{clock.GetUtcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var dir = Path.Combine(Path.GetFullPath(options.Root), id);
        var source = Path.Combine(dir, "source");
        var bundle = Path.Combine(dir, "bundle");
        var log = Path.Combine(dir, "build.log");
        Directory.CreateDirectory(dir);
        onStep?.Invoke(1);
        try
        {
            if (CopyProject(project, source) is { } tooBig) return Fail(tooBig, source: source);

            onStep?.Invoke(2);
            onLog?.Invoke(log);
            // ---- compile: the framework's Python runs the compiler's script with the assembled arguments
            var output = Path.Combine(bundle, "app", "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var exit = await processes.RunAsync(new ProcessSpec(
                layout.Python, [layout.EmccScript, .. recipe.EmccArguments(output)], source, layout.Environment(dir), BuildTimeout, log), ct);
            if (exit != 0) { DeleteQuietly(bundle); return Fail($"The compiler failed (exit code {exit}). Its output is in {log}.", log: log, source: source); }

            var wasm = Path.Combine(bundle, "app", "index.wasm");
            if (!File.Exists(output) || !File.Exists(wasm)) { DeleteQuietly(bundle); return Fail($"The compiler finished but didn't produce index.html and index.wasm. Its output is in {log}.", log: log, source: source); }
            if (Directory.EnumerateFiles(bundle, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) > MaxOutputBytes)
            { DeleteQuietly(bundle); return Fail("The build's output is larger than 1 GB, so it was discarded.", log: log, source: source); }

            onStep?.Invoke(3);
            // ---- pack and check it like any other app
            string? notices = null;
            if (recipe.Notices is { } notice)
            {
                var name = "NOTICES-" + Path.GetFileName(notice);
                File.Copy(LibraryPaths.Resolve(source, notice)!, Path.Combine(bundle, "app", name), overwrite: true);
                notices = "app/" + name;
            }

            var report = BundlePacker.Pack(bundle, new PackRequest(recipe.Name, recipe.Version, recipe.Publisher, recipe.License, recipe.TermsUrl, recipe.SourceUrl,
                "app/index.html", [new PackBuild(recipe.Emcc.Memory64 ? "wasm64" : "wasm32", "app/index.wasm")], recipe.Network, notices, Arguments: recipe.Arguments));
            if (!report.IsValid) { DeleteQuietly(bundle); return Fail($"The build isn't a valid app bundle: {report.Describe()}", report.Issues, log, source); }

            var gate = BundleGate.Check(bundle, null);
            return new BuildResult(true, $"Built {recipe.Name} {recipe.Version}.", bundle, gate.Fingerprint, source, log, report.Issues);
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(bundle);
            throw;
        }
        catch (InstallException ex)
        {
            DeleteQuietly(bundle);
            return Fail(ex.Message, log: log, source: source);
        }
    }

    /// <summary>Copies the project's files (not hidden ones, links or special files) into the build's own folder. Returns a reason if it is too big.</summary>
    private static string? CopyProject(string project, string destination)
    {
        var files = 0;
        long bytes = 0;
        string? Walk(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
            {
                if (entry.Name.StartsWith('.') || entry.LinkTarget is not null) continue;
                if (entry.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry is DirectoryInfo sub) { if (Walk(sub.FullName, Path.Combine(to, sub.Name)) is { } why) return why; continue; }
                var info = (FileInfo)entry;
                if (++files > MaxProjectFiles) return $"The project has more than {MaxProjectFiles} files.";
                bytes += info.Length;
                if (bytes > MaxProjectBytes) return "The project is larger than 500 MB.";
                info.CopyTo(Path.Combine(to, info.Name));
            }
            return null;
        }

        return Walk(project, destination);
    }

    
}

/// <summary>Where the pieces of an installed Emscripten are: the Python and compiler script that run builds, and the environment they need.</summary>
public sealed record FrameworkLayout(string Directory, string Python, string Node, string EmccScript, string Config)
{
    public static FrameworkLayout? Find(string directory)
    {
        var dir = Path.GetFullPath(directory);
        var python = First(Path.Combine(dir, "python"), "python.exe");
        var node = First(Path.Combine(dir, "node"), "node.exe");
        var emcc = Path.Combine(dir, "upstream", "emscripten", "emcc.py");
        var config = Path.Combine(dir, ".emscripten");
        return python is null || node is null || !File.Exists(emcc) || !File.Exists(config) ? null : new FrameworkLayout(dir, python, node, emcc, config);
    }

    private static string? First(string folder, string file) =>
        System.IO.Directory.Exists(folder) ? System.IO.Directory.EnumerateDirectories(folder).Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists) : null;

    /// <summary>The scrubbed environment for a build: machine settings only, temp and home inside the build's own folder, and the compiler's own variables.</summary>
    public Dictionary<string, string> Environment(string buildDir)
    {
        var env = FrameworkInstaller.Environment(buildDir);
        env.Remove("EMSDK_KEEP_DOWNLOADS");
        env["EMSDK"] = Directory.Replace('\\', '/');
        env["EMSDK_NODE"] = Node;
        env["EMSDK_PYTHON"] = Python;
        env["EM_CONFIG"] = Config;
        env["PATH"] = string.Join(';', Directory, Path.GetDirectoryName(Node)!, Path.GetDirectoryName(EmccScript)!, env["PATH"]);
        return env;
    }
}
