// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Admin-editable categories.</summary>
public sealed partial class PageTests
{
    private const string Categories = "/Admin/Library/Categories";

    private async Task<List<string>> ItemCategoriesAsync()
    {
        using var scope = _factory!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HeliosDbContext>().LibraryItems.AsNoTracking().OrderBy(i => i.Id).Select(i => i.Category).ToListAsync();
    }

    [Fact]
    public async Task A_new_host_starts_with_App_and_Game_and_only_admins_can_edit_them()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var page = await GetAsync(admin, Categories);
        Assert.Contains("value=\"App\"", page);
        Assert.Contains("value=\"Game\"", page);
        Assert.Contains("Categories<span class=\"count\">3</span>", page);

        foreach (var url in new[] { $"{Categories}?handler=Add", $"{Categories}?handler=Rename&id=1", $"{Categories}?handler=Remove&id=1", $"{Categories}?handler=Move&id=1&to=2" })
            Assert.Contains("/AccessDenied", Location(await SubmitAsync(member, "/Account/Settings", url, ("NewName", "Mine"), ("name", "Mine"))));
        Assert.Contains("/AccessDenied", Location(await member.GetAsync(Categories)));
    }

    [Fact]
    public async Task Categories_can_be_added_renamed_and_the_library_filter_follows()
    {
        var library = LibraryHost();
        var admin = await SetUpAdminAsync();
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(library, "Hollow Meridian"));
        Assert.Contains("data-f=\"Game\"", await GetAsync(admin, "/")); // the category it was added with
        Assert.DoesNotContain("data-f=\"App\"", await GetAsync(admin, "/")); // empty categories get no tab

        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, Categories, $"{Categories}?handler=Add", ("NewName", "  PS5 "))).StatusCode);
        Assert.Contains("value=\"PS5\"", await GetAsync(admin, Categories));

        var renamed = await SubmitAsync(admin, Categories, $"{Categories}?handler=Rename&id=2", ("name", "Programs"));
        Assert.Equal(HttpStatusCode.Redirect, renamed.StatusCode);
        Assert.Equal(["Programs"], await ItemCategoriesAsync()); // the app moved with its category
        var home = await GetAsync(admin, "/");
        Assert.Contains("data-f=\"Programs\"", home);
        Assert.Contains("data-sys=\"Programs\"", home);
    }

    [Fact]
    public async Task Duplicates_and_too_long_names_are_refused_and_changes_audited()
    {
        var admin = await SetUpAdminAsync();
        var dupe = await SubmitAsync(admin, Categories, $"{Categories}?handler=Add", ("NewName", "game"));
        Assert.Equal(HttpStatusCode.OK, dupe.StatusCode);
        Assert.Contains("already a category", await dupe.Content.ReadAsStringAsync());
        var tooLong = await SubmitAsync(admin, Categories, $"{Categories}?handler=Add", ("NewName", new string('x', 25)));
        Assert.Contains("at most 24", await tooLong.Content.ReadAsStringAsync());
        var clash = await SubmitAsync(admin, Categories, $"{Categories}?handler=Rename&id=2", ("name", "App"));
        Assert.Contains("already a category", await GetAsync(admin, Location(clash)));

        await SubmitAsync(admin, Categories, $"{Categories}?handler=Add", ("NewName", "Tools"));
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Added a category" && e.Details == "Tools");
    }

    [Fact]
    public async Task A_category_with_apps_cannot_be_removed_until_they_are_moved_and_the_last_one_stays()
    {
        var library = LibraryHost();
        var admin = await SetUpAdminAsync();
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(library, "Hollow Meridian")); // filed under Game (id 2)

        var refused = await SubmitAsync(admin, Categories, $"{Categories}?handler=Remove&id=2");
        Assert.Contains("Move its apps to another category first", await GetAsync(admin, Location(refused)));

        await SubmitAsync(admin, Categories, $"{Categories}?handler=Move&id=2&to=1");
        Assert.Equal(["App"], await ItemCategoriesAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, Categories, $"{Categories}?handler=Remove&id=2")).StatusCode);
        Assert.DoesNotContain("value=\"Game\"", await GetAsync(admin, Categories));

        await SubmitAsync(admin, "/Admin/Library", "/Admin/Library?handler=Remove&id=1"); // now App is empty, but it is the only one left
        var last = await SubmitAsync(admin, Categories, $"{Categories}?handler=Remove&id=1");
        Assert.Contains("needs at least one category", await GetAsync(admin, Location(last)));
    }
}
