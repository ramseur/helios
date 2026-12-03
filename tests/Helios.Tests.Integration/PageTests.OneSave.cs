// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Apps;

namespace Helios.Tests.Integration;

/// <summary>
/// One Save on the Edit page is one approval. When the build is the one that was approved (or only build.json's own values changed, every file being the approved one), changing outside access
/// or a build value is saved at once. Only a build that really is not the approved one is held for the review.
/// </summary>
public sealed partial class PageTests
{
    [Fact]
    public async Task Changing_a_value_in_About_the_build_and_an_outside_option_in_one_Edit_is_saved_and_approved_by_the_one_Save()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");
        var id = await AddWebAppAsync(admin, folder);
        var before = BundleValidator.Validate(folder).Fingerprint!;

        var answers = EditAnswers(folder, "Renamed", "2.0").Concat([("Outside[scripts]", "on")]).ToArray();   // a build value and an outside option changed in one Edit
        var saved = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}", answers);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("/Admin/Library/Build", Location(saved));                                // build.json is written again first (every file is read)
        await WaitForPackAsync();

        var written = BundleValidator.Validate(folder);
        Assert.Equal("2.0", written.Manifest!.Version);
        Assert.NotEqual(before, written.Fingerprint);

        // every file is the one that was approved and only build.json's own values changed, so that Save was the approval: no second page
        var next = await admin.GetAsync("/Admin/Library/Build");
        Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
        Assert.Equal("/Admin/Library", Location(next));
        var item = (await ItemsAsync()).Single(i => i.Id == id);
        Assert.Equal("Renamed", item.Name);
        Assert.Equal(written.Fingerprint, item.BuildFingerprint);                            // the new build is the approved one
        Assert.Equal("[\"scripts\"]", item.OutsideAccess);                                   // with the outside access chosen in the same Edit
        var apps = WebUtility.HtmlDecode(await GetAsync(admin, "/Admin/Library"));
        Assert.Contains("build.json was written again with your changes, and the app is approved", apps);
        Assert.DoesNotContain("Review and approve", apps);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Changed an app" && e.Details!.Contains("build.json was written again from the Edit page"));
    }

    [Fact]
    public async Task If_a_file_changed_as_well_as_build_json_the_review_is_still_shown_and_keeps_the_options_chosen()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");
        var id = await AddWebAppAsync(admin, folder);
        var before = (await ItemsAsync()).Single(i => i.Id == id).BuildFingerprint;
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<html><body>a file that changed after it was approved</body></html>");

        var answers = EditAnswers(folder, "Game", "2.0").Concat([("Outside[scripts]", "on")]).ToArray();
        await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}", answers);
        await WaitForPackAsync();

        var next = await admin.GetAsync("/Admin/Library/Build");
        Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
        Assert.StartsWith($"/Admin/Library/Add?id={id}", Location(next));                    // not saved: a file is not the one that was approved
        Assert.Contains("outside=scripts", Location(next));
        var review = WebUtility.HtmlDecode(await GetAsync(admin, Location(next)));
        Assert.Contains("a file in the folder is not the one that was approved, so nothing is saved yet", review);
        Assert.Matches("<option value=\"on\" selected[^>]*>On for this app</option>", review.Substring(review.IndexOf("Outside[scripts]", StringComparison.Ordinal)));
        var item = (await ItemsAsync()).Single(i => i.Id == id);
        Assert.Equal(before, item.BuildFingerprint);
        Assert.Null(item.OutsideAccess);

        // one approval then saves the new build and the options together
        var approved = await SubmitAsync(admin, Location(next), $"/Admin/Library/Add?handler=Save&id={id}", [.. answers, ("ApproveBuild", "true"), ("Fingerprint", ApprovalOf(folder, "scripts"))]);
        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        var final = (await ItemsAsync()).Single(i => i.Id == id);
        Assert.Equal(BundleValidator.Validate(folder).Fingerprint, final.BuildFingerprint);
        Assert.Equal("[\"scripts\"]", final.OutsideAccess);
    }

    [Fact]
    public async Task A_module_that_imports_its_memory_keeps_its_build_when_an_outside_access_option_is_changed_and_one_Save_is_enough()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Threaded", module: ThreadedWasm);
        var id = await AddWebAppAsync(admin, folder, "Threaded");
        Assert.Equal(1, BuildCountOf(folder));                                               // the set-up found the module even though its memory is imported
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(folder, "build.json"));

        var edit = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?id={id}"));
        Assert.Contains("value=\"app/game.wasm\" selected", edit);                            // the WebAssembly list offers it, chosen
        Assert.Contains("app/game.wasm (32-bit)", edit);

        // change one option and save: saved at once, build.json is not touched, and the app is still approved and open
        var answers = EditAnswers(folder, "Threaded").Select(a => a.Item1 == "Wasm" ? ("Wasm", "app/game.wasm") : a).Concat([("Outside[scripts]", "on")]).ToArray();
        var saved = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}", answers);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("/Admin/Library", Location(saved));
        Assert.Equal("[\"scripts\"]", (await ItemsAsync()).Single(i => i.Id == id).OutsideAccess);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(folder, "build.json")));
        Assert.Equal(1, BuildCountOf(folder));
        Assert.DoesNotContain("Review and approve", await GetAsync(admin, "/Admin/Library"));
    }
}
