// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>The Catalog tab: apps Helios downloads from their makers' sites, checks against the checksums that ship with it, and adds only when an admin approves them.</summary>
public sealed partial class PageTests
{
    private const string CatalogPageUrl = "/Admin/Library/Catalog";
    private const string CatalogAddUrl = "/Admin/Library/CatalogAdd";

    /// <summary>A web server that is not one: it answers each address with the bytes it was given, and counts what was asked.</summary>
    private sealed class FakeMakersSite : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Redirects { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Asked { get; } = [];
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource FirstAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (Asked) Asked.Add(url);
            FirstAsked.TrySetResult();
            if (Hold is { } hold) await hold.Task.WaitAsync(ct);
            if (Redirects.TryGetValue(url, out var to))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri(to);
                return redirect;
            }

            return Files.TryGetValue(url, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private const string MakersHost = "https://files.example.org/tiny/";
    private static readonly byte[] TinyPage = "<!doctype html><html><head><title>Tiny</title></head><body>hello</body></html>"u8.ToArray();

    /// <summary>A catalog with a small downloadable app, one that cannot be added yet, and one that needs far more room than any disk has; and a site that serves the first.</summary>
    private FakeMakersSite UseCatalog(Action<List<Dictionary<string, object?>>>? change = null, byte[]? wasmOnServer = null)
    {
        var site = new FakeMakersSite();
        site.Files[MakersHost + "index.html"] = TinyPage;
        site.Files[MakersHost + "tiny.wasm"] = wasmOnServer ?? Wasm32;
        site.Files[MakersHost + "data.bin"] = new byte[300_000];

        var items = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["id"] = "tiny-game", ["title"] = "Tiny Game", ["tagline"] = "A very small game.", ["genre"] = "Game", ["publisher"] = "Tiny Makers", ["version"] = "1.2", ["license"] = "MIT", ["sizeBytes"] = 0,
                ["helios"] = new Dictionary<string, object?>
                {
                    ["category"] = "Game", ["termsUrl"] = "https://example.org/license", ["sourceUrl"] = "https://example.org/source", ["entry"] = "app/index.html",
                    ["builds"] = new[] { new { target = "wasm32", file = "app/tiny.wasm" } }, ["network"] = Array.Empty<string>(), ["notices"] = "Tiny Game, MIT.\nBy Tiny Makers.\n",
                    ["files"] = new object[]
                    {
                        new { path = "app/index.html", url = MakersHost + "index.html", size = TinyPage.Length, sha256 = Sha256Of(TinyPage) },
                        new { path = "app/tiny.wasm", url = MakersHost + "tiny.wasm", size = Wasm32.Length, sha256 = Sha256Of(Wasm32) },
                        new { path = "app/data.bin", url = MakersHost + "data.bin", size = 300_000, sha256 = Sha256Of(new byte[300_000]) },
                    },
                },
            },
            new()
            {
                ["id"] = "needs-outside", ["title"] = "Needs Outside", ["tagline"] = "Needs something Helios cannot allow yet.", ["genre"] = "Emulator", ["license"] = "MIT", ["sizeBytes"] = 3_000_000,
                ["helios"] = new Dictionary<string, object?> { ["category"] = "Emulator", ["blocked"] = "Needs outside scripts, which Helios cannot allow yet." },
            },
            new()
            {
                ["id"] = "huge-atlas", ["title"] = "Huge Atlas", ["tagline"] = "More than any disk has room for.", ["genre"] = "App", ["license"] = "ODbL-1.0", ["sizeBytes"] = 0,
                ["helios"] = new Dictionary<string, object?>
                {
                    ["category"] = "App", ["entry"] = "app/index.html", ["builds"] = Array.Empty<object>(), ["notices"] = "x",
                    ["files"] = new object[] { new { path = "app/index.html", url = "https://atlas.example.org/index.html", size = 900_000_000_000_000L, sha256 = new string('a', 64) } },
                },
            },
        };
        change?.Invoke(items);

        _catalogPath = Path.Combine(_dir, "catalog.json");
        File.WriteAllText(_catalogPath, JsonSerializer.Serialize(items));
        Host(configure: s => s.AddHttpClient(CatalogDownloads.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => site));
        return site;
    }

    private async Task WaitForCatalogAsync(CatalogPhase phase)
    {
        var downloads = _factory!.Services.GetRequiredService<CatalogDownloads>();
        for (var i = 0; i < 400; i++)
        {
            if (downloads.Current?.Phase == phase) return;
            await Task.Delay(25);
        }

        Assert.Fail($"The download never reached {phase}; it is {downloads.Current?.Phase}: {downloads.Current?.Message}");
    }

    private Task<HttpResponseMessage> StartCatalogAddAsync(HttpClient admin, string id) =>
        SubmitAsync(admin, CatalogPageUrl, $"{CatalogPageUrl}?handler=Add&id={id}");

    [Fact]
    public async Task The_catalog_lists_each_app_with_its_status_and_the_count_is_on_the_tab()
    {
        UseCatalog();
        var admin = await SetUpAdminAsync();

        var page = WebUtility.HtmlDecode(await GetAsync(admin, CatalogPageUrl));
        Assert.Contains("Catalog<span class=\"count\">3</span>", page);
        Assert.Contains("Tiny Game", page);
        Assert.Contains("A very small game.", page);
        Assert.Contains("data-category=\"Emulator\"", page);
        Assert.Contains("3 available, 0 added", page);
        Assert.Contains("Needs outside scripts, which Helios cannot allow yet.", page);            // blocked, with the reason in its status
        Assert.Contains("Not enough room", page);                                                   // 900 TB does not fit anywhere
        Assert.Contains("Search the catalog", page);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "handler=Add"));  // only the one app that can be added has a working Add
    }

    [Fact]
    public async Task Adding_downloads_every_file_checks_it_and_waits_for_approval_and_nothing_is_added_until_then()
    {
        var site = UseCatalog();
        var admin = await SetUpAdminAsync();

        var started = await StartCatalogAddAsync(admin, "tiny-game");
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        Assert.Equal($"{CatalogAddUrl}?id=tiny-game", Location(started));
        await WaitForCatalogAsync(CatalogPhase.Checked);

        Assert.Empty(await ItemsAsync());                                                  // downloaded and checked, not added
        Assert.Equal(3, site.Asked.Count);
        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{CatalogAddUrl}?id=tiny-game"));
        Assert.Contains("Checked: waiting for your approval", page);
        Assert.Contains("Every file matches the checksum shipped with Helios", page);
        Assert.Contains("app/index.html", page);
        Assert.Contains("What Helios found", page);
        Assert.Contains("Tiny Game 1.2", page);
        Assert.Contains("I approve this build, with this fingerprint", page);
        Assert.Contains("Approve and add", page);
        Assert.Contains("files.example.org", page);

        var folder = _factory!.Services.GetRequiredService<CatalogDownloads>().FolderOf("tiny-game");
        Assert.StartsWith(Path.GetFullPath(Path.Combine(_dir, "data", "apps")), folder, StringComparison.OrdinalIgnoreCase);
        var report = BundleValidator.Validate(folder);
        Assert.True(report.IsValid, report.Describe());
        Assert.Equal("Tiny Game, MIT.\nBy Tiny Makers.\n", File.ReadAllText(Path.Combine(folder, "app", "NOTICES.txt")));
        Assert.False(Directory.Exists(folder + ".partial"));
    }

    [Fact]
    public async Task Approving_adds_the_app_from_its_own_folder_and_the_catalog_says_Added()
    {
        UseCatalog();
        var admin = await SetUpAdminAsync();
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Checked);
        var folder = _factory!.Services.GetRequiredService<CatalogDownloads>().FolderOf("tiny-game");
        var fingerprint = BundleGate.Check(folder, null).ApprovalFingerprint!;

        // without the tick it is not added
        var refused = await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", $"{CatalogAddUrl}?handler=Approve&id=tiny-game", ("Category", "Game"), ("Fingerprint", fingerprint));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Empty(await ItemsAsync());

        var approved = await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", $"{CatalogAddUrl}?handler=Approve&id=tiny-game", ("Category", "Game"), ("Fingerprint", fingerprint), ("Operator", "true"));
        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        var item = Assert.Single(await ItemsAsync());
        Assert.Equal("Tiny Game", item.Name);
        Assert.Equal("Game", item.Category);
        Assert.Equal(Path.GetFullPath(folder), item.AppFolder, ignoreCase: true);
        Assert.NotNull(item.BuildFingerprint);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Added an app from the Catalog");

        var catalog = WebUtility.HtmlDecode(await GetAsync(admin, CatalogPageUrl));
        Assert.Contains("2 available, 1 added", catalog);
        Assert.Contains("Added", catalog);
        Assert.Contains("Tiny Game", await GetAsync(admin, "/Admin/Library"));
        Assert.Contains("Tiny Game", await GetAsync(admin, "/"));                       // and in everyone's Library
    }

    [Fact]
    public async Task A_file_that_does_not_match_its_checksum_stops_the_download_names_the_file_and_keeps_nothing()
    {
        var tampered = (byte[])Wasm32.Clone();
        tampered[^1] ^= 0xFF;
        UseCatalog(wasmOnServer: tampered);
        var admin = await SetUpAdminAsync();

        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Failed);

        var downloads = _factory!.Services.GetRequiredService<CatalogDownloads>();
        Assert.Contains("app/tiny.wasm", downloads.Current!.Message);
        Assert.Contains("does not match its checksum", downloads.Current.Message);
        Assert.Contains("Nothing was added", downloads.Current.Message);
        Assert.False(Directory.Exists(downloads.FolderOf("tiny-game")));
        Assert.False(Directory.Exists(downloads.FolderOf("tiny-game") + ".partial"));
        Assert.Empty(await ItemsAsync());
        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{CatalogAddUrl}?id=tiny-game"));
        Assert.Contains("Failed", page);
        Assert.Contains("app/tiny.wasm", page);
        Assert.DoesNotContain("Approve and add", page);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "A Catalog download failed");
    }

    [Fact]
    public async Task A_file_that_is_missing_on_the_makers_site_fails_the_download_and_a_redirect_to_another_host_is_refused()
    {
        var site = UseCatalog();
        var admin = await SetUpAdminAsync();
        site.Files.Remove(MakersHost + "tiny.wasm");
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Failed);
        Assert.Contains("404", _factory!.Services.GetRequiredService<CatalogDownloads>().Current!.Message);

        site.Files[MakersHost + "tiny.wasm"] = Wasm32;
        site.Redirects[MakersHost + "index.html"] = "https://evil.example.net/index.html";
        site.Files["https://evil.example.net/index.html"] = TinyPage;
        await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", $"{CatalogAddUrl}?handler=Discard&id=tiny-game");
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Failed);
        Assert.Contains("evil.example.net", _factory.Services.GetRequiredService<CatalogDownloads>().Current!.Message);
        Assert.DoesNotContain(site.Asked, a => a.Contains("evil.example.net"));            // never even asked
        Assert.Empty(await ItemsAsync());
    }

    [Fact]
    public async Task While_it_downloads_the_page_shows_the_progress_and_Cancel_keeps_nothing()
    {
        var site = UseCatalog();
        site.Hold = new TaskCompletionSource();
        var admin = await SetUpAdminAsync();

        await StartCatalogAddAsync(admin, "tiny-game");
        await site.FirstAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{CatalogAddUrl}?id=tiny-game"));
        Assert.Contains("Downloading", page);
        Assert.Contains("<progress", page);
        Assert.Contains("http-equiv=\"refresh\"", page);
        Assert.Contains("Cancel", page);
        Assert.DoesNotContain("What Helios found", page);                                 // not shown until it is checked

        // one download at a time, and pressing Add again for the same app goes back to it
        var again = await StartCatalogAddAsync(admin, "tiny-game");
        Assert.Equal($"{CatalogAddUrl}?id=tiny-game", Location(again));
        Assert.Single(site.Asked);

        await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", $"{CatalogAddUrl}?handler=Cancel&id=tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Cancelled);
        var downloads = _factory!.Services.GetRequiredService<CatalogDownloads>();
        Assert.False(Directory.Exists(downloads.FolderOf("tiny-game")));
        Assert.False(Directory.Exists(downloads.FolderOf("tiny-game") + ".partial"));
        Assert.Empty(await ItemsAsync());
    }

    [Fact]
    public async Task Discard_deletes_what_was_downloaded()
    {
        UseCatalog();
        var admin = await SetUpAdminAsync();
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Checked);
        var folder = _factory!.Services.GetRequiredService<CatalogDownloads>().FolderOf("tiny-game");
        Assert.True(Directory.Exists(folder));

        // press the page's own Discard button: whatever address it posts to is what is used, so a button that forgets the app's id is caught here
        var review = WebUtility.HtmlDecode(await GetAsync(admin, $"{CatalogAddUrl}?id=tiny-game"));
        var action = System.Text.RegularExpressions.Regex.Match(review, "<button[^>]*formaction=\"([^\"]+)\"[^>]*>Discard</button>").Groups[1].Value;
        Assert.Contains("handler=Discard", action);
        Assert.Contains("tiny-game", action);
        var discarded = await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", action);
        Assert.Equal(CatalogPageUrl, Location(discarded));
        Assert.False(Directory.Exists(folder));
        Assert.Null(_factory!.Services.GetRequiredService<CatalogDownloads>().Current);
        Assert.Empty(await ItemsAsync());
        var grid = await GetAsync(admin, CatalogPageUrl);
        Assert.Contains("3 available, 0 added", grid);
        Assert.DoesNotContain("Continue", grid);                                          // it is not "being added" any more
        Assert.DoesNotContain("Being added", grid);

        // and a Discard that arrives without the app's id still throws away the one download that is waiting
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Checked);
        await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", $"{CatalogAddUrl}?handler=Discard");
        Assert.Null(_factory.Services.GetRequiredService<CatalogDownloads>().Current);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task An_app_that_is_blocked_or_needs_too_much_room_cannot_be_started_and_members_cannot_use_the_catalog()
    {
        var site = UseCatalog();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        foreach (var id in new[] { "needs-outside", "huge-atlas", "no-such-app" })
        {
            var refused = await StartCatalogAddAsync(admin, id);
            Assert.Equal(CatalogPageUrl, Location(refused));
        }

        Assert.Empty(site.Asked);                                                          // nothing was fetched
        Assert.Null(_factory!.Services.GetRequiredService<CatalogDownloads>().Current);

        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync(CatalogPageUrl)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await member.PostAsync($"{CatalogPageUrl}?handler=Add&id=tiny-game", new StringContent(""))).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync($"{CatalogAddUrl}?id=tiny-game")).StatusCode);
        Assert.Empty(site.Asked);
    }

    [Fact]
    public void A_catalog_entry_that_is_not_complete_or_safe_is_left_out_without_hiding_the_rest()
    {
        var json = """
            [
              { "id": "good", "title": "Good", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1,
                "helios": { "entry": "app/index.html", "builds": [], "files": [ { "path": "app/index.html", "url": "https://x.example.org/i.html", "size": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } },
              { "id": "plain-http", "title": "Http", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1,
                "helios": { "entry": "app/index.html", "builds": [], "files": [ { "path": "app/index.html", "url": "http://x.example.org/i.html", "size": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } },
              { "id": "no-checksum", "title": "None", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1,
                "helios": { "entry": "app/index.html", "builds": [], "files": [ { "path": "app/index.html", "url": "https://x.example.org/i.html", "size": 1, "sha256": "abc" } ] } },
              { "id": "escapes", "title": "Escapes", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1,
                "helios": { "entry": "app/index.html", "builds": [], "files": [ { "path": "../outside.txt", "url": "https://x.example.org/i.html", "size": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } },
              { "id": "no-files", "title": "NoFiles", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1, "helios": { "entry": "app/index.html", "builds": [] } },
              { "id": "Bad Id", "title": "BadId", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1, "helios": { "blocked": "later" } }
            ]
            """;

        var catalog = CatalogFile.Parse(json);

        Assert.Equal(["good"], catalog.Items.Select(i => i.Id).ToArray());
        Assert.Equal(5, catalog.Problems.Count);
        Assert.Contains(catalog.Problems, p => p.StartsWith("plain-http") && p.Contains("https"));
        Assert.Contains(catalog.Problems, p => p.StartsWith("escapes"));
        Assert.Empty(CatalogFile.Parse("not json").Items);
    }

    [Fact]
    public void The_catalog_that_ships_with_Helios_is_complete_and_every_download_is_pinned_by_a_checksum()
    {
        var catalog = CatalogFile.Load(Path.Combine(AppContext.BaseDirectory, "catalog", CatalogFile.FileName));

        Assert.Empty(catalog.Problems);
        Assert.Equal(["warzone-2100", "n64wasm", "tabstationtoo", "ruffle", "browserpod", "helios-check"], catalog.Items.Select(i => i.Id).ToArray());
        foreach (var item in catalog.Items.Where(i => i.Helios.Files is not null))
        {
            Assert.All(item.Helios.Files!.Where(f => f.Text is null), f => Assert.StartsWith("https://", f.Url));
            Assert.All(item.Helios.Files!, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
            Assert.Contains(item.Helios.Files!, f => f.Path == item.Helios.Entry);
            Assert.All(item.Helios.Builds!, b => Assert.Contains(item.Helios.Files!, f => f.Path == b.File));
        }

        var n64 = catalog.Find("n64wasm")!;
        Assert.Null(n64.Helios.Blocked);                                                  // switched on: outside access exists now
        Assert.Equal(["scripts", "styles", "eval"], n64.Helios.Needs!.ToArray());         // and it asks for what its page needs
        Assert.Equal(8, n64.Helios.Files!.Count);                                         // its files are pinned, straight from the maker's repository
        Assert.All(n64.Helios.Files, f => Assert.StartsWith("https://raw.githubusercontent.com/nbarkhina/N64Wasm/f2db6b4f", f.Url));
        Assert.True(catalog.Find("helios-check")!.IsLocal);
    }

    [Fact]
    public async Task An_app_that_needs_outside_access_offers_it_ticked_and_only_what_stays_ticked_is_approved_with_the_build()
    {
        UseCatalog(items => ((Dictionary<string, object?>)items[0]["helios"]!)["needs"] = new[] { "scripts", "styles", "eval" });
        var admin = await SetUpAdminAsync();
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Checked);

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{CatalogAddUrl}?id=tiny-game"));
        Assert.Contains("This app asks for outside access", page);
        Assert.Contains("Outside scripts.", page);
        Assert.Contains("Stronger than the others.", page);                               // run text as code carries its warning
        Assert.Contains("name=\"Outside[scripts]\" value=\"on\" checked", page);
        Assert.Contains("name=\"Outside[eval]\" value=\"on\" checked", page);
        Assert.Contains("with this fingerprint and the outside access ticked above", page);

        // the admin leaves run-text-as-code unticked: only scripts and styles are approved
        var folder = _factory!.Services.GetRequiredService<CatalogDownloads>().FolderOf("tiny-game");
        var approved = await SubmitAsync(admin, $"{CatalogAddUrl}?id=tiny-game", $"{CatalogAddUrl}?handler=Approve&id=tiny-game", ("Category", "Game"), ("Operator", "true"), ("Outside[scripts]", "on"), ("Outside[styles]", "on"));
        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        var item = Assert.Single(await ItemsAsync());
        Assert.Equal("[\"scripts\",\"styles\"]", item.OutsideAccess);
        Assert.Equal(BundleGate.Check(folder, null).Fingerprint, item.BuildFingerprint);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Added an app from the Catalog" && e.Details!.Contains("outside access: scripts, styles"));
    }

    [Fact]
    public void A_catalog_entry_that_asks_for_something_that_is_not_an_outside_access_option_is_left_out()
    {
        var json = """
            [ { "id": "odd", "title": "Odd", "tagline": "t", "genre": "App", "license": "MIT", "sizeBytes": 1,
                "helios": { "entry": "app/index.html", "builds": [], "needs": ["scripts", "camera"],
                  "files": [ { "path": "app/index.html", "url": "https://x.example.org/i.html", "size": 1, "sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } } ]
            """;

        var catalog = CatalogFile.Parse(json);

        Assert.Empty(catalog.Items);
        Assert.Contains("camera", Assert.Single(catalog.Problems));                       // device features are not built, so an entry cannot ask for one
    }

    [Fact]
    public void A_file_that_Helios_provides_carries_its_text_and_it_must_match_its_size_and_checksum_and_the_copy_kept_in_the_repository()
    {
        var catalog = CatalogFile.Load(Path.Combine(AppContext.BaseDirectory, "catalog", CatalogFile.FileName));
        var ruffle = catalog.Find("ruffle")!;
        var page = ruffle.Helios.Files!.Single(f => f.Text is not null);

        Assert.Equal("app/index.html", page.Path);
        Assert.Null(page.Url);
        Assert.Equal(["cdn.jsdelivr.net"], ruffle.Hosts.ToArray());                       // only the other files are downloaded
        Assert.Empty(ruffle.Helios.Needs ?? []);                                          // it needs no outside access: Ruffle's own script reaches nowhere
        // the page in the catalog is the page kept as a file in the repository, so it can be read and reviewed there
        var kept = File.ReadAllText(Path.Combine(RepoRoot(), "catalog", "files", "ruffle", "index.html")).Replace("\r\n", "\n");
        Assert.Equal(kept, page.Text);

        // a text that does not match its checksum is refused when the catalog is read
        var json = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new { id = "bad", title = "Bad", tagline = "t", genre = "App", license = "MIT", sizeBytes = 1, helios = new { entry = "app/index.html", builds = Array.Empty<object>(),
                files = new object[] { new { path = "app/index.html", text = "hello", size = 5, sha256 = new string('0', 64) } } } },
            new { id = "both", title = "Both", tagline = "t", genre = "App", license = "MIT", sizeBytes = 1, helios = new { entry = "app/index.html", builds = Array.Empty<object>(),
                files = new object[] { new { path = "app/index.html", url = "https://x.example.org/i.html", text = "hello", size = 5, sha256 = Sha256Of("hello"u8.ToArray()) } } } },
            new { id = "fine", title = "Fine", tagline = "t", genre = "App", license = "MIT", sizeBytes = 1, helios = new { entry = "app/index.html", builds = Array.Empty<object>(),
                files = new object[] { new { path = "app/index.html", text = "hello", size = 5, sha256 = Sha256Of("hello"u8.ToArray()) } } } },
        });
        var read = CatalogFile.Parse(json);
        Assert.Equal(["fine"], read.Items.Select(i => i.Id).ToArray());
        Assert.Equal(2, read.Problems.Count);
    }

    [Fact]
    public async Task A_file_Helios_provides_is_written_into_the_app_and_listed_with_the_downloaded_ones()
    {
        var site = UseCatalog(items =>
        {
            var files = (object[])((Dictionary<string, object?>)items[0]["helios"]!)["files"]!;
            var page = "<html><body>a player page</body></html>";
            ((Dictionary<string, object?>)items[0]["helios"]!)["files"] = files.Where(f => !f.ToString()!.Contains("index.html")).Append(
                new { path = "app/index.html", text = page, size = Encoding.UTF8.GetByteCount(page), sha256 = Sha256Of(Encoding.UTF8.GetBytes(page)) }).ToArray();
        });
        var admin = await SetUpAdminAsync();

        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Checked);

        var folder = _factory!.Services.GetRequiredService<CatalogDownloads>().FolderOf("tiny-game");
        Assert.Equal("<html><body>a player page</body></html>", File.ReadAllText(Path.Combine(folder, "app", "index.html")));
        Assert.DoesNotContain(site.Asked, a => a.EndsWith("index.html"));                  // it was never asked for: Helios wrote it
        Assert.Equal(2, site.Asked.Count);                                                  // only the two other files were downloaded
        Assert.True(BundleValidator.Validate(folder).IsValid);
    }

    [Fact]
    public void BrowserPod_is_listed_the_way_its_licence_allows_and_carries_its_conditions_and_the_options_it_needs()
    {
        var catalog = CatalogFile.Load(Path.Combine(AppContext.BaseDirectory, "catalog", CatalogFile.FileName));
        var pod = catalog.Find("browserpod")!;
        var files = pod.Helios.Files!;

        // only the small unmodified package comes from npm, at a version that cannot change; the runtime and disk images are never listed, so Helios never copies or hosts them
        Assert.All(files.Where(f => f.Text is null), f => Assert.StartsWith("https://cdn.jsdelivr.net/npm/@leaningtech/browserpod@4.3.1/", f.Url));
        Assert.Equal(["cdn.jsdelivr.net"], pod.Hosts.ToArray());
        Assert.DoesNotContain(files, f => (f.Url ?? "").Contains("rt.browserpod.io") || (f.Url ?? "").Contains("disks.browserpod.io"));
        Assert.Contains(files, f => f.Path == "app/lib/browserpod/LICENSE.txt");              // the licence travels with the package
        Assert.Contains(files, f => f.Path == "app/lib/browserpod/COPYRIGHT.txt");
        Assert.Equal(["rt.browserpod.io", "disks.browserpod.io"], pod.Helios.Network!.ToArray());

        // what it needs: scripts from the vendor, connections and WebSockets for the runtime and disk, running text as code (the package does), and no WebAssembly file of its own
        Assert.Equal(["scripts", "connect", "websocket", "eval", "nowasm", "frames"], pod.Helios.Needs!.ToArray());   // frames: the IDE choice shows BrowserCode in a frame
        Assert.Empty(pod.Helios.Builds!);
        Assert.Equal("LicenseRef-BrowserPod-Community", pod.License);

        // the page Helios provides shows the credit the licence requires, links the vendor, and loads nothing until the person presses Start
        var page = files.Single(f => f.Text is not null).Text!;
        Assert.Contains("Powered by <a href=\"https://browserpod.io\"", page);
        Assert.Contains("Their servers see your IP address", page);
        Assert.Contains("addEventListener('click'", page);

        // it offers Terminal, IDE or AI workloads. The IDE is BrowserCode's own playground (the template is chosen inside it); the agents are BrowserCode's embedded agent view, because its own
        // agent pages cannot be framed on another site. Everything of BrowserCode's is framed only after the person chooses, with the isolation the embed needs
        Assert.Contains("<h2>Terminal</h2>", page);
        Assert.Contains("<h2>IDE</h2>", page);
        Assert.Contains("<h2>AI workloads</h2>", page);
        Assert.DoesNotContain("<iframe", page);                                              // no frame in the page itself: it is created only when one is opened
        Assert.Contains("frame.setAttribute('allow', 'cross-origin-isolated')", page);
        Assert.Contains("'https://browsercode.io/embed?' + kind", page);
        Assert.Contains("'https://browsercode.io/' + kind.slice(5)", page);                   // the playground page
        Assert.Contains("openFrame('page=ide', 'IDE')", page);
        foreach (var agent in new[] { "agent=claude", "agent=codex", "agent=pi" }) Assert.Contains($"value=\"{agent}\"", page);
        Assert.DoesNotContain("framework=", page);                                           // the templates are chosen inside BrowserCode, not in a list here
        foreach (var button in new[] { "['page=ide', 'IDE']", "['agent=claude', 'Claude Code']", "['agent=codex', 'Codex CLI']", "['agent=pi', 'Pi']" }) Assert.Contains(button, page);   // the switcher above the frame
        Assert.Contains("the Agents button inside the IDE shows a blank page here", page);    // and it says why
        Assert.Contains("BrowserCode only allows its agent pages on its own site", page);
        Assert.Contains("a separate site run by Leaning Technologies at <code>browsercode.io</code>", page);
        Assert.Contains("which see your IP address", page);
        Assert.Contains("may count visits with its own analytics", page);
        Assert.Equal(File.ReadAllText(Path.Combine(RepoRoot(), "catalog", "files", "browserpod", "index.html")).Replace("\r\n", "\n"), page);

        // the conditions are said in plain words and name each one
        Assert.Contains("Powered by BrowserPod", pod.Helios.Conditions);
        Assert.Contains("never copied, hosted or mirrored", pod.Helios.Conditions);
        Assert.Contains("IP address", pod.Helios.Conditions);
        Assert.Contains("Enterprise Licence", pod.Helios.Conditions);
    }

    [Fact]
    public async Task The_review_shows_the_licence_and_credit_conditions_with_a_link_to_the_terms()
    {
        UseCatalog(items =>
        {
            var h = (Dictionary<string, object?>)items[0]["helios"]!;
            h["conditions"] = "Credit: the page must show Powered by Example.\nLoad the runtime from the vendor and never host it.";
            h["termsUrl"] = "https://example.org/license";
        });
        var admin = await SetUpAdminAsync();
        await StartCatalogAddAsync(admin, "tiny-game");
        await WaitForCatalogAsync(CatalogPhase.Checked);

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"{CatalogAddUrl}?id=tiny-game"));

        Assert.Contains("Licence and credit", page);
        Assert.Contains("Credit: the page must show Powered by Example.", page);
        Assert.Contains("Load the runtime from the vendor and never host it.", page);
        Assert.Contains("href=\"https://example.org/license\"", page);
    }
}
