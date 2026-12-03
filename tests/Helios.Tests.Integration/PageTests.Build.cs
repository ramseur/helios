// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Domain;
using Helios.Host.Library;
using Helios.Providers.Runtime.Install;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Helios.Tests.Integration;

/// <summary>Build from source in the admin pages, with the compiler faked: an admin builds a project, adds the result as an app, and refusals are shown.</summary>
public sealed partial class PageTests
{
    private const string BuildPage = "/Admin/Library/Build";

    private sealed class FakeBuildCompiler(Exception? fail = null) : IProcessRunner
    {
        public List<ProcessSpec> Calls { get; } = [];

        public Task<int> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            Calls.Add(spec);
            if (fail is not null) throw fail;
            var html = spec.Arguments[spec.Arguments.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(Path.GetDirectoryName(html)!);
            File.WriteAllText(html, "<html></html>");
            File.WriteAllBytes(Path.ChangeExtension(html, ".wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
            return Task.FromResult(0);
        }
    }

    private string LayBuildProject(string recipe)
    {
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        File.WriteAllText(Path.Combine(project, "src", "main.c"), "int main(void){return 0;}");
        File.WriteAllText(Path.Combine(project, "helios-build.json"), recipe);
        return project;
    }

    private const string GoodRecipe = """
        { "schemaVersion": 1, "recipe": "emcc", "name": "Tiny", "version": "1.0", "license": "MIT",
          "termsUrl": "https://example.org/LICENSE", "sourceUrl": "https://example.org/src/abc",
          "emcc": { "sources": ["src/main.c"] } }
        """;

    /// <summary>A host whose Emscripten counts as installed (a laid-out folder and an install record) and whose compiler is the fake above.</summary>
    private async Task<FakeBuildCompiler> HostWithEmscriptenAsync(Exception? fail = null)
    {
        var compiler = new FakeBuildCompiler(fail);
        await HostWithEmscriptenAsync((IProcessRunner)compiler);
        return compiler;
    }

    /// <summary>The same host, with any compiler the test brings.</summary>
    private async Task HostWithEmscriptenAsync(IProcessRunner compiler)
    {
        Host(configure: s => { s.RemoveAll<IProcessRunner>(); s.AddSingleton<IProcessRunner>(compiler); });

        var framework = Path.Combine(_dir, "fw-install");
        foreach (var file in new[] { @"python\3.13.3_64bit\python.exe", @"node\24.19.0_64bit\node.exe", @"upstream\emscripten\emcc.py", ".emscripten" })
        {
            var path = Path.Combine(framework, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }

        using var scope = _factory!.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IInstallRecordStore>().AddCurrentAsync(new InstalledProviderVersion
        {
            ProviderId = "emscripten", Version = "7.0.1", AssetName = "emsdk.zip", Sha256 = new string('a', 64),
            Integrity = IntegrityLevel.PublisherChecksum, InstalledAt = DateTimeOffset.UtcNow, InstallPath = framework,
        }, CancellationToken.None);
    }

    private async Task WaitForBuildAsync(BuildPhase phase)
    {
        var jobs = _factory!.Services.GetRequiredService<SourceBuildJobs>();
        for (var i = 0; i < 400; i++)
        {
            if (jobs.Current?.Phase == phase) return;
            await Task.Delay(25);
        }
        Assert.Fail($"The build never reached {phase}; it is {jobs.Current?.Phase}: {jobs.Current?.Message}");
    }

    [Fact]
    public async Task Build_from_source_says_to_install_Emscripten_first_when_it_is_not_installed()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var page = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));

        Assert.Contains("Emscripten isn't installed", page);
        Assert.DoesNotContain("name=\"ProjectFolder\"", page);
    }

    [Fact]
    public async Task An_unexpected_error_during_a_build_ends_the_job_so_the_next_build_is_not_refused()
    {
        await HostWithEmscriptenAsync(fail: new InvalidOperationException("boom"));
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await WaitForBuildAsync(BuildPhase.Failed);
        var jobs = _factory!.Services.GetRequiredService<SourceBuildJobs>();
        Assert.Contains("unexpected problem", jobs.Current!.Message);
        Assert.False(jobs.Current.IsRunning);

        var again = await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project)); // would say "already running" if the job were stuck
        await WaitForBuildAsync(BuildPhase.Failed);
        Assert.DoesNotContain("already running", WebUtility.HtmlDecode(await GetAsync(admin, again.Headers.Location!.OriginalString)));
    }

    [Fact]
    public async Task An_admin_builds_a_project_and_adds_the_result_as_an_app_whose_folder_is_inside_the_data_folder()
    {
        var compiler = await HostWithEmscriptenAsync();
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await WaitForBuildAsync(BuildPhase.Done);

        Assert.Single(compiler.Calls);
        var done = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));
        Assert.Contains("Built Tiny 1.0", done);
        Assert.Contains("Add it as an app", done);

        // the result is added like any other app: the Add page is filled in, shows the build, and saving needs its fingerprint approved
        var job = _factory!.Services.GetRequiredService<SourceBuildJobs>().Current!;
        var bundle = job.Result!.BundleFolder!;
        Assert.StartsWith(Path.GetFullPath(Path.Combine(_dir, "data")), bundle, StringComparison.OrdinalIgnoreCase); // inside Helios's own data folder
        var add = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?folder={Uri.EscapeDataString(bundle)}&name=Tiny"));
        Assert.Contains(bundle, add);

        (string, string)[] form = [("Name", "Tiny"), ("Category", "App"), ("FolderPath", bundle), ("UseAppFolder", "true"), ("Operator", "true")];
        var shown = await SubmitAsync(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save", form);
        Assert.Contains("Build found in the app folder", await shown.Content.ReadAsStringAsync());
        var saved = await SubmitAsync(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save", [.. form, ("ApproveBuild", "true"), ("Fingerprint", job.Result.Fingerprint!)]);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains("Tiny", await GetAsync(admin, "/Admin/Library"));

        var audit = (await AuditEntriesAsync()).Select(e => e.Action).ToList();
        Assert.Contains("Started a build from source", audit);
        Assert.Contains("Built an app from source", audit);
        Assert.Contains("Added an app", audit);
    }

    [Fact]
    public async Task Only_a_finished_builds_bundle_folder_may_be_an_app_folder_the_rest_of_the_data_folder_stays_protected()
    {
        await HostWithEmscriptenAsync();
        var admin = await SetUpAdminAsync();
        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", LayBuildProject(GoodRecipe)));
        await WaitForBuildAsync(BuildPhase.Done);
        var result = _factory!.Services.GetRequiredService<SourceBuildJobs>().Current!.Result!;

        foreach (var folder in new[] { result.SourceFolder!, Path.GetDirectoryName(result.BundleFolder!)!, Path.Combine(_dir, "data") })
        {
            var refused = await SubmitAsync(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save",
                ("Name", "x"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"));
            Assert.Contains("can't be an app folder", WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync()));
        }
    }

    [Fact]
    public async Task A_recipe_that_points_outside_the_project_is_shown_as_a_failed_build_and_the_compiler_never_runs()
    {
        var compiler = await HostWithEmscriptenAsync();
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe.Replace("src/main.c", "../outside.c"));

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await WaitForBuildAsync(BuildPhase.Failed);

        Assert.Empty(compiler.Calls);
        Assert.Contains("aren't allowed", WebUtility.HtmlDecode(await GetAsync(admin, BuildPage)));
        for (var i = 0; i < 100 && !(await AuditEntriesAsync()).Any(e => e.Action == "A build failed"); i++) await Task.Delay(25);   // the job is marked failed a moment before its audit entry is written
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "A build failed" && e.Tone == AuditTones.Warn);
    }

    [Fact]
    public async Task Members_cannot_open_the_build_page_or_start_a_build()
    {
        var compiler = await HostWithEmscriptenAsync();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync(BuildPage)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await member.PostAsync(BuildPage + "?handler=Start", new StringContent(""))).StatusCode);
        Assert.Empty(compiler.Calls);
    }

    /// <summary>A compiler that prints a few lines and then waits, so a test can look at the page while a build is running.</summary>
    private sealed class SlowCompiler : IProcessRunner
    {
        private readonly TaskCompletionSource _release = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _exit;
        public SlowCompiler(int exit = 0) => _exit = exit;
        public Task Started => _started.Task;
        public void Release() => _release.TrySetResult();

        public async Task<int> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            await File.WriteAllLinesAsync(spec.LogPath, ["[ 61%] Building CXX object src/world.cpp.o", "[ 64%] Building CXX object src/render.cpp.o"], ct);
            _started.TrySetResult();
            await _release.Task.WaitAsync(ct);
            if (_exit != 0) return _exit;
            var html = spec.Arguments[spec.Arguments.ToList().IndexOf("-o") + 1];
            File.WriteAllText(html, "<html></html>");
            File.WriteAllBytes(Path.ChangeExtension(html, ".wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
            return 0;
        }
    }

    [Fact]
    public async Task While_a_build_runs_the_page_shows_its_three_steps_the_time_and_the_compilers_latest_lines_and_the_build_buttons_are_off()
    {
        var compiler = new SlowCompiler();
        await HostWithEmscriptenAsync(compiler);
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await compiler.Started.WaitAsync(TimeSpan.FromSeconds(10));
        var page = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));

        Assert.Contains("Building", page);
        Assert.Contains("Running for ", page);
        Assert.Contains("Copy the project", page);
        Assert.Contains("Compile with Emscripten", page);
        Assert.Contains("Check and pack the result", page);
        Assert.Contains("The compiler's latest output", page);
        Assert.Contains("Building CXX object src/render.cpp.o", page);                // the live tail of the log
        Assert.Contains("A build is running.", page);
        Assert.Contains("Cancel the build", page);
        Assert.Matches("<button class=\"btn primary\" type=\"submit\" disabled[^>]*>Build</button>", page);
        Assert.Contains("http-equiv=\"refresh\"", page);                              // it refreshes by itself

        compiler.Release();
        await WaitForBuildAsync(BuildPhase.Done);
        var done = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));
        Assert.Contains("Ran for ", done);
        Assert.DoesNotContain("http-equiv=\"refresh\"", done);
        Assert.Contains("Add it as an app", done);
    }

    [Fact]
    public async Task A_failed_build_marks_the_step_that_failed_and_shows_the_end_of_the_output()
    {
        var compiler = new SlowCompiler(exit: 1);
        await HostWithEmscriptenAsync(compiler);
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await compiler.Started.WaitAsync(TimeSpan.FromSeconds(10));
        compiler.Release();
        await WaitForBuildAsync(BuildPhase.Failed);

        var page = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));
        Assert.Contains("Failed", page);
        Assert.Contains("The end of the compiler's output", page);
        Assert.Contains("Building CXX object src/world.cpp.o", page);
        Assert.Contains("Build again", page);
        Assert.DoesNotContain("Add it as an app", page);
        Assert.Matches("<span class=\"chip\"><span class=\"dot bad\"></span>Failed</span></td>", page);   // the step that failed
    }

    [Fact]
    public async Task A_cancelled_build_says_so_and_keeps_nothing()
    {
        var compiler = new SlowCompiler();
        await HostWithEmscriptenAsync(compiler);
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await compiler.Started.WaitAsync(TimeSpan.FromSeconds(10));
        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Cancel");
        await WaitForBuildAsync(BuildPhase.Cancelled);

        var page = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));
        Assert.Contains("Cancelled", page);
        Assert.DoesNotContain("Add it as an app", page);
        Assert.Null(_factory!.Services.GetRequiredService<SourceBuildJobs>().Current!.Result?.BundleFolder);
    }
}
