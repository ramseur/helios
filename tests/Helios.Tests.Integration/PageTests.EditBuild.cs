// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>The Add and Edit pages in the new layout: what Helios found, the build's values read-only when adding and editable on Edit, and writing build.json again.</summary>
public sealed partial class PageTests
{
    /// <summary>Sets a web-app folder up through the pages and adds it as an app, the way an admin would; returns the app's id.</summary>
    private async Task<int> AddWebAppAsync(HttpClient admin, string folder, string name = "Game")
    {
        await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", AnswersFor(name));
        await WaitForPackAsync();
        _factory!.Services.GetRequiredService<PackJobs>().Clear();
        return await AddBundleAppAsync(admin, name, folder);
    }

    private static (string, string)[] EditAnswers(string folder, string name = "Game", string version = "1.0") =>
        [("Name", name), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"), ("AboutShown", "true"),
         ("Version", version), ("Publisher", "Makers"), ("License", "MIT"), ("TermsUrl", "https://example.org/terms"), ("SourceUrl", "https://example.org/src"),
         ("Entry", "app/index.html"), ("Wasm", "app/game.wasm"), ("Notices", "app/NOTICES.txt"), ("Network", ""), ("Arguments", "")];

    [Fact]
    public async Task The_add_page_sends_a_folder_with_no_build_json_to_set_it_up_and_shows_what_it_found_once_it_has_one()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");

        var bare = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?folder={Q(folder)}&name=Game"));
        Assert.DoesNotContain("What Helios found", bare);

        // with "Use app folder" ticked the page says what is missing and links to Set up a folder
        var ticked = await SubmitAsync(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save", ("Name", "Game"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"));
        var text = WebUtility.HtmlDecode(await ticked.Content.ReadAsStringAsync());
        Assert.Contains("has no <code>build.json</code>", text);
        Assert.Contains($"{SetUpPage}?folder=", text);

        await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", AnswersFor());
        await WaitForPackAsync();
        var review = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?folder={Q(folder)}&name=Game"));
        Assert.Contains("What Helios found", review);
        Assert.Contains("Build found in the app folder:</b> Game 1.0", review);
        Assert.Contains("To change any of it, add the app, then use Edit.", review);
        Assert.Contains("Outside access", review);
        Assert.Contains("Coming soon", review);
        Assert.Contains("Approve and add", review);
        Assert.DoesNotContain("About the build", review);                       // the values are read-only when adding
    }

    [Fact]
    public async Task The_edit_page_shows_About_the_build_filled_in_from_build_json_with_the_choices_Helios_found()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");
        var id = await AddWebAppAsync(admin, folder);
        File.WriteAllBytes(Path.Combine(folder, "app", "big.wasm"), Wasm64);      // a second choice that was not there when it was set up

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?id={id}"));
        Assert.Contains("About the build", page);
        Assert.Contains("name=\"Version\" value=\"1.0\"", page);
        Assert.Contains("name=\"Publisher\" value=\"Makers\"", page);
        Assert.Contains("name=\"License\" value=\"MIT\"", page);
        Assert.Contains("value=\"app/game.wasm\" selected", page);
        Assert.Contains("app/big.wasm (64-bit)", page);                         // a choice Helios found in the folder
        Assert.Contains("value=\"app/NOTICES.txt\" selected", page);
        Assert.Contains("Outside access", page);
        Assert.Contains("Coming soon", page);
        Assert.Contains("Save changes", page);
    }

    [Fact]
    public async Task Saving_the_edit_page_without_changing_the_build_does_not_touch_build_json()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");
        var id = await AddWebAppAsync(admin, folder);
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(folder, "build.json"));

        var saved = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}", EditAnswers(folder, "Game two"));

        Assert.Equal("/Admin/Library", Location(saved));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(folder, "build.json")));
        Assert.Equal("Game two", (await ItemsAsync()).Single(i => i.Id == id).Name);
    }

    /// <summary>A module built for threads, like Warzone 2100's: it has no memory of its own but imports a shared one (module "env", field "memory", shared, 1 to 2 pages).</summary>
    private static readonly byte[] ThreadedWasm = [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0, 2, 16, 1, 3, (byte)'e', (byte)'n', (byte)'v', 6, (byte)'m', (byte)'e', (byte)'m', (byte)'o', (byte)'r', (byte)'y', 2, 3, 1, 2];

    private static int BuildCountOf(string folder) => BundleValidator.Validate(folder).Manifest!.Builds.Count;

    [Fact]
    public async Task Choosing_no_WebAssembly_file_on_the_edit_page_never_takes_away_the_one_the_build_has()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Keeps", module: ThreadedWasm);
        var id = await AddWebAppAsync(admin, folder, "Keeps");
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(folder, "build.json"));

        var answers = EditAnswers(folder, "Keeps renamed").Select(a => a.Item1 == "Wasm" ? ("Wasm", "") : a).ToArray();
        var saved = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}", answers);

        Assert.Equal("/Admin/Library", Location(saved));                                  // an ordinary save, no rewrite and no new approval
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(folder, "build.json")));
        Assert.Equal(1, BuildCountOf(folder));
        Assert.Equal("Keeps renamed", (await ItemsAsync()).Single(i => i.Id == id).Name);
    }

    [Fact]
    public async Task An_app_whose_build_is_not_the_approved_one_has_a_Review_and_approve_button_and_the_edit_page_says_why()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Changed");
        var id = await AddWebAppAsync(admin, folder, "Changed");

        // the build.json is written again with another version: what is in the folder is no longer what was approved
        BundlePacker.Pack(folder, new PackRequest("Game", "9.9", "Makers", "MIT", "https://example.org/terms", "https://example.org/src", "app/index.html", [new PackBuild("wasm32", "app/game.wasm")], [], "app/NOTICES.txt"));

        var apps = WebUtility.HtmlDecode(await GetAsync(admin, "/Admin/Library"));
        Assert.Contains("Review and approve", apps);
        Assert.Contains($"/Admin/Library/Add?id={id}", apps);

        var review = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Add?id={id}"));
        Assert.Contains("The build in the folder is not the one that was approved", review);
        Assert.Contains("I approve this build, with this fingerprint", review);
        Assert.Contains(BundleValidator.Validate(folder).Fingerprint!, review);
    }
}
