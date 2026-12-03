// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Helios.Apps;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Opening an app (sessions, Now playing) and serving its files from the app address (sample stages S4 and S6).</summary>
public sealed partial class PageTests
{
    [GeneratedRegex("""<iframe[^>]*\sdata-src="([^"]+)""")]
    private static partial Regex FrameSource();

    /// <summary>Adds an app that carries its own build and states ownership as the admin. Returns its id.</summary>
    private async Task<int> AddBundleAppAsync(HttpClient admin, string name, string folder)
    {
        var fingerprint = BundleGate.Check(folder, null).Fingerprint!;
        var r = await SaveAppAsync(admin, ("Name", name), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"),
            ("ApproveBuild", "true"), ("Fingerprint", fingerprint));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var id = (await ItemsAsync()).Single(i => i.Name == name).Id;
        await StateAsync(admin, id);
        return id;
    }

    private static async Task<int> OpenAppAsync(HttpClient person, int appId)
    {
        var r = await SubmitAsync(person, $"/?appId={appId}", $"/?handler=Open&appId={appId}");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/Launch", Location(r));   // no session number in the address: Launch shows the person's own current session
        return int.Parse(Regex.Match(await GetAsync(person, "/"), @"sessionId=(\d+)").Groups[1].Value);
    }

    private static async Task<string> FrameUrlAsync(HttpClient person, int session)
    {
        var page = await GetAsync(person, $"/Launch?session={session}");
        return WebUtility.HtmlDecode(FrameSource().Match(page).Groups[1].Value);
    }

    [Fact]
    public async Task An_app_whose_build_changed_is_closed_on_Now_playing_and_one_tick_on_Edit_approves_it_again()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        await OpenAppAsync(admin, id);
        Assert.Contains(">End<", await GetAsync(admin, "/"));              // open: the card with End

        WriteBundle(folder, "v2");   // a new valid build: not the one that was approved

        var after = await GetAsync(admin, "/");
        Assert.DoesNotContain(">End<", after);                         // no leftover session
        Assert.Contains("was closed because it can", after);
        Assert.Contains("the app can no longer be opened", await GetAsync(admin, "/Admin/Audit"));
        Assert.DoesNotContain("data-name=\"Pixel\"", await GetAsync(admin, "/"));

        // Edit shows the new build and its fingerprint at once, with the one tick; ticking it approves exactly that build.
        var edit = await GetAsync(admin, $"/Admin/Library/Add?id={id}");
        var fingerprint = BundleGate.Check(folder, null).Fingerprint!;
        Assert.Contains(fingerprint, edit);
        Assert.Contains("I approve this build, with this fingerprint, and I have the right to host this app", edit);
        var saved = await SubmitAsync(admin, $"/Admin/Library/Add?id={id}", $"/Admin/Library/Add?handler=Save&id={id}", ("Name", "Pixel"), ("Category", "App"), ("FolderPath", folder), ("UseAppFolder", "true"), ("Operator", "true"), ("Fingerprint", fingerprint));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains("data-name=\"Pixel\"", await GetAsync(admin, "/"));
    }

    [Fact]
    public async Task Opening_an_app_records_a_session_and_frames_it_from_a_different_host_with_its_own_headers()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));

        var session = await OpenAppAsync(admin, id);
        var launch = await admin.GetAsync($"/Launch?session={session}");
        var html = await launch.Content.ReadAsStringAsync();
        var frame = WebUtility.HtmlDecode(FrameSource().Match(html).Groups[1].Value);

        Assert.StartsWith("http://127.0.0.1/t/", frame); // the portal is on localhost: apps are served from a different host
        Assert.Contains("/app/index.html", frame);
        Assert.Contains("sandbox=\"allow-scripts allow-same-origin allow-pointer-lock\"", html);
        var csp = string.Join(' ', launch.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("frame-src http://127.0.0.1;", csp);
        Assert.Equal("require-corp", launch.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
        Assert.Equal("DENY", launch.Headers.GetValues("X-Frame-Options").Single()); // no other portal page, and not this one, may be framed

        // Other portal pages don't get to frame the app address.
        var home = await admin.GetAsync("/Help");   // the Library frames the storage address of the apps it lists (their Settings panels); other pages frame nothing
        Assert.DoesNotContain("frame-src", string.Join(' ', home.Headers.GetValues("Content-Security-Policy")));

        var entry = (await AuditEntriesAsync()).Last(e => e.Action == "Opened an app");   // the statement page opens it too ("Confirm and open")
        Assert.Equal(AuditAreas.Apps, entry.Area);
        Assert.Contains("Pixel", entry.Details);
        Assert.Contains("Pixel", await GetAsync(admin, "/"));
    }

    [Fact]
    public async Task An_app_never_runs_beside_a_portal_sign_in_so_the_cookie_is_cleared_on_the_app_host()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));

        var request = new HttpRequestMessage(HttpMethod.Get, frame);
        request.Headers.Add("Cookie", "helios.session=anything");
        var response = await admin.SendAsync(request);

        var cleared = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("helios.session=;", StringComparison.Ordinal));
        Assert.Contains("expires=Thu, 01 Jan 1970", cleared);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_app_address_serves_only_the_apps_own_files_with_the_right_types_ranges_and_headers()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        File.WriteAllText(Path.Combine(folder, "saved-game.dat"), "not part of the build");
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..(frame.IndexOf("/app/", StringComparison.Ordinal))];

        var page = await admin.GetAsync(frame);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        var csp = string.Join(' ', page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("'wasm-unsafe-eval'", csp);
        Assert.Contains("frame-ancestors http://localhost", csp);
        Assert.Contains("connect-src 'self';", csp); // the manifest names no other websites
        Assert.Equal("require-corp", page.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
        Assert.Equal("same-origin", page.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.False(page.Headers.Contains("Set-Cookie"));

        var wasm = await admin.GetAsync($"{baseUrl}/app/module.wasm");
        Assert.Equal("application/wasm", wasm.Content.Headers.ContentType!.MediaType);
        var range = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/app/module.wasm") { Headers = { Range = new RangeHeaderValue(0, 3) } };
        var part = await admin.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(4, (await part.Content.ReadAsByteArrayAsync()).Length);

        foreach (var refused in new[] { "build.json", "app/../build.json", "app/%2e%2e/build.json", "saved-game.dat", "app/missing.js", "app%5Cindex.html", ".hidden",
                     "app/%252e%252e/build.json", "app/index.html.", "app/module.wasm::$DATA", "app//index.html", "app/index.html%2f..%2fbuild.json" })
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{baseUrl}/{refused}")).StatusCode);
    }

    [Fact]
    public async Task A_provider_app_is_served_from_its_folder_and_one_without_an_index_page_says_so()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var plain = Path.Combine(apps, "Hollow Meridian");
        await AddAppAsync(admin, "Hollow Meridian", plain);
        var id = (await ItemsAsync()).Single().Id;
        await StateAsync(admin, id);

        var noPage = await GetAsync(admin, $"/Launch?session={await OpenAppAsync(admin, id)}");
        Assert.Contains("no index.html", noPage);
        Assert.DoesNotContain("<iframe", noPage);

        File.WriteAllText(Path.Combine(plain, "index.html"), "<title>hello</title>");
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        Assert.EndsWith("/index.html", frame);
        Assert.Contains("hello", await GetAsync(admin, frame));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(frame.Replace("index.html", "data.bin") + "/x")).StatusCode);
    }

    [Fact]
    public async Task A_launch_token_only_works_on_the_app_address_for_an_open_session_with_a_current_statement()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        await StateAsync(member, id);
        var session = await OpenAppAsync(member, id);
        var frame = await FrameUrlAsync(member, session);

        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(frame)).StatusCode);

        // The portal's own host never serves an app, even with a good token.
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(frame.Replace("http://127.0.0.1", "http://localhost"))).StatusCode);
        // A tampered or invented token gets nothing, and the answer is the same as for a missing file.
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(frame.Replace("/t/", "/t/x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync("http://127.0.0.1/t/not-a-token/app/index.html")).StatusCode);

        // Revoking the person's statement stops the files straight away.
        var friendId = await UserIdAsync("friend");
        var statementId = (await StatementsAsync()).Single(s => s.UserId == friendId).Id;
        await SubmitAsync(admin, $"/Admin/Library/Statements?id={id}", $"/Admin/Library/Statements?id={id}&handler=Revoke&statementId={statementId}");
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(frame)).StatusCode);
    }

    [Fact]
    public async Task Ending_a_session_stops_its_files_and_is_audited()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var session = await OpenAppAsync(admin, id);
        var frame = await FrameUrlAsync(admin, session);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(frame)).StatusCode);

        var ended = await SubmitAsync(admin, "/", $"/?handler=End&sessionId={session}");
        Assert.Equal(HttpStatusCode.Redirect, ended.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(frame)).StatusCode);
        Assert.Equal("/", Location(await admin.GetAsync($"/Launch?session={session}")));
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Ended a session" && e.Details!.Contains("Pixel"));
        Assert.Contains("Pixel", await GetAsync(admin, "/")); // still in the library, now as played before
    }

    [Fact]
    public async Task Launch_has_no_session_number_to_change_it_shows_the_signed_in_persons_own_session_and_nothing_else()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var mine = await OpenAppAsync(admin, id);
        var member = await AddMemberAsync(admin);

        Assert.Contains("<iframe", await GetAsync(admin, "/Launch"));                       // the plain address opens my own session
        Assert.Contains("<iframe", await GetAsync(admin, $"/Launch?session={mine + 1}"));   // a number in the address is ignored, not used to pick a session
        Assert.Contains("<iframe", await GetAsync(admin, "/Launch?session=-5"));
        Assert.Equal("/", Location(await member.GetAsync("/Launch")));                // nobody else sees it: no session of their own
        Assert.Equal("/", Location(await member.GetAsync($"/Launch?session={mine}")));
        Assert.Contains("sessionId=" + mine, await GetAsync(admin, "/Launch"));             // End still names the session it ends, so a stale tab can't end a newer app
    }

    [Fact]
    public async Task Opening_a_second_app_closes_the_first_and_one_persons_session_is_not_anothers()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var first = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var plain = Path.Combine(apps, "Hollow Meridian");
        File.WriteAllText(Path.Combine(plain, "index.html"), "<title>hi</title>");
        await AddAppAsync(admin, "Hollow Meridian", plain);
        var second = (await ItemsAsync()).Single(i => i.Name == "Hollow Meridian").Id;
        await StateAsync(admin, second);

        var one = await OpenAppAsync(admin, first);
        var frameOne = await FrameUrlAsync(admin, one);
        var two = await OpenAppAsync(admin, second);

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(frameOne)).StatusCode);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Ended a session" && e.Details!.Contains("replaced by another app"));
        using (var scope = _factory!.Services.CreateScope())
            Assert.Equal([two], await scope.ServiceProvider.GetRequiredService<HeliosDbContext>().AppSessions.Where(s => s.EndedAt == null).Select(s => s.Id).ToListAsync());

        var member = await AddMemberAsync(admin);
        Assert.DoesNotContain(">End<", await GetAsync(member, "/"));   // the app is in their library too, but it is not open for them
        Assert.Equal("/", Location(await member.GetAsync($"/Launch?session={two}"))); // not theirs
        await SubmitAsync(member, "/", $"/?handler=End&sessionId={two}");
        using var check = _factory!.Services.CreateScope();
        Assert.Null((await check.ServiceProvider.GetRequiredService<HeliosDbContext>().AppSessions.SingleAsync(s => s.Id == two)).EndedAt);
    }

    [Fact]
    public async Task An_app_whose_build_changed_after_approval_cannot_be_opened()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var session = await OpenAppAsync(admin, id);

        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<title>swapped</title>");

        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}"));
        Assert.Contains("isn't the approved one", page);
        Assert.DoesNotContain("<iframe", page);
    }

    [Fact]
    public async Task A_build_that_was_opened_and_remembered_as_checked_is_checked_in_full_again_when_a_file_is_rewritten_even_to_the_same_size()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var session = await OpenAppAsync(admin, id);
        Assert.Contains("<iframe", await GetAsync(admin, $"/Launch?session={session}"));   // opens, and the check is now remembered
        Assert.Contains("<iframe", await GetAsync(admin, $"/Launch?session={session}"));   // opens again without reading every file

        var page = Path.Combine(folder, "app", "index.html");
        var original = File.ReadAllText(page);
        File.WriteAllText(page, original.Replace("v1", "v2")); // different content, same length
        Assert.NotEqual(original, File.ReadAllText(page));
        Assert.Equal(original.Length, File.ReadAllText(page).Length);

        var refused = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}"));
        Assert.Contains("isn't the approved one", refused);
        Assert.DoesNotContain("<iframe", refused);
    }
}

