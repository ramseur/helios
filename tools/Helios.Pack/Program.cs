// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;

// Helios.Pack: writes build.json for a folder that already holds a ready-made WebAssembly web app in wasm/ and app/, then checks it.
//
//   dotnet run --project tools/Helios.Pack -- <folder> --name "My App" --version 1.0 --license "MIT"
//       --terms https://example.org/LICENSE --source https://example.org/repo/tree/<commit>
//       --entry app/index.html --build wasm32=app/module.wasm [--build wasm64=app/module64.wasm]
//       [--publisher "Someone"] [--network host[:port]]... [--notices app/NOTICES.txt]
//       [--argument <text>]...                         (a start-up argument the app's page passes to its engine, in order; repeat the option for each)
//       [--chunk-over-mb 64] [--chunk-size-mb 16]     (a file larger than the first is listed in chunks of the second size)
//
// Exit code 0 when the bundle is valid (warnings are printed), 1 when it is not, 2 when the arguments are wrong.

static int Usage(string problem)
{
    Console.Error.WriteLine(problem);
    Console.Error.WriteLine("Usage: Helios.Pack <folder> --name <text> --version <text> --license <spdx> --entry <path> --build <target>=<file> [--build ...]");
    Console.Error.WriteLine("       [--publisher <text>] [--terms <https link>] [--source <https link>] [--network <host>]... [--notices <path>]");
    Console.Error.WriteLine("       [--chunk-over-mb <n>] [--chunk-size-mb <n>] [--argument <text>]...");
    return 2;
}

if (args.Length == 0 || args[0].StartsWith("--")) return Usage("Say which folder to pack first.");

var folder = args[0];
string? name = null, version = null, publisher = null, license = null, terms = null, source = null, entry = null, notices = null;
var builds = new List<PackBuild>();
var network = new List<string>();
var arguments = new List<string>();
long chunkOver = BundlePacker.DefaultChunkOverBytes;
var chunkSize = BundlePacker.DefaultChunkSize;

for (var i = 1; i < args.Length; i++)
{
    var key = args[i];
    if (!key.StartsWith("--") || i + 1 >= args.Length) return Usage($"Unexpected argument: {key}");
    var value = args[++i];
    switch (key)
    {
        case "--name": name = value; break;
        case "--version": version = value; break;
        case "--publisher": publisher = value; break;
        case "--license": license = value; break;
        case "--terms": terms = value; break;
        case "--source": source = value; break;
        case "--entry": entry = value; break;
        case "--notices": notices = value; break;
        case "--chunk-over-mb":
            if (!long.TryParse(value, out var over) || over < 1 || over > 1_000_000) return Usage("--chunk-over-mb needs a whole number of megabytes.");
            chunkOver = over * 1024 * 1024; break;
        case "--chunk-size-mb":
            if (!int.TryParse(value, out var sizeMb) || sizeMb < 1 || sizeMb > 256) return Usage("--chunk-size-mb needs a whole number from 1 to 256.");
            chunkSize = sizeMb * 1024 * 1024; break;
        case "--network": network.Add(value); break;
        case "--argument": arguments.Add(value); break;
        case "--build":
            var parts = value.Split('=', 2);
            if (parts.Length != 2) return Usage("--build needs target=file, for example wasm32=app/module.wasm");
            builds.Add(new PackBuild(parts[0], parts[1]));
            break;
        default: return Usage($"Unknown option: {key}");
    }
}

if (name is null || version is null || license is null || entry is null || builds.Count == 0)
    return Usage("--name, --version, --license, --entry and at least one --build are required.");

var report = BundlePacker.Pack(folder, new PackRequest(name, version, publisher, license, terms, source, entry, builds, network, notices, chunkOver, chunkSize, arguments));

foreach (var issue in report.Issues)
    Console.WriteLine($"{(issue.IsError ? "ERROR  " : "warning")} {issue.Code}{(issue.Path is null ? "" : " [" + issue.Path + "]")}: {issue.Message}");

if (!report.IsValid)
{
    Console.WriteLine("Not a valid bundle.");
    return 1;
}

Console.WriteLine($"Valid bundle: {report.Manifest!.Name} {report.Manifest.Version}, {report.Manifest.Files.Count} files, {report.Manifest.Builds.Count} build(s).");
Console.WriteLine($"Fingerprint: {report.Fingerprint}");
return 0;
