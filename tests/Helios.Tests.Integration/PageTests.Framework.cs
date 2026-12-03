// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Json;
using static Helios.Tests.Integration.InstallTestSupport;
using Helios.Domain;

namespace Helios.Tests.Integration;

/// <summary>Emscripten is a staff provider with the role "framework": it has a card and a Configure page, cannot be installed yet, and is never a place to run apps.</summary>
public sealed partial class PageTests
{
    private const string EmscriptenConfigure = "/Admin/Library/Providers/Configure?id=emscripten";

    private void AddEmscriptenManifest()
    {
        var dir = Path.Combine(_dir, "manifests", "emscripten");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), $$"""
        {
          "id": "emscripten", "displayName": "Emscripten", "contractVersion": 1, "role": "framework",
          "platforms": ["{{Platform}}"], "systems": [], "license": "MIT AND NCSA",
          "framework": { "version": "7.0.1", "approxSizeBytes": 2126512128 },
          "source": { "type": "emsdk", "repo": "emscripten-core/emsdk", "assetPattern": "" }
        }
        """);
    }

    [Fact]
    public async Task The_providers_page_shows_Emscripten_as_a_framework_with_its_size_and_disk_check_and_an_Install_link()
    {
        AddEmscriptenManifest();
        Host();
        var admin = await SetUpAdminAsync();

        var page = await GetAsync(admin, ProvidersPage);
        var start = page.IndexOf("Emscripten <span", StringComparison.Ordinal);
        Assert.True(start >= 0, "There is no Emscripten card.");
        var card = page[start..page.IndexOf("</article>", start, StringComparison.Ordinal)];

        Assert.Contains("Framework", card);
        Assert.Contains("Not installed", card);
        Assert.Contains("7.0.1", card);
        Assert.Contains("2.0 GB", card);
        Assert.Matches("(Room for it|Not enough room|Free space couldn)", card);
        Assert.Contains("supplies libraries to engines", card);
        Assert.Contains("Configure", card);
        Assert.Contains("Providers/Framework?id=emscripten", card); // Install goes to the framework's own page
        Assert.DoesNotContain("Install latest", card);
    }

    [Fact]
    public async Task Emscripten_cannot_be_installed_through_the_engine_installer_and_is_not_offered_as_an_engine()
    {
        AddEmscriptenManifest();
        Host();
        var admin = await SetUpAdminAsync();

        var prepare = await SubmitAsync(admin, ProvidersPage, "/Admin/Library/Providers/Install?id=emscripten&handler=Prepare");
        Assert.Equal(HttpStatusCode.Redirect, prepare.StatusCode);
        Assert.Contains("installed from its own page", WebUtility.HtmlDecode(await GetAsync(admin, prepare.Headers.Location!.OriginalString)));

        var api = await admin.PostAsJsonAsync("/api/providers/emscripten/prepare", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, api.StatusCode);

        var add = await GetAsync(admin, "/Admin/Library/Add");
        Assert.DoesNotContain("Emscripten", add);                // Runs with lists engines only
    }

    [Fact]
    public async Task An_admin_can_allow_or_stop_builds_using_the_framework_and_it_is_audited()
    {
        AddEmscriptenManifest();
        Host();
        var admin = await SetUpAdminAsync();

        var form = await GetAsync(admin, EmscriptenConfigure);
        Assert.Contains("Allow Build from source", form);
        Assert.Contains("2.0 GB", form);
        Assert.True(OfferedIsTicked(form));

        await SubmitAsync(admin, EmscriptenConfigure, "/Admin/Library/Providers/Configure?id=emscripten&handler=Save", ("Id", "emscripten"));
        Assert.False(OfferedIsTicked(await GetAsync(admin, EmscriptenConfigure)));
        Assert.Contains("Turned off for builds", await GetAsync(admin, ProvidersPage));

        var change = Assert.Single(await AuditEntriesAsync(), e => e.Action == "Changed a provider's settings");
        Assert.Equal(AuditAreas.Providers, change.Area);
        Assert.Contains("Emscripten", change.Details);
        Assert.Contains("not allowed for Build from source", change.Details);
    }
}
