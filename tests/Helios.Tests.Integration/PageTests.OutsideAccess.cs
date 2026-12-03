// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Apps;
using Helios.Domain;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Outside access on the Add and Edit pages: what an admin allows an app to reach, how it is approved with the build, and what the app's own address then sends.</summary>
public sealed partial class PageTests
{
    private static string ApprovalOf(string folder, params string[] on) => OutsideChoices.Of(on).ApprovalFor(BundleGate.Check(folder, null).ApprovalFingerprint!);

    private static (string, string)[] AppFields(string name, string folder, string fingerprint, params string[] on) =>
        [("Name", name), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"), ("ApproveBuild", "true"), ("Fingerprint", fingerprint),
         .. on.Select(o => ($"Outside[{o}]", "on"))];

    private static async Task<int> SessionOfAsync(HttpClient person) => int.Parse(Regex.Match(await GetAsync(person, "/"), @"sessionId=(\d+)").Groups[1].Value);

    [Fact]
    public async Task The_add_page_has_the_outside_access_table_with_a_row_for_each_kind_and_the_unbuilt_ones_switched_off()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?folder={Q(Path.Combine(apps, "Pixel Bundle"))}&name=Pixel"));

        Assert.Contains("Outside access", page);
        foreach (var option in OutsideOptions.All) Assert.Contains($"name=\"Outside[{option.Id}]\"", page);
        foreach (var group in new[] { "Content from outside addresses", "Connections and downloads", "Running code", "Device features" }) Assert.Contains(group, page);
        Assert.Contains("Stronger than the others.", page);                                          // run text as code carries its warning
        Assert.Matches("<select name=\"Outside\\[camera\\]\"[^>]*disabled", page);                    // not built yet: cannot be set
        Assert.Matches("<select name=\"Outside\\[download\\]\"[^>]*disabled", page);
        Assert.DoesNotMatch("<select name=\"Outside\\[scripts\\]\"[^>]*disabled", page);
        Assert.Contains("Ask the person (coming soon)", page);
        Assert.DoesNotContain("Coming soon.</b> Soon an admin", page);                               // the placeholder is gone
        Assert.Contains("are part of the fingerprint", page);
    }

    [Fact]
    public async Task Outside_access_is_part_of_what_is_approved_so_a_fingerprint_without_it_is_not_enough()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var buildOnly = BundleGate.Check(folder, null).ApprovalFingerprint!;

        // approving the build alone does not approve the options sent with it: nothing is saved, and the review shows the fingerprint that covers both
        var refused = await SaveAppAsync(admin, AppFields("Pixel", folder, buildOnly, "scripts", "styles"));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Empty(await ItemsAsync());
        var review = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());
        var both = ApprovalOf(folder, "scripts", "styles");
        Assert.Contains($"name=\"Fingerprint\" value=\"{both}\"", review);
        Assert.Contains("the build and the outside access chosen below", review);
        Assert.Contains("with this fingerprint and the outside access set above", review);
        Assert.Contains("name=\"Outside[scripts]\"", review);

        var saved = await SaveAppAsync(admin, AppFields("Pixel", folder, both, "scripts", "styles"));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var item = Assert.Single(await ItemsAsync());
        Assert.Equal("[\"scripts\",\"styles\"]", item.OutsideAccess);
        Assert.Equal(BundleGate.Check(folder, null).Fingerprint, item.BuildFingerprint);          // the build's own fingerprint is what is checked at each open
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Added an app" && e.Details!.Contains("outside access: scripts, styles"));
    }

    [Fact]
    public async Task Changing_outside_access_on_an_app_whose_build_is_approved_is_saved_by_the_one_Save_with_no_second_approval()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        await SaveAppAsync(admin, AppFields("Pixel", folder, ApprovalOf(folder, "scripts"), "scripts"));
        var id = Assert.Single(await ItemsAsync()).Id;
        var build = (await ItemsAsync()).Single().BuildFingerprint;
        string Save() => $"/Admin/Library/Add?handler=Save&id={id}";
        (string, string)[] Form(string name, params string[] on) =>
            [("Name", name), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"), .. on.Select(o => ($"Outside[{o}]", "on"))];

        // the edit page shows what is on
        var edit = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?id={id}"));
        Assert.Matches("<option value=\"on\" selected[^>]*>On for this app</option>", edit.Substring(edit.IndexOf("Outside[scripts]", StringComparison.Ordinal)));

        // saving the same choices is an ordinary save
        var same = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", Save(), Form("Pixel two", "scripts"));
        Assert.Equal(HttpStatusCode.Redirect, same.StatusCode);
        Assert.Equal("Pixel two", (await ItemsAsync()).Single().Name);

        // adding another option is saved by that same Save: the admin is on the Edit page, the build is the one that was approved, so there is no review and no fingerprint to send
        var more = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", Save(), Form("Pixel two", "scripts", "eval"));
        Assert.Equal(HttpStatusCode.Redirect, more.StatusCode);
        Assert.Equal("/Admin/Library", Location(more));
        var saved = (await ItemsAsync()).Single();
        Assert.Equal("[\"eval\",\"scripts\"]", saved.OutsideAccess);
        Assert.Equal(build, saved.BuildFingerprint);                                             // the approved build is untouched
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Changed an app" && e.Details!.Contains("outside access: eval, scripts"));

        // and so is switching everything off
        var off = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", Save(), Form("Pixel two"));
        Assert.Equal(HttpStatusCode.Redirect, off.StatusCode);
        Assert.Null((await ItemsAsync()).Single().OutsideAccess);

        // the statement that the admin may host the app is still needed: without the tick nothing changes
        var noTick = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", Save(), [("Name", "Pixel two"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Outside[scripts]", "on")]);
        Assert.Equal(HttpStatusCode.OK, noTick.StatusCode);
        Assert.Null((await ItemsAsync()).Single().OutsideAccess);
    }

    [Fact]
    public async Task A_build_that_is_not_the_approved_one_still_needs_its_fingerprint_approved_whatever_else_is_saved_with_it()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        await SaveAppAsync(admin, AppFields("Pixel", folder, ApprovalOf(folder)));
        var id = Assert.Single(await ItemsAsync()).Id;

        WriteBundle(folder, "v2");                                                               // a different build is in the folder now

        var refused = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}",
            ("Name", "Pixel"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"), ("Outside[scripts]", "on"));

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);                                     // not saved: the review
        var page = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());
        Assert.Contains("Not saved yet.", page);
        Assert.Contains("The build in the folder is not the one that was approved", page);
        Assert.Contains("id=\"review\"", page);
        Assert.Null((await ItemsAsync()).Single().OutsideAccess);
    }

    [Fact]
    public async Task An_app_with_nothing_allowed_gets_the_same_policy_as_before_and_each_option_that_is_on_opens_only_its_kind_on_the_app_address()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        async Task<(string Csp, string Coep)> HeadersAsync(string name, string folder, params string[] on)
        {
            Assert.Equal(HttpStatusCode.Redirect, (await SaveAppAsync(admin, AppFields(name, folder, ApprovalOf(folder, on), on))).StatusCode);
            var id = (await ItemsAsync()).Single(i => i.Name == name).Id;
            await StateAsync(admin, id);                                   // "Confirm and open" opens it
            var frame = await FrameUrlAsync(admin, await SessionOfAsync(admin));
            var page = await admin.GetAsync(frame);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            return (string.Join(' ', page.Headers.GetValues("Content-Security-Policy")), page.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
        }

        var plain = await HeadersAsync("Plain", Path.Combine(apps, "Pixel Bundle"));
        Assert.Contains("script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval';", plain.Csp);
        Assert.Contains("style-src 'self' 'unsafe-inline';", plain.Csp);
        Assert.Contains("connect-src 'self';", plain.Csp);
        Assert.Contains("form-action 'none';", plain.Csp);
        Assert.DoesNotContain("https:", plain.Csp);
        Assert.Equal("require-corp", plain.Coep);

        var second = Path.Combine(apps, "Second Bundle");
        WriteBundle(second, "v1");
        var open = await HeadersAsync("Open", second, "scripts", "styles", "eval", "corp");
        Assert.Contains("script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' 'unsafe-eval' https:;", open.Csp);
        Assert.Contains("style-src 'self' 'unsafe-inline' https:;", open.Csp);
        Assert.Contains("img-src 'self' data: blob:;", open.Csp);                                   // not asked for: still closed
        Assert.Contains("connect-src 'self';", open.Csp);
        Assert.Contains("form-action 'none';", open.Csp);
        Assert.Equal("credentialless", open.Coep);                                                  // only with "files without a resource policy"
        Assert.Contains("frame-ancestors", open.Csp);
    }

    [Fact]
    public async Task A_build_with_no_WebAssembly_file_is_accepted_only_with_that_option_on()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(_dir, "web", "Engine");
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<html><body>loads its engine from outside</body></html>");
        File.WriteAllText(Path.Combine(folder, "app", "NOTICES.txt"), "Engine, MIT");
        await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", [.. AnswersFor("Engine").Where(a => a.Item1 != "Wasm"), ("Wasm", "")]);
        await WaitForPackAsync();
        var packed = _factory!.Services.GetRequiredService<PackJobs>().Current!;
        Assert.True(packed.Phase == PackPhase.Done, packed.Message);
        _factory.Services.GetRequiredService<PackJobs>().Clear();
        Assert.Empty(BundleValidator.Validate(folder).Manifest!.Builds);

        var refused = await SaveAppAsync(admin, AppFields("Engine", folder, ApprovalOf(folder)));
        Assert.Contains("has no WebAssembly file of its own", WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync()));
        Assert.Empty(await ItemsAsync());

        var accepted = await SaveAppAsync(admin, AppFields("Engine", folder, ApprovalOf(folder, "nowasm"), "nowasm"));
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal("[\"nowasm\"]", Assert.Single(await ItemsAsync()).OutsideAccess);
    }

    [Fact]
    public async Task An_option_that_is_not_built_yet_or_not_an_option_cannot_be_saved_even_if_the_form_sends_it()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");

        // camera and download are drawn but not built, and "made-up" is nothing: they are dropped, so the plain fingerprint still approves it
        var saved = await SaveAppAsync(admin, AppFields("Pixel", folder, ApprovalOf(folder), "camera", "download", "made-up", "scripts").Where(f => f.Item1 != "Outside[scripts]").ToArray());

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Null(Assert.Single(await ItemsAsync()).OutsideAccess);
    }
}
