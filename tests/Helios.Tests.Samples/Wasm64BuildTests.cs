// SPDX-License-Identifier: BUSL-1.1
using System.Text.Json;
using Helios.Host.Library;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Samples;

/// <summary>
/// Build from source with <c>"memory64": true</c>, using a real, installed Emscripten (the one Helios installs from Manage Library > Providers, or the folder the install test
/// leaves with HELIOS_FRAMEWORK_KEEP). It checks what a unit test cannot: that the compiler really produces a 64-bit-memory module through Helios's own build, and that the bundle
/// says so. Like the other sample tests it FAILS, never skips, when the setup is missing, with what to do.
///   $env:HELIOS_FRAMEWORK_INSTALLED = 'C:\hx\emscripten\7.0.1'; dotnet test tests/Helios.Tests.Samples --filter Wasm64
/// The first wasm64 build also builds Emscripten's 64-bit system libraries, which takes a few minutes; later builds reuse them.
/// </summary>
public sealed class Wasm64BuildTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-wasm64-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private const string Recipe = """
    {
      "schemaVersion": 1, "recipe": "emcc", "name": "Helios Wide", "version": "1.0.0", "license": "CC0-1.0",
      "termsUrl": "https://creativecommons.org/publicdomain/zero/1.0/legalcode", "sourceUrl": "https://github.com/ramseur/helios",
      "emcc": { "sources": ["main.c"], "optimize": "O2", "maximumMemoryMb": 8192, "memory64": true }
    }
    """;

    private const string Source = """
    #include <stdio.h>
    #include <emscripten/heap.h>
    int main(void)
    {
        printf("pointer bits: %d, heap may grow to %.0f MB\n", (int)(sizeof(void *) * 8), emscripten_get_heap_max() / 1048576.0);
        return 0;
    }
    """;

    private static long Leb(byte[] b, ref int at)
    {
        long value = 0; var shift = 0;
        while (true) { var x = b[at++]; value |= (long)(x & 0x7F) << shift; if ((x & 0x80) == 0) return value; shift += 7; }
    }

    /// <summary>The limits flags of the module's first memory (bit 2 is "64-bit"), read from the memory section, or from a memory import when the module imports its memory.</summary>
    private static int FirstMemoryFlags(byte[] wasm)
    {
        var at = 8; // after the magic number and version
        while (at < wasm.Length)
        {
            var id = wasm[at++]; var size = (int)Leb(wasm, ref at); var end = at + size;
            if (id == 5) { Leb(wasm, ref at); return wasm[at]; } // memory section: count, then the limits of the first memory
            if (id == 2)                                          // import section: look for a memory (kind 2)
            {
                var count = Leb(wasm, ref at);
                for (var i = 0; i < count; i++)
                {
                    for (var name = 0; name < 2; name++) { var length = (int)Leb(wasm, ref at); at += length; } // module name, field name (read the length first: "at += Leb(ref at)" would use the old position)
                    var kind = wasm[at++];
                    if (kind == 2) return wasm[at];
                    if (kind == 0) Leb(wasm, ref at);                              // function: a type index
                    else if (kind == 1) { at++; var f = wasm[at++]; Leb(wasm, ref at); if ((f & 1) != 0) Leb(wasm, ref at); } // table
                    else if (kind == 3) at += 2;                                   // global: type and mutability
                    else return -1;
                }
            }
            at = end;
        }
        return -1;
    }

    [Fact]
    public async Task A_memory64_project_builds_through_Helios_as_a_wasm64_bundle_with_64_bit_memory()
    {
        var framework = Environment.GetEnvironmentVariable("HELIOS_FRAMEWORK_INSTALLED");
        Assert.False(string.IsNullOrWhiteSpace(framework), @"Set HELIOS_FRAMEWORK_INSTALLED to an installed Emscripten folder, for example C:\hx\emscripten\7.0.1 (see the comment at the top of this test).");
        Assert.True(Directory.Exists(framework), $"{framework} is not a folder.");

        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        await File.WriteAllTextAsync(Path.Combine(project, "helios-build.json"), Recipe);
        await File.WriteAllTextAsync(Path.Combine(project, "main.c"), Source);

        var service = new SourceBuildService(new BuildOptions(Path.Combine(_dir, "builds")), new SystemProcessRunner(), TimeProvider.System);
        var build = await service.BuildAsync(project, framework!, CancellationToken.None);
        Assert.True(build.Succeeded, build.Message + " Log: " + (build.LogPath is { } l && File.Exists(l) ? string.Join(" | ", File.ReadLines(l).TakeLast(10)) : "none"));

        // The bundle says wasm64, not wasm32 ...
        var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(build.BundleFolder!, "build.json"))).RootElement;
        var targets = manifest.GetProperty("builds").EnumerateArray().Select(b => b.GetProperty("target").GetString()).ToList();
        Assert.Equal(["wasm64"], targets);
        Assert.True(Helios.Apps.BundleValidator.Validate(build.BundleFolder!).IsValid);

        // ... and the module itself really has 64-bit memory (flag bit 2 of its memory limits), with room to grow past 4 GB.
        var wasm = await File.ReadAllBytesAsync(Path.Combine(build.BundleFolder!, "app", "index.wasm"));
        Assert.Equal(new byte[] { 0x00, 0x61, 0x73, 0x6D }, wasm[..4]);
        var flags = FirstMemoryFlags(wasm);
        Assert.True(flags >= 0, "Found no memory in the module.");
        Assert.True((flags & 0x04) != 0, $"The module's memory is not 64-bit (limits flags {flags}).");

        // Optionally keep the bundle, to run it in a browser by hand: set HELIOS_WASM64_OUT to an empty folder.
        if (Environment.GetEnvironmentVariable("HELIOS_WASM64_OUT") is { Length: > 0 } keep)
        {
            Directory.CreateDirectory(keep);
            foreach (var file in Directory.EnumerateFiles(build.BundleFolder!, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(keep, Path.GetRelativePath(build.BundleFolder!, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
    }
}
