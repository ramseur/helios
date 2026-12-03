// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>The Build tab and Set up a folder as an app: Helios reads a folder of a ready-made web app, asks a few questions, and writes build.json.</summary>
public sealed partial class PageTests
{
    private const string SetUpPage = "/Admin/Library/SetUp";

    private static readonly byte[] Wasm32 = [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0, 5, 3, 1, 0, 1];          // a module with a 32-bit memory
    private static readonly byte[] Wasm64 = [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0, 5, 3, 1, 4, 1];          // a module with a Memory64 memory

    /// <summary>A folder as a maker publishes a web build: an app folder with a page, a WebAssembly file and a notices file, and no build.json.</summary>
    private string LayWebApp(string name, bool withNotices = true, string page = "<!doctype html><html><head><title>x</title></head><body>hello</body></html>", byte[]? module = null)
    {
        var folder = Path.Combine(_dir, "web", name);
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), page);
        File.WriteAllBytes(Path.Combine(folder, "app", "game.wasm"), module ?? Wasm32);
        if (withNotices) File.WriteAllText(Path.Combine(folder, "app", "NOTICES.txt"), "Game, MIT");
        return folder;
    }

    private static (string, string)[] AnswersFor(string name = "Game", string license = "MIT", string notices = "app/NOTICES.txt", bool write = true) =>
        [("Name", name), ("Version", "1.0"), ("Publisher", "Makers"), ("SourceUrl", "https://example.org/src"), ("License", license), ("TermsUrl", "https://example.org/terms"),
         ("Entry", "app/index.html"), ("Wasm", "app/game.wasm"), ("Notices", notices), ("Network", ""), ("Arguments", ""), .. write ? new[] { ("Write", "true") } : []];

    private async Task WaitForPackAsync()
    {
        var jobs = _factory!.Services.GetRequiredService<PackJobs>();
        for (var i = 0; i < 200 && jobs.Current is { IsRunning: true }; i++) await Task.Delay(50);
        Assert.False(jobs.Current?.IsRunning, "the set-up did not finish");
    }

    [Fact]
    public async Task The_build_tab_has_both_ways_to_make_an_app_and_the_apps_tab_no_longer_has_the_build_button()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var build = WebUtility.HtmlDecode(await GetAsync(admin, "/Admin/Library/Build"));
        Assert.Contains("Set up a folder as an app", build);
        Assert.Contains("Build from source", build);
        Assert.Contains("Choose folder", build);
        Assert.Contains("Where it runs from:", build);

        var apps = await GetAsync(admin, "/Admin/Library");
        Assert.DoesNotContain("Build from source", apps);
        Assert.Contains("Build</a>", apps);                                    // the tab
    }

    [Fact]
    public async Task Setting_up_a_folder_shows_what_Helios_found_and_asks_only_what_it_cannot_know()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game", page: "<html><script src=\"https://cdn.example.net/lib.js\"></script></html>");

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{SetUpPage}?folder={Q(folder)}"));
        Assert.Contains("This folder has no <code>build.json</code>", page);
        Assert.Contains("app/index.html", page);
        Assert.Contains("app/game.wasm (32-bit)", page);
        Assert.Contains("app/NOTICES.txt", page);
        Assert.Contains("cdn.example.net", page);                              // the outside address its page asks for
        Assert.Contains("Write build.json and review", page);
        Assert.Contains("value=\"Game\"", page);                               // the name, from the folder's name
        Assert.False(File.Exists(Path.Combine(folder, "build.json")));          // looking changes nothing
    }

    [Fact]
    public async Task A_folder_with_no_app_folder_inside_is_explained_and_nothing_is_written()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(_dir, "web", "Flat");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), "<html></html>");

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{SetUpPage}?folder={Q(folder)}"));
        Assert.Contains("has no app folder inside", page);
        Assert.DoesNotContain("Write build.json and review", page);
    }

    [Fact]
    public async Task Nothing_is_written_until_the_box_is_ticked()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");

        var response = await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", AnswersFor(write: false));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);                  // the form again, with the reason
        Assert.Contains("Tick the box", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.False(File.Exists(Path.Combine(folder, "build.json")));
        Assert.Null(_factory!.Services.GetRequiredService<PackJobs>().Current);
    }

    [Fact]
    public async Task Setting_up_a_folder_writes_build_json_and_goes_on_to_the_review_with_the_folder_filled_in()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game");

        var started = await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", AnswersFor());
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        Assert.Equal("/Admin/Library/Build", Location(started));
        await WaitForPackAsync();

        var report = BundleValidator.Validate(folder);
        Assert.True(report.IsValid, report.Describe());
        Assert.Equal("Game", report.Manifest!.Name);
        Assert.Equal("MIT", report.Manifest.License.Id);
        Assert.Equal("app/NOTICES.txt", report.Manifest.Notices);
        Assert.Equal("wasm32", report.Manifest.Builds.Single().Target);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));                      // no temporary file left behind
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Set up a folder as an app");

        // the Build tab sends the admin on to the Add page's review, with the folder and name already there
        var next = await admin.GetAsync("/Admin/Library/Build");
        Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
        Assert.StartsWith("/Admin/Library/Add?folder=", Location(next));
        var review = WebUtility.HtmlDecode(await GetAsync(admin, Location(next)));
        Assert.Contains("Build found in the app folder", review);
        Assert.Contains(report.Fingerprint!, review);

        // a folder that already has its build.json goes straight to the review
        var again = await admin.GetAsync($"{SetUpPage}?folder={Q(folder)}");
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.StartsWith("/Admin/Library/Add?folder=", Location(again));
    }

    [Fact]
    public async Task Start_one_for_me_adds_a_notices_file_from_the_answers_and_lists_it()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game", withNotices: false);

        await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", AnswersFor(notices: "start"));
        await WaitForPackAsync();

        var written = File.ReadAllText(Path.Combine(folder, "app", "NOTICES.txt"));
        Assert.Contains("Game 1.0", written);
        Assert.Contains("License: MIT", written);
        Assert.Equal("app/NOTICES.txt", BundleValidator.Validate(folder).Manifest!.Notices);
    }

    [Fact]
    public async Task A_set_up_that_cannot_make_a_valid_app_says_why_and_leaves_the_folder_as_it_was()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var folder = LayWebApp("Game", withNotices: false);

        await SubmitAsync(admin, $"{SetUpPage}?folder={Q(folder)}", $"{SetUpPage}?handler=Start&folder={Q(folder)}", AnswersFor(license: "not a license!", notices: "start"));
        await WaitForPackAsync();

        var job = _factory!.Services.GetRequiredService<PackJobs>().Current!;
        Assert.Equal(PackPhase.Failed, job.Phase);
        Assert.Contains("license", job.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(folder, "build.json")));
        Assert.False(File.Exists(Path.Combine(folder, "app", "NOTICES.txt")));   // the notices file it started is taken away again
        var tab = WebUtility.HtmlDecode(await GetAsync(admin, "/Admin/Library/Build"));
        Assert.Contains("Try again", tab);
        Assert.Contains("Change the answers", tab);
    }

    [Fact]
    public void Stopping_leaves_the_folder_exactly_as_it_was_because_build_json_is_written_last()
    {
        var folder = LayWebApp("Stopped");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => BundlePacker.Pack(folder, new PackRequest("Game", "1", null, "MIT", null, null, "app/index.html", [new PackBuild("wasm32", "app/game.wasm")], [], "app/NOTICES.txt"), ct: cancel.Token));
        Assert.False(File.Exists(Path.Combine(folder, "build.json")));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public void A_set_up_reports_its_progress_in_bytes()
    {
        var folder = LayWebApp("Progress");
        var seen = new List<(long Done, long Total)>();

        var report = BundlePacker.Pack(folder, new PackRequest("Game", "1", null, "MIT", "https://example.org/t", "https://example.org/s", "app/index.html", [new PackBuild("wasm32", "app/game.wasm")], [], "app/NOTICES.txt"), (d, t) => { lock (seen) seen.Add((d, t)); });

        Assert.True(report.IsValid, report.Describe());
        Assert.NotEmpty(seen);
        Assert.Equal(seen[0].Total, seen.Max(s => s.Done));                      // it ends having read all of it
    }

    [Fact]
    public void The_scan_tells_a_32_bit_module_from_a_64_bit_one()
    {
        var folder = LayWebApp("Wide");
        File.WriteAllBytes(Path.Combine(folder, "app", "big.wasm"), Wasm64);

        var found = FolderScan.Scan(folder);
        Assert.Contains(found.Wasm, w => w.Path == "app/big.wasm" && w.Bits == 64);
        Assert.Contains(found.Wasm, w => w.Path == "app/game.wasm" && w.Bits == 32);
        Assert.Equal(["wasm32", "wasm64"], PackJobs.BuildsFor(found, "app/game.wasm").Select(b => b.Target).Order().ToArray());   // both widths are used
    }

    [Fact]
    public async Task The_folder_picker_returns_to_the_page_that_opened_it_with_what_was_chosen_and_what_was_there()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var other = Path.Combine(apps, "Pixel Bundle");

        // opened for the project folder on the Build tab: Use puts it in the project field and keeps the other field; Cancel keeps both
        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{Choose}?path={Q(apps)}&return=project&setup={Q(other)}&project="));
        Assert.Contains($"/Admin/Library/Build?setup={Q(other)}", page.Replace("&amp;", "&"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Admin/Library/Add", page);

        var use = Regex.Match(page, "<a class=\"btn primary\" href=\"([^\"]+)\">Use ").Groups[1].Value;
        Assert.StartsWith("/Admin/Library/Build?", use);
        Assert.Contains("project=", use);

        // the Build tab shows both folders, so nothing is lost
        var back = WebUtility.HtmlDecode(await GetAsync(admin, $"/Admin/Library/Build?setup={Q(other)}&project={Q(apps)}"));
        Assert.Contains($"value=\"{other}\"", back);
    }
}
