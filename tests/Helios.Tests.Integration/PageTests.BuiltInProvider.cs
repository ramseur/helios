// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>WebAssembly is the built-in provider: it needs no download, an admin can hide it from the Runs with list, and every change is audited.</summary>
public sealed partial class PageTests
{
    private const string ProvidersPage = "/Admin/Library/Providers";
    private const string ConfigurePage = "/Admin/Library/Providers/Configure?id=wasm";

    /// <summary>Whether the Offered checkbox is ticked, whatever order the page writes its attributes in.</summary>
    private static bool OfferedIsTicked(string html)
    {
        var box = System.Text.RegularExpressions.Regex.Match(html, "<input[^>]*type=\"checkbox\"[^>]*>");
        Assert.True(box.Success, "The page has no checkbox.");
        return box.Value.Contains("checked", StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_providers_page_lists_WebAssembly_as_built_in_with_nothing_to_download()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var page = await GetAsync(admin, ProvidersPage);

        // the card for WebAssembly itself (this test host also has a fake downloadable provider, which has its own card)
        var start = page.IndexOf("WebAssembly <span", StringComparison.Ordinal);
        Assert.True(start >= 0, "There is no WebAssembly card.");
        var card = page[start..page.IndexOf("</article>", start, StringComparison.Ordinal)];

        Assert.Contains("Built in", card);
        Assert.Contains("nothing to download", card);
        Assert.Contains("Configure", card);
        Assert.DoesNotContain("Not installed", card);   // it is part of Helios, not an install
        Assert.DoesNotContain("Install", card);
        Assert.DoesNotContain("Download latest", card);
        Assert.DoesNotContain("No emulators are configured", page); // the old empty-state wording is gone
    }

    [Fact]
    public async Task The_providers_tab_counts_the_built_in_provider_besides_the_downloadable_ones()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var page = await GetAsync(admin, ProvidersPage);

        Assert.Matches(@"Providers<span class=""count"">2</span>", page); // WebAssembly plus this test host's one fake provider
    }

    [Fact]
    public async Task A_new_host_offers_WebAssembly_and_an_admin_can_hide_it_again_and_every_change_is_audited()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var form = await GetAsync(admin, ConfigurePage);
        Assert.True(OfferedIsTicked(form), "WebAssembly is offered by default");

        var hidden = await SubmitAsync(admin, ConfigurePage, ConfigurePage.Replace("?id=wasm", "?id=wasm&handler=Save"), ("Id", "wasm"));
        Assert.Equal(HttpStatusCode.Redirect, hidden.StatusCode); // no Offered field posted: unticked

        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
            Assert.Equal("false", await db.HostSettings.Where(h => h.Key == "provider:wasm:offered").Select(h => h.Value).SingleAsync());
        }

        Assert.False(OfferedIsTicked(await GetAsync(admin, ConfigurePage)));
        Assert.Contains("Hidden", await GetAsync(admin, ProvidersPage));

        var shown = await SubmitAsync(admin, ConfigurePage, "/Admin/Library/Providers/Configure?id=wasm&handler=Save", ("Id", "wasm"), ("Offered", "true"));
        Assert.Equal(HttpStatusCode.Redirect, shown.StatusCode);
        Assert.True(OfferedIsTicked(await GetAsync(admin, ConfigurePage)));

        var entries = await AuditEntriesAsync();
        var changes = entries.Where(e => e.Action == "Changed a provider's settings").ToList();
        Assert.Equal(2, changes.Count);
        Assert.All(changes, e => Assert.Equal(AuditAreas.Providers, e.Area)); // renamed to Providers with the audit migration
        Assert.Contains(changes, e => e.Details!.Contains("WebAssembly") && e.Details.Contains("hidden"));
        Assert.Contains(changes, e => e.Details!.Contains("WebAssembly") && e.Details.Contains("offered"));
    }

    [Fact]
    public async Task Saving_without_a_change_is_not_audited_and_an_unknown_provider_is_not_found()
    {
        Host();
        var admin = await SetUpAdminAsync();

        await SubmitAsync(admin, ConfigurePage, "/Admin/Library/Providers/Configure?id=wasm&handler=Save", ("Id", "wasm"), ("Offered", "true")); // already offered
        Assert.DoesNotContain(await AuditEntriesAsync(), e => e.Action == "Changed a provider's settings");

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/Admin/Library/Providers/Configure?id=nope")).StatusCode);
    }

    [Fact]
    public async Task Members_and_visitors_cannot_configure_a_provider()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync(ConfigurePage)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await Browser().GetAsync(ConfigurePage)).StatusCode);

        var forged = await member.PostAsync("/Admin/Library/Providers/Configure?id=wasm&handler=Save",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["Id"] = "wasm" }));
        Assert.NotEqual(HttpStatusCode.OK, forged.StatusCode);

        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        Assert.False(await db.HostSettings.AnyAsync(h => h.Key == "provider:wasm:offered")); // nothing was saved
    }
}
