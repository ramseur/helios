// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Host.Library;
using Helios.Providers.Runtime.Install;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Paths the other tests did not reach (found by a coverage run, 2026-11-28): small pages, the Security page's Test button, and cancelling a build.</summary>
public sealed partial class PageTests
{
    /// <summary>A compiler that writes a few lines to the build log and then either fails with an exit code or waits until the build is cancelled.</summary>
    private sealed class ScriptedCompiler(int exitCode, bool waitForCancel) : IProcessRunner
    {
        public async Task<int> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            await File.AppendAllLinesAsync(spec.LogPath, Enumerable.Range(1, 20).Select(i => $"compiler line {i}"), ct);
            if (waitForCancel) await Task.Delay(Timeout.Infinite, ct);
            return exitCode;
        }
    }

    [Fact]
    public async Task A_failed_build_shows_the_end_of_its_log_on_the_page()
    {
        await HostWithEmscriptenAsync(new ScriptedCompiler(exitCode: 1, waitForCancel: false));
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        await WaitForBuildAsync(BuildPhase.Failed);

        var job = _factory!.Services.GetRequiredService<SourceBuildJobs>().Current!;
        Assert.Contains("exit code 1", job.Message);
        Assert.Equal(12, job.LogTail.Count);                        // only the last twelve lines are kept for the page
        Assert.Equal("compiler line 20", job.LogTail[^1]);
        var page = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));
        Assert.Contains("compiler line 20", page);
        Assert.DoesNotContain("compiler line 8\n", page);            // the start of the log stays in the file
    }

    [Fact]
    public async Task Cancel_stops_a_running_build_and_says_so()
    {
        await HostWithEmscriptenAsync(new ScriptedCompiler(exitCode: 0, waitForCancel: true));
        var admin = await SetUpAdminAsync();
        var project = LayBuildProject(GoodRecipe);

        await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Start", ("ProjectFolder", project));
        Assert.Contains("handler=Cancel", await GetAsync(admin, BuildPage));          // the button is there while it runs
        var cancelled = await SubmitAsync(admin, BuildPage, BuildPage + "?handler=Cancel");
        Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
        await WaitForBuildAsync(BuildPhase.Cancelled);

        var page = WebUtility.HtmlDecode(await GetAsync(admin, BuildPage));
        Assert.Contains("Cancelled", page);
        Assert.DoesNotContain("handler=Cancel", page);
        _factory!.Services.GetRequiredService<SourceBuildJobs>().Cancel();             // cancelling when nothing runs does nothing
        Assert.Equal(BuildPhase.Cancelled, _factory.Services.GetRequiredService<SourceBuildJobs>().Current!.Phase);
    }

    [Fact]
    public async Task Sign_out_by_a_plain_link_changes_nothing_and_goes_home()
    {
        var admin = await SetUpAdminAsync();
        var response = await admin.GetAsync("/Account/Logout");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", Location(response));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Admin")).StatusCode);   // still signed in: signing out needs the form (POST)
    }

    [Fact]
    public async Task A_member_who_opens_an_admin_page_is_told_plainly_and_the_error_page_says_what_to_do()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        var refused = await member.GetAsync("/Admin");
        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Contains("/AccessDenied", Location(refused));
        var denied = WebUtility.HtmlDecode(await GetAsync(member, Location(refused)));
        Assert.Contains("You don't have access to that", denied);
        Assert.Contains("This page is for admins", denied);

        var error = WebUtility.HtmlDecode(await GetAsync(member, "/Error"));
        Assert.Contains("Something went wrong", error);
        Assert.Contains("Back to the library", error);
    }

    [Fact]
    public async Task The_Security_pages_Test_button_says_what_it_found()
    {
        var admin = await SetUpAdminAsync();
        var none = WebUtility.HtmlDecode(await (await SubmitAsync(admin, SecurePage, $"{SecurePage}?handler=Test")).Content.ReadAsStringAsync());
        Assert.Contains("No certificate is installed.", none);

        await UploadAsync(admin, MakePfx(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90), "pw"), "pw");
        var tested = WebUtility.HtmlDecode(await (await SubmitAsync(admin, SecurePage, $"{SecurePage}?handler=Test")).Content.ReadAsStringAsync());
        // The test host has no real network port, so the port is asked and nothing answers there, or something else does: either way the page says so in plain words.
        Assert.True(tested.Contains("Nothing answered on port") || tested.Contains("The secure port answered") || tested.Contains("is used by another program"), tested[..Math.Min(400, tested.Length)]);
    }
}
