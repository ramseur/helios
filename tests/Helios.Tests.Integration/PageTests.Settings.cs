// SPDX-License-Identifier: BUSL-1.1
using System.Net;

namespace Helios.Tests.Integration;

/// <summary>My settings: the look preference and the privacy statement.</summary>
public sealed partial class PageTests
{
    [Fact]
    public async Task A_person_can_choose_light_or_dark_and_it_applies_to_every_page_and_only_to_them()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin);
        Assert.DoesNotContain("<html lang=\"en\" data-theme", await GetAsync(admin, "/"));

        var saved = await SubmitAsync(admin, "/Account/Settings", "/Account/Settings?handler=Theme", ("theme", "light"));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains("<html lang=\"en\" data-theme=\"light\">", await GetAsync(admin, "/"));
        Assert.Contains("<option value=\"light\" selected", await GetAsync(admin, "/Account/Settings"));
        Assert.DoesNotContain("<html lang=\"en\" data-theme", await GetAsync(friend, "/")); // someone else's choice is theirs alone

        await SubmitAsync(admin, "/Account/Settings", "/Account/Settings?handler=Theme", ("theme", ""));
        Assert.DoesNotContain("<html lang=\"en\" data-theme", await GetAsync(admin, "/"));
    }

    [Fact]
    public async Task An_unknown_look_is_refused_and_changes_nothing()
    {
        var admin = await SetUpAdminAsync();
        await SubmitAsync(admin, "/Account/Settings", "/Account/Settings?handler=Theme", ("theme", "dark"));
        var bad = await SubmitAsync(admin, "/Account/Settings", "/Account/Settings?handler=Theme", ("theme", "\"><script>x</script>"));
        Assert.Contains("Choose one of the listed looks", await GetAsync(admin, Location(bad)));
        Assert.Contains("data-theme=\"dark\"", await GetAsync(admin, "/"));
    }

    [Fact]
    public async Task My_settings_states_the_privacy_promises_to_everyone()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var page = await GetAsync(member, "/Account/Settings");
        Assert.Contains("never uploads your apps, games, firmware, or saves", page);
        Assert.Contains("no telemetry and no analytics", page);
        Assert.Contains("api.github.com", page);
    }
}
