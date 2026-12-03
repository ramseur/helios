// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>Check for updates, pin a version, and remove old versions.</summary>
public sealed partial class PageTests
{
    private const string Providers = "/Admin/Library/Providers";

    private async Task InstallThroughPagesAsync(HttpClient admin)
    {
        var prepared = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Prepare&id=fakeprov");
        Assert.Equal(HttpStatusCode.Redirect, prepared.StatusCode);
        var id = Regex.Match(Location(prepared), "preparedId=([0-9a-f]+)").Groups[1].Value;
        var commit = await SubmitAsync(admin, Location(prepared), $"{Providers}/Install?handler=Commit", ("PreparedId", id));
        Assert.Equal(HttpStatusCode.Redirect, commit.StatusCode);
    }

    private async Task<List<InstalledProviderVersion>> RecordsAsync()
    {
        using var scope = _factory!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HeliosDbContext>().InstalledProviders.AsNoTracking().ToListAsync();
    }

    private async Task<HttpClient> AdminWithTwoVersionsAsync()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await SetUpAdminAsync();
        await InstallThroughPagesAsync(admin);
        AddRelease(_releases, _downloads, "v2", Day1.AddDays(1), FakeProviderZip("v2"));
        await InstallThroughPagesAsync(admin);
        return admin;
    }

    [Fact]
    public async Task Check_for_updates_tells_the_admin_about_a_newer_version_and_installs_nothing()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await SetUpAdminAsync();
        await InstallThroughPagesAsync(admin);
        Assert.DoesNotContain("Up to date", await GetAsync(admin, Providers)); // nothing is checked until the button is pressed

        await SubmitAsync(admin, Providers, $"{Providers}?handler=Check");
        var current = await GetAsync(admin, Providers);
        Assert.Contains("Up to date", current);
        Assert.DoesNotContain("Newer version available", current);

        AddRelease(_releases, _downloads, "v2", Day1.AddDays(1), FakeProviderZip("v2"));
        await SubmitAsync(admin, Providers, $"{Providers}?handler=Check");
        var newer = await GetAsync(admin, Providers);
        Assert.Contains("Newer version available", newer);
        Assert.Contains("<code>v2</code>", newer);
        Assert.Single(await RecordsAsync()); // it only told us; nothing was downloaded or installed
    }

    [Fact]
    public async Task A_pinned_version_stays_current_and_blocks_newer_installs_until_unpinned()
    {
        var admin = await AdminWithTwoVersionsAsync();
        var v2 = (await RecordsAsync()).Single(r => r.Version == "v2");
        Assert.True(v2.IsCurrent);

        var pin = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Pin&id=fakeprov&version=v2&pinned=true");
        Assert.Equal(HttpStatusCode.Redirect, pin.StatusCode);
        var pinnedPage = await GetAsync(admin, Providers);
        Assert.Contains(">Pinned<", pinnedPage);
        Assert.Contains("Pinned: unpin first", pinnedPage);

        // Neither a newer install nor switching back is allowed while pinned.
        AddRelease(_releases, _downloads, "v3", Day1.AddDays(2), FakeProviderZip("v3"));
        var install = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Prepare&id=fakeprov");
        Assert.Contains("is pinned to v2", await GetAsync(admin, Location(install)));
        var back = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Current&id=fakeprov&version=v1");
        Assert.Contains("is pinned to v2", await GetAsync(admin, Location(back)));
        Assert.True((await RecordsAsync()).Single(r => r.Version == "v2").IsCurrent);

        // A pinned version can't be removed either, and unpinning frees everything again.
        await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Pin&id=fakeprov&version=v2&pinned=false");
        Assert.DoesNotContain(">Pinned<", await GetAsync(admin, Providers));
        var again = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Prepare&id=fakeprov");
        Assert.Contains("/Install?preparedId=", Location(again));
    }

    [Fact]
    public async Task Only_the_current_version_can_be_pinned()
    {
        var admin = await AdminWithTwoVersionsAsync();
        var pin = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Pin&id=fakeprov&version=v1&pinned=true");
        Assert.Contains("Only the current version can be pinned", await GetAsync(admin, Location(pin)));
        Assert.DoesNotContain(await RecordsAsync(), r => r.IsPinned);
    }

    [Fact]
    public async Task An_old_version_can_be_removed_with_its_files_but_not_the_current_or_pinned_one()
    {
        var admin = await AdminWithTwoVersionsAsync();
        var records = await RecordsAsync();
        var old = records.Single(r => r.Version == "v1");
        var current = records.Single(r => r.Version == "v2");
        Assert.True(Directory.Exists(old.InstallPath));

        var refused = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Remove&id=fakeprov&version=v2");
        Assert.Contains("That is the current version", await GetAsync(admin, Location(refused)));
        Assert.True(Directory.Exists(current.InstallPath));

        var removed = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Remove&id=fakeprov&version=v1");
        Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        Assert.Contains("Removed fakeprov v1", await GetAsync(admin, Location(removed)));
        Assert.False(Directory.Exists(old.InstallPath));
        Assert.Equal(["v2"], (await RecordsAsync()).Select(r => r.Version).ToArray());
        Assert.True(Directory.Exists(current.InstallPath)); // the version in use is untouched
    }

    [Fact]
    public async Task Removing_never_deletes_a_folder_outside_the_providers_folder()
    {
        var admin = await AdminWithTwoVersionsAsync();
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "not-helios-files")).FullName;
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "x");
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
            var old = await db.InstalledProviders.SingleAsync(r => r.Version == "v1");
            old.InstallPath = outside; // as if a record had been tampered with
            await db.SaveChangesAsync();
        }

        var attempt = await SubmitAsync(admin, Providers, $"{Providers}/Install?handler=Remove&id=fakeprov&version=v1");
        Assert.Contains("outside Helios", await GetAsync(admin, Location(attempt)));
        Assert.True(File.Exists(Path.Combine(outside, "precious.txt")));
        Assert.Equal(2, (await RecordsAsync()).Count);
    }

    [Fact]
    public async Task Members_cannot_check_for_updates_pin_or_remove()
    {
        var admin = await AdminWithTwoVersionsAsync();
        var member = await AddMemberAsync(admin);

        foreach (var url in new[]
                 {
                     $"{Providers}?handler=Check",
                     $"{Providers}/Install?handler=Pin&id=fakeprov&version=v2&pinned=true",
                     $"{Providers}/Install?handler=Remove&id=fakeprov&version=v1",
                 })
        {
            var attempt = await SubmitAsync(member, "/Account/Settings", url);
            Assert.Contains("/AccessDenied", Location(attempt));
        }

        Assert.Equal(2, (await RecordsAsync()).Count);
        Assert.DoesNotContain(await RecordsAsync(), r => r.IsPinned);
    }
}
