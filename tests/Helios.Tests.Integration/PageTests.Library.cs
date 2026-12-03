// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Apps;
using Helios.Data;
using Helios.Domain;
using Helios.Host.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Adding an app: type its folder, choose what runs it (its own build, approved by fingerprint, or a provider), and state you may host it.</summary>
public sealed partial class PageTests
{
    private const string AddApp = "/Admin/Library/Add";
    private const string SaveApp = "/Admin/Library/Add?handler=Save";

    [Fact]
    public async Task A_new_app_is_filed_under_App_unless_the_admin_picks_another_category()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var page = await GetAsync(admin, AddApp);
        var select = Regex.Match(page, "<select id=\"Category\".*?</select>", RegexOptions.Singleline).Value;
        Assert.Matches("<option value=\"App\" selected", select);
        Assert.DoesNotMatch("<option value=\"Game\" selected", select);
    }

    /// <summary>A host with a folder of apps: a plain app folder, a valid bundle, and a broken one. Returns the folder that holds them.</summary>
    private string LibraryHost(Action<IServiceCollection>? extra = null)
    {
        var apps = Path.Combine(_dir, "apps");
        Directory.CreateDirectory(Path.Combine(apps, "Hollow Meridian"));
        File.WriteAllText(Path.Combine(apps, "Hollow Meridian", "data.bin"), "the app's own data");

        WriteBundle(Path.Combine(apps, "Pixel Bundle"), "v1");
        WriteBundle(Path.Combine(apps, "Broken Bundle"), "v1");
        File.WriteAllText(Path.Combine(apps, "Broken Bundle", "app", "index.html"), "<title>changed behind the manifest's back</title>");

        Host(configure: extra);
        return apps;
    }

    /// <summary>A small valid app bundle (build.json, a page, a WebAssembly file, notices) written by the packager.</summary>
    private static string WriteBundle(string folder, string marker)
    {
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), $"<title>{marker}</title>");
        File.WriteAllText(Path.Combine(folder, "app", "NOTICES.txt"), "Test bundle: MIT");
        var report = BundlePacker.Pack(folder, new PackRequest("Pixel Bundle", marker, "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt"));
        Assert.True(report.IsValid);
        return report.Fingerprint!;
    }

    private static Task<HttpResponseMessage> SaveAppAsync(HttpClient admin, params (string Name, string Value)[] fields) =>
        SubmitAsync(admin, AddApp, SaveApp, fields);

    /// <summary>Adds an app that runs with the built-in WebAssembly provider, with the operator's statement, and checks it was added.</summary>
    private async Task AddAppAsync(HttpClient admin, string name, string folder, string category = "Game")
    {
        var r = await SaveAppAsync(admin, ("Name", name), ("Category", category), ("FolderPath", folder), ("Provider", "wasm"), ("Operator", "true"));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
    }

    private async Task<List<LibraryItem>> ItemsAsync()
    {
        using var scope = _factory!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HeliosDbContext>().LibraryItems.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task An_app_is_added_by_choosing_its_folder_and_WebAssembly_and_shows_in_the_library()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Hollow Meridian");

        var form = await GetAsync(admin, AddApp);
        Assert.Contains("The app's own files, on this host.", form);
        Assert.Contains("value=\"wasm\"", form);   // the built-in provider is offered
        Assert.Contains("Choose folder", form);     // the folder is chosen with the host folder picker (a posted path is still checked)

        await AddAppAsync(admin, "Hollow Meridian", folder);

        var item = Assert.Single(await ItemsAsync());
        Assert.Equal("Hollow Meridian", item.Name);
        Assert.Equal(folder, item.AppFolder);
        Assert.Equal("wasm", item.RunsWith);
        Assert.Null(item.BuildFingerprint);
        Assert.NotNull(item.OperatorStatedAt);

        var manage = await GetAsync(admin, "/Admin/Library");
        Assert.Contains("Hollow Meridian", manage);
        Assert.Contains(folder, manage);
        Assert.Contains("WebAssembly", manage);
        Assert.Contains("Approved", manage);
        Assert.Contains("Hollow Meridian", await GetAsync(admin, "/"));

        var added = (await AuditEntriesAsync()).Single(e => e.Action == "Added an app");
        Assert.Equal(AuditAreas.Library, added.Area);
        Assert.Contains("Hollow Meridian", added.Details);
        Assert.Contains(folder, added.Details);
        Assert.Contains("WebAssembly", added.Details);
        Assert.Contains("stated the right to host", added.Details);
    }

    [Fact]
    public async Task Saving_needs_a_name_and_the_admins_statement_that_they_may_host_it()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Hollow Meridian");

        var noStatement = await SaveAppAsync(admin, ("Name", "Hollow Meridian"), ("Category", "Game"), ("FolderPath", folder), ("Provider", "wasm"));
        Assert.Equal(HttpStatusCode.OK, noStatement.StatusCode);
        Assert.Contains("right to host", await noStatement.Content.ReadAsStringAsync());

        var noName = await SaveAppAsync(admin, ("Name", "  "), ("Category", "Game"), ("FolderPath", folder), ("Provider", "wasm"), ("Operator", "true"));
        Assert.Contains("needs a name", await noName.Content.ReadAsStringAsync());

        Assert.Empty(await ItemsAsync());
    }

    [Fact]
    public async Task Unsafe_missing_or_repeated_folders_are_refused_in_plain_words()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(apps, "Hollow Meridian"));

        var system = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : "/etc";
        var cases = new (string Path, string Says)[]
        {
            ("apps\\Hollow Meridian", "full path"),
            (Path.Combine(apps, "Not There"), "doesn't exist"),
            (Path.GetPathRoot(apps)!, "top of a drive"),
            (system, "system folder"),
            (Path.Combine(_dir, "data"), "Helios's own"),
            (Path.Combine(apps, "Hollow Meridian"), "already in the library"),
        };
        foreach (var (path, says) in cases)
        {
            var r = await SaveAppAsync(admin, ("Name", "Another"), ("Category", "Game"), ("FolderPath", path), ("Provider", "wasm"), ("Operator", "true"));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains(says, WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync()));
        }

        Assert.Single(await ItemsAsync());
    }

    [Fact]
    public async Task A_check_that_is_still_running_shows_progress_can_be_stopped_and_is_not_repeated_once_it_finishes()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var checks = _factory!.Services.GetRequiredService<BuildChecks>();
        (checks.QuickWait, checks.StartDelay) = (TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(30));
        var form = new (string, string)[] { ("Name", "Pixel"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true") };
        try
        {
            // A check that has not finished in time: the page says so and names the check, and nothing is saved.
            var page = WebUtility.HtmlDecode(await (await SaveAppAsync(admin, form)).Content.ReadAsStringAsync());
            Assert.Contains("Checking every file in the app folder", page);
            Assert.DoesNotContain("Build found in the app folder", page);
            var id = Regex.Match(Regex.Match(page, @"data-url=""[^""]*""").Value, @"check=([0-9a-f]{32})").Groups[1].Value;
            Assert.NotEmpty(id);
            Assert.DoesNotContain(folder, Regex.Match(page, @"data-url=""[^""]*""").Value);   // the address names the check, not the folder
            Assert.Empty(await ItemsAsync());

            var running = await GetAsync(admin, $"/Admin/Library/Add?handler=Progress&check={id}");
            Assert.Contains("\"phase\":\"running\"", running);
            Assert.Contains("\"phase\":\"gone\"", await GetAsync(admin, "/Admin/Library/Add?handler=Progress&check=" + new string('0', 32)));

            // Stopping it ends it.
            Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, AddApp, $"{AddApp}?handler=StopCheck&check={id}")).StatusCode);
            Assert.Contains("\"phase\":\"cancelled\"", await GetAsync(admin, $"/Admin/Library/Add?handler=Progress&check={id}"));

            // Started again with no delay it finishes, shows the build, and approving right after does not read the files again (the result is reused).
            (checks.QuickWait, checks.StartDelay) = (TimeSpan.FromSeconds(30), TimeSpan.Zero);
            var shown = await (await SaveAppAsync(admin, form)).Content.ReadAsStringAsync();
            Assert.Contains("Build found in the app folder", shown);
            var signature = BundleSignature.Compute(folder);
            Assert.NotNull(checks.Completed(folder, signature));
            Assert.Null(checks.Completed(folder, "changed"));
        }
        finally { (checks.QuickWait, checks.StartDelay) = (TimeSpan.FromSeconds(2), TimeSpan.Zero); }
    }

    [Fact]
    public async Task An_app_that_carries_its_own_build_is_added_only_after_its_fingerprint_is_approved()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var fingerprint = BundleGate.Check(folder, null).Fingerprint!;

        // First save: Helios checks the build and shows what it found, but adds nothing until the admin approves this exact fingerprint.
        var shown = await SaveAppAsync(admin, ("Name", "Pixel"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"));
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        var page = await shown.Content.ReadAsStringAsync();
        Assert.Contains("Build found in the app folder", page);
        Assert.Contains(fingerprint, page);
        Assert.DoesNotContain("name=\"ApproveBuild\"", page);   // no separate tick for the build
        Assert.Contains("I approve this build, with this fingerprint, and I have the right to host this app", page);
        Assert.Empty(await ItemsAsync());

        // Approving a different fingerprint does not add it either.
        var wrong = await SaveAppAsync(admin, ("Name", "Pixel"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"),
            ("Fingerprint", new string('a', 64)));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Empty(await ItemsAsync());

        var approved = await SaveAppAsync(admin, ("Name", "Pixel"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"),
            ("Fingerprint", fingerprint));   // one tick: approving this build and having the right to host it
        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        var item = Assert.Single(await ItemsAsync());
        Assert.Equal("app-folder", item.RunsWith);
        Assert.Equal(fingerprint, item.BuildFingerprint);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Added an app" && e.Details!.Contains(fingerprint[..8]));

        // Checking again: still fine. Then the build changes (a new valid build), and the check says it needs approving again.
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Check&id={item.Id}")).StatusCode);
        Assert.Contains("Approved", await GetAsync(admin, "/Admin/Library"));

        Assert.Contains("data-name=\"Pixel\"", await GetAsync(admin, "/"));   // approved: it is on the Library page

        WriteBundle(folder, "v2");
        var home = await GetAsync(admin, "/");   // not checked again by anyone, yet the Library already leaves it off: it is not the approved build
        Assert.DoesNotContain("data-name=\"Pixel\"", home);
        Assert.Contains("none can be opened yet", home);
        Assert.Contains("Not approved", await GetAsync(admin, "/Admin/Library"));
        await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Check&id={item.Id}");
        var manage = await GetAsync(admin, "/Admin/Library");
        Assert.Contains("Not approved", manage);
        Assert.Equal(TestOutcome.Failed, (await ItemsAsync()).Single().LastCheckOutcome);
    }

    [Fact]
    public async Task A_broken_build_is_refused_with_the_reason_and_cannot_be_approved()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        var r = await SaveAppAsync(admin, ("Name", "Broken"), ("Category", "App"), ("FolderPath", Path.Combine(apps, "Broken Bundle")), ("UseAppFolder", "true"), ("Operator", "true"));
        var page = await r.Content.ReadAsStringAsync();

        Assert.Contains("not a valid build", page);
        Assert.Contains("app/index.html", page); // the file that does not match
        Assert.DoesNotContain("name=\"ApproveBuild\"", page);
        Assert.Empty(await ItemsAsync());
    }

    [Fact]
    public async Task A_folder_with_no_build_cannot_use_the_app_folder_as_its_build()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        var r = await SaveAppAsync(admin, ("Name", "Plain"), ("Category", "App"), ("FolderPath", Path.Combine(apps, "Hollow Meridian")), ("UseAppFolder", "true"), ("Operator", "true"));

        Assert.Contains("no build.json", await r.Content.ReadAsStringAsync());
        Assert.Empty(await ItemsAsync());
    }

    [Fact]
    public async Task A_provider_an_admin_has_hidden_is_not_offered_and_cannot_be_chosen()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        await SubmitAsync(admin, "/Admin/Library/Providers/Configure?id=wasm", "/Admin/Library/Providers/Configure?id=wasm&handler=Save", ("Id", "wasm"));

        Assert.DoesNotContain("value=\"wasm\"", await GetAsync(admin, AddApp));

        var forged = await SaveAppAsync(admin, ("Name", "Hollow Meridian"), ("Category", "Game"), ("FolderPath", Path.Combine(apps, "Hollow Meridian")), ("Provider", "wasm"), ("Operator", "true"));
        Assert.Equal(HttpStatusCode.OK, forged.StatusCode);
        Assert.Contains("not offered", await forged.Content.ReadAsStringAsync());
        Assert.Empty(await ItemsAsync());
    }

    [Fact]
    public async Task An_app_can_be_edited_and_the_change_is_audited()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(apps, "Hollow Meridian"));
        var id = (await ItemsAsync()).Single().Id;

        var edit = await GetAsync(admin, $"{AddApp}?id={id}");
        Assert.Contains("Edit Hollow Meridian", edit);
        Assert.Contains(Path.Combine(apps, "Hollow Meridian"), edit);

        var moved = Path.Combine(apps, "Moved");
        Directory.CreateDirectory(moved);
        var r = await SubmitAsync(admin, $"{AddApp}?id={id}", $"{SaveApp}&id={id}",
            ("Name", "Hollow Meridian"), ("Category", "App"), ("FolderPath", moved), ("Provider", "wasm"), ("Operator", "true"));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);

        var item = (await ItemsAsync()).Single();
        Assert.Equal(moved, item.AppFolder);
        Assert.Equal("App", item.Category);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Changed an app" && e.Details!.Contains(moved));
    }

    [Fact]
    public async Task An_app_whose_folder_is_gone_says_so()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Hollow Meridian");
        await AddAppAsync(admin, "Hollow Meridian", folder);

        Directory.Delete(folder, recursive: true);

        Assert.Contains("Not approved", await GetAsync(admin, "/Admin/Library"));
    }

    [Fact]
    public async Task Members_see_app_names_and_status_but_never_host_paths_and_cannot_manage_the_library()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(apps, "Hollow Meridian"));
        var member = await AddMemberAsync(admin);

        var home = await GetAsync(member, "/");
        Assert.Contains("Hollow Meridian", home);
        Assert.Contains("Needs your statement", home);                 // the card says where the app is for this person: not stated yet
        Assert.Contains("<span class=\"badge\">Game</span>", home);
        await StateAsync(member, (await ItemsAsync()).Single().Id);
        home = await GetAsync(member, "/");
        Assert.Contains("Running", home);                              // stating opens the app ("Confirm and open"), so its card now says Running
        Assert.DoesNotContain("Needs your statement", home);
        Assert.DoesNotContain(apps, home);
        Assert.DoesNotContain("Manage Library", home);

        foreach (var url in new[] { "/Admin/Library", AddApp })
            Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync(url)).StatusCode);

        var forged = await member.PostAsync(SaveApp, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Name"] = "Mine", ["FolderPath"] = apps, ["Provider"] = "wasm", ["Operator"] = "true",
        }));
        Assert.NotEqual(HttpStatusCode.OK, forged.StatusCode);
        Assert.Single(await ItemsAsync());
    }

    [Fact]
    public async Task The_library_folders_and_the_folder_browser_are_gone()
    {
        Host();
        var admin = await SetUpAdminAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/Admin/Library/Folders")).StatusCode);
        Assert.DoesNotContain("Folders<span", await GetAsync(admin, "/Admin/Library"));
    }
}
