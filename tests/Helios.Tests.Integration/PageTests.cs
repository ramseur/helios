// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Domain;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>The Razor Pages, driven like a browser: forms carry their anti-forgery token and redirects are followed by hand.</summary>
public sealed partial class PageTests : IDisposable
{
    private const string AdminPassword = "admin-test-password-1";
    private const string StarterPassword = "friend-starter-pass-1";
    private const string OwnPassword = "friend-chosen-pass-22";
    private static readonly DateTimeOffset Day1 = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("helios-pages-").FullName;
    private readonly FakeReleaseSource _releases = new();
    private readonly FakeDownloader _downloads = new();
    private readonly List<IDisposable> _disposables = [];
    private WebApplicationFactory<Program>? _factory;

    /// <summary>This computer's public addresses as the host sees them: none unless a test says so (the real lookup would depend on the machine).</summary>
    private sealed class FakePublicAddresses : Helios.Host.Network.IPublicAddresses
    {
        public IPAddress? V6 { get; set; }
        public IPAddress? Ipv6() => V6;
        public IPAddress? LanIpv4() => IPAddress.Parse("192.168.1.20");
    }

    private readonly FakePublicAddresses _publicAddresses = new();

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private WebApplicationFactory<Program> Host(string digestMode = "github-api", Action<IServiceCollection>? configure = null, string defaultAppPorts = "none")
    {
        var manifests = Path.Combine(_dir, "manifests", "fakeprov");
        Directory.CreateDirectory(manifests);
        File.WriteAllText(Path.Combine(manifests, "manifest.json"), $$"""
        {
          "id": "fakeprov", "displayName": "Fake provider", "contractVersion": 1,
          "platforms": ["{{Platform}}"], "systems": ["test"], "license": "MIT",
          "source": { "type": "github-release", "repo": "test/repo", "assetPattern": "test-*-{platform}.zip", "integrity": { "digest": "{{digestMode}}" } }
        }
        """);

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "data", "helios.db"));
            b.UseSetting("Helios:ProvidersPath", Path.Combine(_dir, "manifests"));
            b.UseSetting("Helios:DefaultAppPorts", defaultAppPorts); // most tests are about one shared app address, so the default range is off unless a test asks
            if (_staticAssetsAsBuilt) { b.UseSetting("ReloadStaticAssetsAtRuntime", "false"); b.UseSetting("EnableStaticAssetsDevelopmentCaching", "false"); }
            if (_samplesRoot is not null) b.UseSetting("Helios:SamplesPath", _samplesRoot);
            if (_catalogPath is not null) b.UseSetting("Helios:CatalogPath", _catalogPath);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IReleaseSource>();
                s.RemoveAll<IAssetDownloader>();
                s.AddSingleton<IReleaseSource>(_releases);
                s.AddSingleton<IAssetDownloader>(_downloads);
                s.RemoveAll<Helios.Host.Network.IPublicAddresses>();
                s.AddSingleton<Helios.Host.Network.IPublicAddresses>(_publicAddresses);
                configure?.Invoke(s);
            });
        });
        _disposables.Add(_factory);
        return _factory;
    }

    /// <summary>A browser: keeps cookies, doesn't follow redirects so tests can see where each step goes.</summary>
    private HttpClient Browser()
    {
        var client = (_factory ?? Host()).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _disposables.Add(client);
        return client;
    }

    [GeneratedRegex("""<input[^>]*name="__RequestVerificationToken"[^>]*value="([^"]+)""")]
    private static partial Regex TokenPattern();

    private static async Task<string> GetAsync(HttpClient browser, string url, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await browser.GetAsync(url);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>Opens a page to pick up its anti-forgery token, then submits a form to <paramref name="postUrl"/>.</summary>
    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient browser, string tokenPage, string postUrl, params (string Name, string Value)[] fields)
    {
        var html = await GetAsync(browser, tokenPage);
        var token = TokenPattern().Match(html).Groups[1].Value;
        Assert.NotEmpty(token);

        var form = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)).ToList();
        form.Add(new("__RequestVerificationToken", System.Net.WebUtility.HtmlDecode(token)));
        return await browser.PostAsync(postUrl, new FormUrlEncodedContent(form));
    }

    private static string Location(HttpResponseMessage response) => response.Headers.Location?.OriginalString ?? "";

    private async Task<HttpClient> SetUpAdminAsync()
    {
        var admin = Browser();
        var response = await SubmitAsync(admin, "/Setup", "/Setup",
            ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword), ("Input.AcceptTerms", "true"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return admin;
    }

    private static async Task<HttpResponseMessage> LoginAsync(HttpClient browser, string user, string password, string? returnUrl = null) =>
        await SubmitAsync(browser, "/Login", "/Login",
            ("Input.UserName", user), ("Input.Password", password), ("ReturnUrl", returnUrl ?? ""));

    private async Task<HttpClient> AddFriendAsync(HttpClient admin, string name = "friend")
    {
        var added = await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", name), ("Input.Password", StarterPassword));
        Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
        var friend = Browser();
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(friend, name, StarterPassword)).StatusCode);
        return friend;
    }

    private async Task<HttpClient> AddMemberAsync(HttpClient admin)
    {
        var friend = await AddFriendAsync(admin);
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(friend, "/Account/Terms", "/Account/Terms", ("Accept", "true"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(friend, "/Account/Password", "/Account/Password",
            ("Input.NewPassword", OwnPassword), ("Input.ConfirmPassword", OwnPassword))).StatusCode);
        return friend;
    }

    [Fact]
    public async Task Visitors_are_sent_to_setup_on_a_new_host_and_can_read_the_legal_notice()
    {
        var visitor = Browser();

        var home = await visitor.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Contains("/Login", Location(home));

        var login = await visitor.GetAsync("/Login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/Setup", Location(login));

        Assert.Contains("Create host", await GetAsync(visitor, "/Setup"));
        var legal = await GetAsync(visitor, "/Legal");
        Assert.Contains("Please read this before using Helios.", legal); // text from the real LEGAL.md, not the missing-file fallback
        Assert.Contains("<h2", legal); // Markdown headings are rendered as headings
        Assert.DoesNotContain("missing from this installation", legal);
    }

    [Fact]
    public async Task Setup_asks_for_the_password_twice_and_refuses_two_that_differ_without_creating_anything()
    {
        var browser = Browser();
        Assert.Contains("Password again", await GetAsync(browser, "/Setup"));

        var mismatch = await SubmitAsync(browser, "/Setup", "/Setup",
            ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword + "x"), ("Input.AcceptTerms", "true"));
        Assert.Equal(HttpStatusCode.OK, mismatch.StatusCode);
        var page = await mismatch.Content.ReadAsStringAsync();
        Assert.Contains("The two passwords don&#x27;t match", page);
        Assert.DoesNotContain(AdminPassword, page);                              // neither password is sent back
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/")).StatusCode); // still no account

        var missing = await SubmitAsync(browser, "/Setup", "/Setup", ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.AcceptTerms", "true"));
        Assert.Contains("The two passwords don&#x27;t match", await missing.Content.ReadAsStringAsync()); // leaving the second box empty is a mismatch too
    }

    [Fact]
    public async Task Setup_needs_the_terms_accepted_then_signs_the_admin_in_and_closes_itself()
    {
        var browser = Browser();

        var refused = await SubmitAsync(browser, "/Setup", "/Setup", ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("You must accept the Legal Notice", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/")).StatusCode); // still no account

        var created = await SubmitAsync(browser, "/Setup", "/Setup",
            ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword), ("Input.AcceptTerms", "true"));
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        Assert.Equal("/", Location(created));

        Assert.Contains("Your library", await GetAsync(browser, "/")); // signed in straight away
        var again = await browser.GetAsync("/Setup");
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/Login", Location(again));
    }

    [Fact]
    public async Task Sign_in_rejects_a_wrong_password_and_accepts_the_right_one()
    {
        await SetUpAdminAsync();
        var browser = Browser();

        var wrong = await LoginAsync(browser, "admin", "not-the-password-123");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("Invalid user name or password.", await wrong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/")).StatusCode);

        var right = await LoginAsync(browser, "admin", AdminPassword);
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Sign_in_only_returns_to_pages_on_this_site()
    {
        await SetUpAdminAsync();

        var external = await LoginAsync(Browser(), "admin", AdminPassword, "https://evil.example/steal");
        Assert.Equal("/", Location(external));

        var local = await LoginAsync(Browser(), "admin", AdminPassword, "/Account/Settings");
        Assert.Equal("/Account/Settings", Location(local));
    }

    [Fact]
    public async Task A_new_user_is_walked_through_terms_and_a_new_password_before_reaching_the_app()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddFriendAsync(admin);

        var first = await friend.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/Account/Terms", Location(first));
        Assert.Contains("One quick thing", await GetAsync(friend, "/Account/Terms"));

        var refused = await SubmitAsync(friend, "/Account/Terms", "/Account/Terms");
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("You must accept the Legal Notice", await refused.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(friend, "/Account/Terms", "/Account/Terms", ("Accept", "true"))).StatusCode);
        var second = await friend.GetAsync("/");
        Assert.Equal("/Account/Password", Location(second));

        var passwordPage = await GetAsync(friend, "/Account/Password");
        Assert.DoesNotContain("Current password", passwordPage); // a starter password was just used to sign in, so it is not asked again
        Assert.DoesNotContain("CurrentPassword", passwordPage); // signed in already: only the new password, twice
        Assert.DoesNotContain("Starter password</label>", passwordPage);
        Assert.DoesNotContain("starter password your admin gave you", passwordPage); // no extra explanation
        Assert.Contains("New password again", passwordPage);
        var mismatch = await SubmitAsync(friend, "/Account/Password", "/Account/Password",
            ("Input.NewPassword", OwnPassword), ("Input.ConfirmPassword", "something-else-entirely"));
        Assert.Equal(HttpStatusCode.OK, mismatch.StatusCode);
        Assert.Contains("don&#x27;t match", await mismatch.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(friend, "/Account/Password", "/Account/Password",
            ("Input.NewPassword", OwnPassword), ("Input.ConfirmPassword", OwnPassword))).StatusCode);
        Assert.Contains("Your library", await GetAsync(friend, "/"));
    }

    [Fact]
    public async Task The_change_password_page_asks_for_the_current_password_once_the_starter_one_is_replaced()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.Contains("Current password", await GetAsync(member, "/Account/Password"));
        var wrong = await SubmitAsync(member, "/Account/Password", "/Account/Password",
            ("Input.CurrentPassword", "not-the-current-password"), ("Input.NewPassword", "a-newer-password-8842"), ("Input.ConfirmPassword", "a-newer-password-8842"));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("isn&#x27;t your current password", await wrong.Content.ReadAsStringAsync());

        var right = await SubmitAsync(member, "/Account/Password", "/Account/Password",
            ("Input.CurrentPassword", OwnPassword), ("Input.NewPassword", "a-newer-password-8842"), ("Input.ConfirmPassword", "a-newer-password-8842"));
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
    }

    [Fact]
    public async Task Only_admins_see_the_users_link_or_can_open_the_users_page()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.Contains("href=\"/Admin/Users\"", await GetAsync(admin, "/"));
        Assert.DoesNotContain("href=\"/Admin/Users\"", await GetAsync(member, "/"));

        var denied = await member.GetAsync("/Admin/Users");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/AccessDenied", Location(denied));
        Assert.Contains("friend", await GetAsync(admin, "/Admin/Users"));
    }

    [Fact]
    public async Task Admin_adds_and_removes_users_from_the_page()
    {
        var admin = await SetUpAdminAsync();

        var weak = await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", "sam"), ("Input.Password", "short"));
        Assert.Equal(HttpStatusCode.OK, weak.StatusCode);
        Assert.Contains("Use 12-128 characters.", await weak.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", "sam"), ("Input.Password", StarterPassword))).StatusCode);
        var list = await GetAsync(admin, "/Admin/Users");
        Assert.Contains("Added sam", list);
        Assert.Contains("Starter password", list);

        var id = Regex.Match(list, @"data-remove=""(\d+)"" data-name=""sam""").Groups[1].Value;
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Remove", ("id", id))).StatusCode);
        Assert.DoesNotContain("data-name=\"sam\"", await GetAsync(admin, "/Admin/Users"));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Browser(), "sam", StarterPassword)).StatusCode); // page again: wrong credentials
    }

    [Fact]
    public async Task Forms_without_the_anti_forgery_token_are_rejected()
    {
        var admin = await SetUpAdminAsync();

        var forged = await admin.PostAsync("/Admin/Users?handler=Add", new FormUrlEncodedContent(
            [new("Input.UserName", "mallory"), new("Input.Password", StarterPassword)]));

        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.DoesNotContain("mallory", await GetAsync(admin, "/Admin/Users"));
    }

    [Fact]
    public async Task Signing_out_ends_the_session()
    {
        var admin = await SetUpAdminAsync();

        var logout = await SubmitAsync(admin, "/", "/Account/Logout");
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/Login", Location(logout));

        var home = await admin.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Contains("/Login", Location(home));
    }

    [Fact]
    public async Task The_json_api_still_answers_with_status_codes_instead_of_redirects()
    {
        await SetUpAdminAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Browser().GetAsync("/api/health")).StatusCode);
    }

    [Fact]
    public async Task Admin_installs_a_verified_provider_through_the_confirm_page()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await SetUpAdminAsync();
        Assert.Contains("Fake provider", await GetAsync(admin, "/Admin/Library/Providers"));

        var prepared = await SubmitAsync(admin, "/Admin/Library/Providers", "/Admin/Library/Providers/Install?handler=Prepare&id=fakeprov");
        Assert.Equal(HttpStatusCode.Redirect, prepared.StatusCode);
        Assert.Contains("/Admin/Library/Providers/Install?preparedId=", Location(prepared));

        var confirm = await GetAsync(admin, Location(prepared));
        Assert.Contains("Matches the publisher's checksum", confirm.Replace("&#x27;", "'"));
        Assert.Contains("github.com/test/repo", confirm); // the exact project it came from is shown
        Assert.DoesNotContain("exclusion", confirm);
        var preparedId = Regex.Match(Location(prepared), "preparedId=([0-9a-f]+)").Groups[1].Value;

        var commit = await SubmitAsync(admin, Location(prepared), "/Admin/Library/Providers/Install?handler=Commit", ("PreparedId", preparedId));
        Assert.Equal(HttpStatusCode.Redirect, commit.StatusCode);
        Assert.Equal("/Admin/Library/Providers", Location(commit));

        var page = await GetAsync(admin, "/Admin/Library/Providers");
        Assert.Contains("Installed fakeprov v1", page);
        Assert.Contains("Current", page);
        Assert.Contains("Checksum verified", page);
    }

    [Fact]
    public async Task An_unverified_provider_cannot_be_installed_without_ticking_the_approval_box()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"), publisherDigest: false);
        Host(digestMode: "none");
        var admin = await SetUpAdminAsync();

        var prepared = await SubmitAsync(admin, "/Admin/Library/Providers", "/Admin/Library/Providers/Install?handler=Prepare&id=fakeprov");
        var confirmUrl = Location(prepared);
        var preparedId = Regex.Match(confirmUrl, "preparedId=([0-9a-f]+)").Groups[1].Value;
        Assert.Contains("The publisher offers no checksum", await GetAsync(admin, confirmUrl));

        var refused = await SubmitAsync(admin, confirmUrl, "/Admin/Library/Providers/Install?handler=Commit", ("PreparedId", preparedId));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("Tick the box to approve this exact file", await refused.Content.ReadAsStringAsync());

        var approved = await SubmitAsync(admin, confirmUrl, "/Admin/Library/Providers/Install?handler=Commit", ("PreparedId", preparedId), ("Approve", "true"));
        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        Assert.Contains("approved by an admin", await GetAsync(admin, "/Admin/Library/Providers"));
    }

    [Fact]
    public async Task Cancelling_discards_the_waiting_download()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await SetUpAdminAsync();
        var prepared = await SubmitAsync(admin, "/Admin/Library/Providers", "/Admin/Library/Providers/Install?handler=Prepare&id=fakeprov");
        var confirmUrl = Location(prepared);
        var preparedId = Regex.Match(confirmUrl, "preparedId=([0-9a-f]+)").Groups[1].Value;

        var cancel = await SubmitAsync(admin, confirmUrl, "/Admin/Library/Providers/Install?handler=Cancel", ("PreparedId", preparedId));
        Assert.Equal(HttpStatusCode.Redirect, cancel.StatusCode);
        Assert.Contains("discarded", await GetAsync(admin, "/Admin/Library/Providers"));

        var gone = await admin.GetAsync(confirmUrl);
        Assert.Equal(HttpStatusCode.Redirect, gone.StatusCode); // nothing left to confirm
    }

    [Fact]
    public async Task Members_have_no_provider_pages_and_cannot_install_providers()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync("/Providers")).StatusCode);
        Assert.DoesNotContain("Providers", await GetAsync(member, "/"));

        var attempt = await SubmitAsync(member, "/Account/Settings", "/Admin/Library/Providers/Install?handler=Prepare&id=fakeprov");
        Assert.Equal(HttpStatusCode.Redirect, attempt.StatusCode);
        Assert.Contains("/AccessDenied", Location(attempt));
        Assert.DoesNotContain("Installed fakeprov", await GetAsync(admin, "/Admin/Library/Providers"));
    }

    // ---- Admin area, user menu, and My settings ----

    /// <summary>Every page under /Admin, found from the app's own routes so a page added later is covered automatically.</summary>
    private IReadOnlyList<string> AdminPaths()
    {
        var found = (_factory ?? Host()).Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<PageActionDescriptor>() is not null)
            .Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/'))
            .Where(path => path == "/Admin" || path.StartsWith("/Admin/", StringComparison.Ordinal))
            .Distinct()
            .ToList();
        Assert.True(found.Count >= 3, "expected to find the admin pages in the route table");
        return found;
    }

    [Fact]
    public async Task Every_page_under_Admin_turns_members_and_visitors_away_but_opens_for_admins()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var visitor = Browser();

        foreach (var path in AdminPaths())
        {
            var asMember = await member.GetAsync(path);
            Assert.True(asMember.StatusCode == HttpStatusCode.Redirect && Location(asMember).Contains("/AccessDenied"),
                $"{path} should send a member to access-denied, got {(int)asMember.StatusCode} {Location(asMember)}");

            var asVisitor = await visitor.GetAsync(path);
            Assert.True(asVisitor.StatusCode == HttpStatusCode.Redirect && Location(asVisitor).Contains("/Login"),
                $"{path} should send a visitor to sign-in, got {(int)asVisitor.StatusCode} {Location(asVisitor)}");

            var asAdmin = await admin.GetAsync(path);
            Assert.True(!Location(asAdmin).Contains("/AccessDenied") && !Location(asAdmin).Contains("/Login"),
                $"{path} should be open to an admin, got {(int)asAdmin.StatusCode} {Location(asAdmin)}");
        }
    }

    [Fact]
    public async Task The_admin_section_appears_in_the_sidebar_only_for_admins()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        var adminPage = await GetAsync(admin, "/");
        Assert.Contains("class=\"nav-label\"", adminPage);
        Assert.Contains("href=\"/Admin\"", adminPage);
        Assert.Contains("href=\"/Admin/Users\"", adminPage);
        Assert.Contains("href=\"/Admin/Library\"", adminPage);
        Assert.Contains("Manage Library", adminPage); // the admin hub
        Assert.Contains("Audit log", adminPage);

        var memberPage = await GetAsync(member, "/");
        Assert.DoesNotContain("class=\"nav-label\"", memberPage);
        Assert.DoesNotContain("href=\"/Admin", memberPage);
        Assert.DoesNotContain("Manage Library", memberPage);
    }

    [Fact]
    public async Task The_user_menu_gives_everyone_settings_change_password_and_sign_out()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        foreach (var (browser, role) in new[] { (admin, "Admin"), (member, "Member") })
        {
            var page = await GetAsync(browser, "/");
            Assert.Contains("class=\"usermenu\"", page);
            Assert.Contains("href=\"/Account/Settings\"", page);
            Assert.Contains("href=\"/Account/Password\"", page);
            Assert.Contains("action=\"/Account/Logout\"", page);
            Assert.Contains($"<small>{role}</small>", page);
        }
    }

    [Fact]
    public async Task Providers_are_managed_by_admins_only()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        var providersTab = await GetAsync(admin, "/Admin/Library/Providers");
        Assert.Contains("Install latest", providersTab);
        Assert.Contains("class=\"subtabs\"", providersTab); // the Providers screen keeps the Manage Library tabs
        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync("/Admin/Library/Providers")).StatusCode);
    }

    [Fact]
    public async Task The_admin_overview_shows_real_facts_about_this_host()
    {
        var admin = await SetUpAdminAsync();
        await AddFriendAsync(admin); // added but hasn't accepted the Legal Notice

        var page = await GetAsync(admin, "/Admin");

        Assert.Contains("<b>2</b>", page); // two users
        Assert.Contains("1 haven&#x27;t accepted the Legal Notice yet", page);
        Assert.Contains("1.0.0", page);
        Assert.Contains(ProviderManifestLoader.CurrentPlatform(), page);
        Assert.Contains(LegalNotice.CurrentVersion, page);
        Assert.Contains(WebUtility.HtmlEncode(Path.Combine(_dir, "data")), page);
    }

    [Fact]
    public async Task My_settings_shows_each_persons_own_account_facts()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        var asMember = await GetAsync(member, "/Account/Settings");
        Assert.Contains("<dd>friend</dd>", asMember);
        Assert.Contains("<dd>Member</dd>", asMember);
        Assert.Contains($"Accepted version {LegalNotice.CurrentVersion}", asMember);
        Assert.Contains("Match my device", asMember);

        var asAdmin = await GetAsync(admin, "/Account/Settings");
        Assert.Contains("<dd>admin</dd>", asAdmin);
        Assert.Contains("<dd>Admin</dd>", asAdmin);
    }

    [Fact]
    public async Task The_old_admin_addresses_are_gone_with_no_redirects()
    {
        var admin = await SetUpAdminAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/Users")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/Providers/Install")).StatusCode);
    }
}
