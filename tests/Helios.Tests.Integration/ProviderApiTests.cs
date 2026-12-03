// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>Provider install endpoints through the real host and database, with only the network faked.</summary>
public sealed class ProviderApiTests : IDisposable
{
    private static readonly DateTimeOffset Day1 = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("helios-papi-").FullName;
    private readonly FakeReleaseSource _releases = new();
    private readonly FakeDownloader _downloads = new();
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private WebApplicationFactory<Program> Host(string digestMode)
    {
        var providers = Path.Combine(_dir, "providers-manifests", "fakeprov");
        Directory.CreateDirectory(providers);
        File.WriteAllText(Path.Combine(providers, "manifest.json"), $$"""
        {
          "id": "fakeprov", "displayName": "Fake provider", "contractVersion": 1,
          "platforms": ["{{Platform}}"], "systems": ["test"], "license": "MIT",
          "source": { "type": "github-release", "repo": "test/repo", "assetPattern": "test-*-{platform}.zip", "integrity": { "digest": "{{digestMode}}" } }
        }
        """);

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "data", "helios.db"));
            b.UseSetting("Helios:ProvidersPath", Path.Combine(_dir, "providers-manifests"));
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IReleaseSource>();
                s.RemoveAll<IAssetDownloader>();
                s.AddSingleton<IReleaseSource>(_releases);
                s.AddSingleton<IAssetDownloader>(_downloads);
            });
        });
        _disposables.Add(factory);
        return factory;
    }

    private async Task<HttpClient> AdminAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        _disposables.Add(client);
        var setup = await client.PostAsJsonAsync("/api/setup", new { userName = "admin", password = "admin-test-password-1", acceptTerms = true });
        Assert.Equal(HttpStatusCode.Created, setup.StatusCode);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    public async Task Only_admins_can_install_providers()
    {
        var factory = Host("github-api");
        var anonymous = factory.CreateClient();
        _disposables.Add(anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/providers/fakeprov/prepare", new { })).StatusCode);

        var admin = await AdminAsync(factory);
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users", new { userName = "pal", password = "starter-pass-12345" })).StatusCode);
        var pal = factory.CreateClient();
        _disposables.Add(pal);
        await pal.PostAsJsonAsync("/api/auth/login", new { userName = "pal", password = "starter-pass-12345" });
        await pal.PostAsJsonAsync("/api/auth/accept-terms", new { accept = true });
        await pal.PostAsJsonAsync("/api/auth/password", new { newPassword = "pal-chosen-pass-1234" });

        Assert.Equal(HttpStatusCode.OK, (await pal.GetAsync("/api/providers")).StatusCode); // members may look
        Assert.Equal(HttpStatusCode.Forbidden, (await pal.PostAsJsonAsync("/api/providers/fakeprov/prepare", new { })).StatusCode);
    }

    [Fact]
    public async Task Verified_install_shows_up_as_current_with_its_integrity_level()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await AdminAsync(Host("github-api"));

        var prepare = await admin.PostAsJsonAsync("/api/providers/fakeprov/prepare", new { });
        Assert.Equal(HttpStatusCode.OK, prepare.StatusCode);
        var info = await Json(prepare);
        Assert.Equal("PublisherChecksum", info.GetProperty("integrity").GetString());
        Assert.False(info.GetProperty("requiresApproval").GetBoolean());

        var commit = await admin.PostAsJsonAsync($"/api/providers/prepared/{info.GetProperty("preparedId").GetString()}/commit", new { approve = false });
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);

        var listed = (await Json(await admin.GetAsync("/api/providers"))).EnumerateArray().Single();
        var installed = listed.GetProperty("installed").EnumerateArray().Single();
        Assert.Equal("v1", installed.GetProperty("version").GetString());
        Assert.True(installed.GetProperty("current").GetBoolean());
        Assert.Equal("PublisherChecksum", installed.GetProperty("integrity").GetString());
    }

    [Fact]
    public async Task An_unverified_install_needs_explicit_approval_of_the_shown_file()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"), publisherDigest: false);
        var admin = await AdminAsync(Host("none"));

        var info = await Json(await admin.PostAsJsonAsync("/api/providers/fakeprov/prepare", new { }));
        Assert.True(info.GetProperty("requiresApproval").GetBoolean());
        Assert.Equal(64, info.GetProperty("sha256").GetString()!.Length);
        var url = $"/api/providers/prepared/{info.GetProperty("preparedId").GetString()}/commit";

        var refused = await admin.PostAsJsonAsync(url, new { approve = false });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("ApprovalRequired", (await Json(refused)).GetProperty("kind").GetString());

        var approved = await admin.PostAsJsonAsync(url, new { approve = true });
        Assert.Equal(HttpStatusCode.Created, approved.StatusCode);
        Assert.Equal("FirstUse", (await Json(approved)).GetProperty("integrity").GetString());
    }

    [Fact]
    public async Task A_download_that_fails_the_publisher_checksum_is_rejected()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"), digestOverride: new string('a', 64));
        var admin = await AdminAsync(Host("github-api"));

        var response = await admin.PostAsJsonAsync("/api/providers/fakeprov/prepare", new { });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("IntegrityMismatch", (await Json(response)).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Rolling_back_switches_the_current_version_in_the_database()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await AdminAsync(Host("github-api"));
        await InstallLatestAsync(admin);
        AddRelease(_releases, _downloads, "v2", Day1.AddDays(7), FakeProviderZip("v2"));
        await InstallLatestAsync(admin);
        Assert.Equal("v2", await CurrentVersionAsync(admin));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/providers/fakeprov/current", new { version = "v1" })).StatusCode);

        Assert.Equal("v1", await CurrentVersionAsync(admin));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/providers/fakeprov/current", new { version = "v9" })).StatusCode);
    }

    [Fact]
    public async Task Unknown_providers_are_not_found()
    {
        var admin = await AdminAsync(Host("github-api"));

        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/providers/nope/prepare", new { })).StatusCode);
    }

    private static async Task InstallLatestAsync(HttpClient admin)
    {
        var info = await Json(await admin.PostAsJsonAsync("/api/providers/fakeprov/prepare", new { }));
        var commit = await admin.PostAsJsonAsync($"/api/providers/prepared/{info.GetProperty("preparedId").GetString()}/commit", new { approve = false });
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
    }

    private static async Task<string?> CurrentVersionAsync(HttpClient admin) =>
        (await Json(await admin.GetAsync("/api/providers"))).EnumerateArray().Single()
            .GetProperty("installed").EnumerateArray().Single(i => i.GetProperty("current").GetBoolean())
            .GetProperty("version").GetString();
}
