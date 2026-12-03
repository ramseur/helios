// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Host.Library;
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Integration;

/// <summary>Build from source with the "emcc" recipe, with the compiler faked: what Helios copies, runs, packs and refuses.</summary>
public sealed class SourceBuildTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("helios-build-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Framework => Path.Combine(_root, "emscripten");
    private string Builds => Path.Combine(_root, "builds");

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private sealed class FakeCompiler(Func<ProcessSpec, int>? exit = null, bool writeOutput = true) : IProcessRunner
    {
        public List<ProcessSpec> Calls { get; } = [];

        public Task<int> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            Calls.Add(spec);
            var code = exit?.Invoke(spec) ?? 0;
            if (code == 0 && writeOutput)
            {
                var html = spec.Arguments[spec.Arguments.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(Path.GetDirectoryName(html)!);
                File.WriteAllText(html, "<html></html>");
                File.WriteAllText(Path.ChangeExtension(html, ".js"), "// glue");
                File.WriteAllBytes(Path.ChangeExtension(html, ".wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
            }
            return Task.FromResult(code);
        }
    }

    private void LayFramework()
    {
        foreach (var file in new[] { @"python\3.13.3_64bit\python.exe", @"node\24.19.0_64bit\node.exe", @"upstream\emscripten\emcc.py", ".emscripten" })
        {
            var path = Path.Combine(Framework, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    private void LayProject(string recipe = """
        { "schemaVersion": 1, "recipe": "emcc", "name": "Tiny", "version": "1.0", "license": "MIT",
          "termsUrl": "https://example.org/LICENSE", "sourceUrl": "https://example.org/src/abc",
          "emcc": { "sources": ["src/main.c"], "optimize": "O2" } }
        """)
    {
        Directory.CreateDirectory(Path.Combine(Project, "src"));
        File.WriteAllText(Path.Combine(Project, "src", "main.c"), "int main(void){return 0;}");
        File.WriteAllText(Path.Combine(Project, BuildRecipe.FileName), recipe);
        Directory.CreateDirectory(Path.Combine(Project, ".git"));
        File.WriteAllText(Path.Combine(Project, ".git", "config"), "secret-history");
        File.WriteAllText(Path.Combine(Project, ".env"), "SECRET=1");
    }

    private SourceBuildService Service(FakeCompiler compiler) => new(new BuildOptions(Builds), compiler, TimeProvider.System);

    [Fact]
    public async Task A_valid_project_is_copied_without_hidden_files_compiled_with_assembled_arguments_and_packed_into_a_checked_bundle()
    {
        LayFramework(); LayProject();
        var compiler = new FakeCompiler();

        var result = await Service(compiler).BuildAsync(Project, Framework, CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Fingerprint);
        Assert.True(BundleValidator.Validate(result.BundleFolder!).IsValid);
        Assert.True(File.Exists(Path.Combine(result.BundleFolder!, "app", "index.wasm")));
        Assert.True(File.Exists(Path.Combine(result.BundleFolder!, "build.json")));

        // the exact source stays beside the bundle, without hidden files, and the project itself was not touched
        Assert.True(File.Exists(Path.Combine(result.SourceFolder!, "src", "main.c")));
        Assert.False(Directory.Exists(Path.Combine(result.SourceFolder!, ".git")));
        Assert.False(File.Exists(Path.Combine(result.SourceFolder!, ".env")));
        Assert.True(File.Exists(Path.Combine(Project, ".env")));

        // Python runs the compiler's script on the copy, with only the arguments Helios assembled and the environment it gave
        var call = Assert.Single(compiler.Calls);
        Assert.EndsWith("python.exe", call.FileName);
        Assert.EndsWith("emcc.py", call.Arguments[0]);
        Assert.Equal(result.SourceFolder, call.WorkingDirectory);
        Assert.Contains("./src/main.c", call.Arguments);
        Assert.True(call.Timeout <= TimeSpan.FromMinutes(15));
        Assert.DoesNotContain(call.Environment.Keys, k => k.Contains("SECRET", StringComparison.OrdinalIgnoreCase) || k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith(Path.GetFullPath(Framework), call.Environment["PATH"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(Path.GetFullPath(Framework), ".emscripten"), call.Environment["EM_CONFIG"]);
    }

    [Fact]
    public async Task A_recipe_that_points_outside_the_project_or_asks_for_a_free_form_flag_never_runs_the_compiler()
    {
        LayFramework();
        LayProject("""{ "schemaVersion": 1, "recipe": "emcc", "name": "x", "version": "1", "license": "MIT", "emcc": { "sources": ["../outside.c"] } }""");
        var compiler = new FakeCompiler();

        var escaping = await Service(compiler).BuildAsync(Project, Framework, CancellationToken.None);
        Assert.False(escaping.Succeeded);
        Assert.Contains("aren't allowed", escaping.Message);

        File.WriteAllText(Path.Combine(Project, BuildRecipe.FileName),
            """{ "schemaVersion": 1, "recipe": "emcc", "name": "x", "version": "1", "license": "MIT", "emcc": { "sources": ["src/main.c"], "defines": ["A -Wl,--evil"] } }""");
        var flag = await Service(compiler).BuildAsync(Project, Framework, CancellationToken.None);
        Assert.False(flag.Succeeded);

        Assert.Empty(compiler.Calls);
        Assert.False(Directory.Exists(Builds) && Directory.EnumerateDirectories(Builds).Any(), "nothing is copied when the recipe is refused");
    }

    [Fact]
    public async Task A_missing_recipe_a_missing_framework_and_a_missing_project_are_refused_with_a_reason()
    {
        var compiler = new FakeCompiler();
        var service = Service(compiler);

        Assert.Contains("wasn't found", (await service.BuildAsync(Path.Combine(_root, "nope"), Framework, CancellationToken.None)).Message);

        LayProject();
        File.Delete(Path.Combine(Project, BuildRecipe.FileName));
        Assert.Contains("no helios-build.json", (await service.BuildAsync(Project, Framework, CancellationToken.None)).Message);

        LayProject();
        Assert.Contains("isn't installed", (await service.BuildAsync(Project, Framework, CancellationToken.None)).Message);
        Assert.Empty(compiler.Calls);
    }

    [Fact]
    public async Task A_failing_compiler_leaves_no_bundle_but_keeps_the_log_path_and_the_source()
    {
        LayFramework(); LayProject();

        var result = await Service(new FakeCompiler(exit: _ => 1)).BuildAsync(Project, Framework, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("exit code 1", result.Message);
        Assert.NotNull(result.LogPath);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(result.LogPath!)!, "bundle")));
        Assert.True(File.Exists(Path.Combine(result.SourceFolder!, "src", "main.c")));
    }

    [Fact]
    public async Task A_compiler_that_finishes_without_producing_the_app_is_a_failure_and_a_bad_wasm_is_refused()
    {
        LayFramework(); LayProject();

        var none = await Service(new FakeCompiler(writeOutput: false)).BuildAsync(Project, Framework, CancellationToken.None);
        Assert.False(none.Succeeded);
        Assert.Contains("didn't produce", none.Message);

        var bad = new FakeCompiler(exit: spec =>
        {
            var html = spec.Arguments[spec.Arguments.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(Path.GetDirectoryName(html)!);
            File.WriteAllText(html, "<html></html>");
            File.WriteAllText(Path.ChangeExtension(html, ".wasm"), "not wasm");
            return 0;
        }, writeOutput: false);
        var invalid = await Service(bad).BuildAsync(Project, Framework, CancellationToken.None);
        Assert.False(invalid.Succeeded);
        Assert.Contains("isn't a valid app bundle", invalid.Message);
        Assert.False(Directory.Exists(invalid.BundleFolder ?? Path.Combine(_root, "none")));
    }

    [Fact]
    public async Task A_project_that_contains_the_builds_folder_is_refused()
    {
        LayFramework(); LayProject();
        var service = new SourceBuildService(new BuildOptions(Path.Combine(Project, "builds")), new FakeCompiler(), TimeProvider.System);

        var result = await service.BuildAsync(Project, Framework, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("builds folder", result.Message);
    }
}
