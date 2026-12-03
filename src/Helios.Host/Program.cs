// SPDX-License-Identifier: BUSL-1.1
using System.Threading.RateLimiting;
using Helios.Data;
using Helios.Domain;
using Helios.Host;
using Helios.Host.Auth;
using Helios.Host.Library;
using Helios.Providers;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

// "--recover" is a switch, not a setting: the configuration reader would take the next argument as its value, so it is taken out first.
var recoverRequested = args.Contains("--recover");
args = args.Where(a => a != "--recover").ToArray();

// The app's own files (wwwroot, appsettings.json) are found beside the program, wherever it is started from.
// Data, providers, and other host-specific paths stay relative to the folder it is started in.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// Relative paths (data, providers) start in the folder Helios is launched from, or the repository root when running from source in development.
var home = HostPaths.HomeFolder(builder.Environment.IsDevelopment(), AppContext.BaseDirectory, Directory.GetCurrentDirectory());

// Providers are data on disk plus small in-repo adapters. The host never loads provider code.
var providersPath = HostPaths.Resolve(builder.Configuration["Helios:ProvidersPath"], "providers", home);
builder.Services.AddSingleton<IReadOnlyList<LoadedProvider>>(_ =>
    ProviderManifestLoader.LoadDirectory(providersPath, ProviderManifestLoader.CurrentPlatform()));

// Data lives in the host data folder, outside the source tree.
var databasePath = HostPaths.Resolve(builder.Configuration["Helios:DatabasePath"], Path.Combine("data", "helios.db"), home);
builder.Services.AddHeliosData(databasePath);

// Downloaded providers and their staging area live beside the database, never in the source tree.
var dataFolder = Path.GetDirectoryName(databasePath)!;
builder.Services.AddSingleton(HostInfo.Create(dataFolder));

// Session cookies are signed with these keys. Keeping them in the data folder means sessions survive a restart
// and the keys are backed up with everything else. On Windows they are also encrypted for the account running Helios;
// on Linux, protect the folder with file permissions (only the Helios user should be able to read it).
// Before anything uses the folder: it must be writable, and no other Helios may be using it. Say so plainly instead of failing later with a stack trace.
DataFolderGuard dataGuard;
try { dataGuard = DataFolderGuard.Acquire(dataFolder); }
catch (DataFolderException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

// Warnings, errors and major events go to a daily file in data/logs and to the Audit log under "System" (see SystemLog.cs).
var systemLog = new Helios.Host.Audit.SystemLogQueue(Path.Combine(dataFolder, "logs"));
builder.Services.AddSingleton(systemLog);
builder.Logging.AddProvider(new Helios.Host.Audit.HeliosLogProvider(systemLog));
builder.Services.AddHostedService<Helios.Host.Audit.SystemLogWriter>();

var keysFolder = new DirectoryInfo(Path.Combine(dataFolder, "keys"));
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("Helios");
// Writing a key can fail for a moment when antivirus is scanning the new file, so it is retried.
builder.Services.Configure<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(o =>
    o.XmlRepository = new RetryingXmlRepository(new Microsoft.AspNetCore.DataProtection.Repositories.FileSystemXmlRepository(keysFolder, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)));
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi();

// HTTPS is managed from Admin > Security. Its ports (the HTTPS port, the challenge port and the HTTPS app ports) are opened and closed while
// Helios runs, as a certificate is installed or removed and automatic certificates are turned on or off: no restart (see LivePorts).
// A host that never uses HTTPS never listens for it.
var httpsPort = builder.Configuration.GetValue("Helios:HttpsPort", 5443);
var acmePort = builder.Configuration.GetValue("Helios:AcmePort", 5080);
var acmeEnabled = Helios.Host.Acme.AcmeSettingsStore.IsEnabledAtStartup(dataFolder);
var certificateAtStartup = File.Exists(Path.Combine(dataFolder, "certs", "https.pfx"));
var liveEndpoints = new Helios.Host.Network.LiveEndpointSource();
((IConfigurationBuilder)builder.Configuration).Add(liveEndpoints);
builder.Services.AddSingleton(liveEndpoints);
var acmeOptions = new Helios.Host.Acme.AcmeOptions(acmePort);
builder.Services.AddSingleton(acmeOptions);
builder.Services.AddSingleton(sp => new Helios.Host.Acme.AcmeSettingsStore(dataFolder, sp.GetRequiredService<IDataProtectionProvider>()));
builder.Services.AddSingleton<Helios.Host.Acme.AcmeChallenges>();
builder.Services.AddSingleton(new Helios.Host.Network.NetworkSettingsStore(dataFolder));
builder.Services.AddSingleton(sp => new Helios.Host.Network.HomeCertificateService(dataFolder, sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<CertificateStore>(), sp.GetRequiredService<Helios.Host.Network.NetworkSettingsStore>(), sp.GetRequiredService<Helios.Host.Audit.AuditLog>(), sp.GetRequiredService<TimeProvider>()));
// Domains go through Certes; a public IP address (which Certes cannot do) through Helios's own small ACME client.
builder.Services.AddSingleton<Helios.Host.Acme.CertesAcmeClient>();
builder.Services.AddSingleton(sp => new Helios.Host.Acme.HeliosAcmeClient(sp.GetRequiredService<Helios.Host.Acme.AcmeSettingsStore>()));
builder.Services.AddSingleton<Helios.Host.Acme.IAcmeClient, Helios.Host.Acme.AcmeClientChooser>();
builder.Services.AddSingleton<Helios.Host.Acme.AcmeService>();
builder.Services.AddHostedService<Helios.Host.Acme.AcmeRenewalService>();
var httpsOptions = new HttpsOptions(httpsPort);
builder.Services.AddSingleton(httpsOptions);
builder.Services.AddSingleton<Helios.Host.Network.LivePorts>();
var publicAddresses = new Helios.Host.Network.SystemPublicAddresses();
builder.Services.AddSingleton<Helios.Host.Network.IPublicAddresses>(publicAddresses);
builder.Services.AddSingleton(sp => new CertificateStore(dataFolder, sp.GetRequiredService<IDataProtectionProvider>()));
var httpUrls = builder.Configuration["urls"] ?? "http://localhost:5000";

var installerOptions = new InstallerOptions
{
    InstallRoot = Path.Combine(dataFolder, "providers"),
    StagingRoot = Path.Combine(dataFolder, "staging"),
    // Frameworks (Emscripten) need a short folder; set Helios:FrameworksPath to one such as C:\hx when the data folder's path is long.
    FrameworkRoot = builder.Configuration["Helios:FrameworksPath"] is { Length: > 0 } frameworks ? HostPaths.Resolve(frameworks, "frameworks", home) : null,
};
builder.Services.AddSingleton(installerOptions);
// The Helios Check test app ships beside Helios (samples/helios-check); Helios:SamplesPath points elsewhere, for tests.
var sampleFolder = Path.Combine(builder.Configuration["Helios:SamplesPath"] ?? Path.Combine(AppContext.BaseDirectory, "samples"), "helios-check");
builder.Services.AddSingleton(new SampleApps(sampleFolder));
builder.Services.AddSingleton(CatalogFile.Load(builder.Configuration["Helios:CatalogPath"] ?? Path.Combine(AppContext.BaseDirectory, "catalog", CatalogFile.FileName)));
builder.Services.AddSingleton(new CatalogOptions(Path.Combine(dataFolder, "apps")));
builder.Services.AddHttpClient("catalog", c => c.Timeout = TimeSpan.FromMinutes(60))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });   // each redirect is checked by hand
builder.Services.AddSingleton<CatalogDownloads>();
builder.Services.AddScoped<CatalogService>();
builder.Services.AddSingleton(new LibraryOptions([dataFolder, providersPath, installerOptions.InstallRoot, installerOptions.Frameworks], Path.Combine(dataFolder, "builds"), [sampleFolder], Path.Combine(dataFolder, "apps")));
builder.Services.AddScoped<CategoryService>();
builder.Services.AddScoped<ProviderSettingsService>();
builder.Services.AddScoped<LibraryService>();
builder.Services.AddScoped<StatementService>();
builder.Services.AddScoped<SessionService>();
builder.Services.AddScoped<AppOpener>();
builder.Services.AddSingleton<BuildCache>();
builder.Services.AddSingleton<Helios.Host.Auth.UserSnapshotCache>();   // the same for the signed-in person: read once for a few seconds, forgotten the moment a save may have changed it (W15 step 4)
builder.Services.AddSingleton<LaunchGrantCache>();                  // remembers for a few seconds that a launch token passed every check (W15 step 1)
builder.Services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor, GrantInvalidator>();   // and forgets it the moment a save may have taken access away
builder.Services.AddSingleton(new DownloadSettingsStore(dataFolder));
builder.Services.AddSingleton(new KeepWarning(long.TryParse(builder.Configuration["Helios:KeepWarningMegabytes"], out var warnMb) && warnMb > 0 ? warnMb * 1024 * 1024 : KeptEstimate.WarnBytes));
// Compressed copies of apps' whole-file downloads, made in the background and checked before use; they live in the data folder and are limited in size.
builder.Services.AddSingleton(sp => new AppCompression(Path.Combine(dataFolder, "compressed"),
    long.TryParse(builder.Configuration["Helios:CompressedCacheMegabytes"], out var cacheMb) && cacheMb > 0 ? cacheMb * 1024 * 1024 : 4L * 1024 * 1024 * 1024,
    sp.GetRequiredService<IHostApplicationLifetime>(), sp.GetRequiredService<ILogger<AppCompression>>()));
builder.Services.AddSingleton<BuildChecks>();
builder.Services.AddScoped<AppLauncher>();
builder.Services.AddSingleton<LaunchTokens>();
builder.Services.AddSingleton(new AppOriginOptions(builder.Configuration["Helios:AppHost"]));
builder.Services.AddSingleton<AppPortCache>();
var appPortDefaults = AppPortDefaults.From(builder.Configuration["Helios:DefaultAppPorts"], builder.Configuration["Helios:DefaultHttpsAppPorts"]);
builder.Services.AddSingleton(appPortDefaults);
// Helios opens the HTTP app ports itself (Kestrel can't add listeners later), so the range is read before the host is built; changing it takes a restart.
var appHttpRange = AppPortSettings.HttpRangeAtStartup(databasePath, appPortDefaults);
var appPortsSkipped = new List<int>();
builder.Services.AddSingleton(new ListeningAppPorts(appHttpRange));
builder.Services.AddSingleton<IPortProbe, TcpPortProbe>();
builder.Services.AddScoped<AppPortSettings>();
builder.Services.AddScoped<BackupService>();
builder.Services.AddSingleton<UpdateNotices>();
builder.Services.AddScoped<ProviderUpdateService>();
builder.Services.AddSingleton<Helios.Host.Audit.AuditLog>();
builder.Services.AddSingleton<PreparedInstallStore>();
builder.Services.AddHttpClient<IReleaseSource, GitHubReleaseSource>();
builder.Services.AddHttpClient<IAssetDownloader, PinnedAssetDownloader>(c => c.Timeout = TimeSpan.FromMinutes(30))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }); // each redirect is checked by hand
builder.Services.AddHttpClient<IFrameworkDownloader, FrameworkDownloader>(c => c.Timeout = TimeSpan.FromMinutes(60))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }); // each redirect is checked by hand
builder.Services.AddSingleton<IProcessRunner, SystemProcessRunner>();
builder.Services.AddSingleton<Helios.Host.Library.FrameworkInstaller>();
builder.Services.AddSingleton(new BuildOptions(Path.Combine(dataFolder, "builds")));
builder.Services.AddSingleton<SourceBuildService>();
builder.Services.AddSingleton<SourceBuildJobs>();
builder.Services.AddSingleton<PackJobs>();
builder.Services.AddScoped<IInstallRecordStore, EfInstallRecordStore>();
builder.Services.AddScoped<ProviderInstaller>();

builder.Services.AddSingleton<IPasswordHasher<HostUser>, PasswordHasher<HostUser>>();
builder.Services.Configure<PasswordHasherOptions>(o => o.IterationCount = 210_000); // OWASP guidance for PBKDF2-HMAC-SHA512
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<AccountService>();
builder.Services.AddSingleton(sp => new Helios.Host.Auth.SetupCode(dataFolder, sp.GetRequiredService<ILogger<Helios.Host.Auth.SetupCode>>()));

static bool IsApi(HttpRequest request) => request.Path.StartsWithSegments("/api");

builder.Services.AddAntiforgery(o =>
{
    o.Cookie.Name = "helios.csrf";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = Helios.Host.Auth.SessionCookie.Name; // the cookie manager adds __Host- over HTTPS
        o.CookieManager = new Helios.Host.Auth.SessionCookieManager();
        o.Cookie.Path = "/"; // __Host- needs the whole site and no Domain
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict; // browsers won't send the session on cross-site requests
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // secure whenever served over HTTPS
        o.ExpireTimeSpan = TimeSpan.FromDays(7);
        o.SlidingExpiration = true;
        o.LoginPath = "/Login";
        o.AccessDeniedPath = "/AccessDenied";
        o.Events.OnValidatePrincipal = SessionValidator.ValidateAsync;
        // The JSON API answers with status codes; pages redirect to the sign-in or access-denied page.
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (IsApi(ctx.Request)) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (IsApi(ctx.Request)) ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorizationBuilder()
    // A member is signed in, has accepted the current legal notice, and has replaced any starter password.
    .AddPolicy(HeliosClaims.MemberPolicy, p => p
        .RequireAuthenticatedUser()
        .RequireClaim(HeliosClaims.TermsOk, "true")
        .RequireClaim(HeliosClaims.MustChange, "false"))
    .AddPolicy(HeliosClaims.AdminPolicy, p => p
        .RequireAuthenticatedUser()
        .RequireClaim(HeliosClaims.TermsOk, "true")
        .RequireClaim(HeliosClaims.MustChange, "false")
        .RequireClaim(HeliosClaims.IsAdmin, "true"))
    // Secure by default: anything not explicitly opened to the public needs a member.
    .SetFallbackPolicy(new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireClaim(HeliosClaims.TermsOk, "true")
        .RequireClaim(HeliosClaims.MustChange, "false")
        .Build());
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, HeliosAuthorizationResultHandler>();

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AllowAnonymousToPage("/Setup");
    o.Conventions.AllowAnonymousToPage("/Login");
    o.Conventions.AllowAnonymousToPage("/Legal");
    o.Conventions.AllowAnonymousToPage("/AccessDenied");
    o.Conventions.AllowAnonymousToPage("/Error");
    o.Conventions.AllowAnonymousToPage("/Check"); // "Is this device ready?": shows nothing private
    o.Conventions.AuthorizeFolder("/Account"); // signed in only: the terms and password steps happen here
    // Everything under /Admin is admin-only, so a page added there later is protected without having to remember.
    o.Conventions.AuthorizeFolder("/Admin", HeliosClaims.AdminPolicy);
});

// Slow down password guessing (10 attempts a minute per address), and cap how fast any one address can ask for pages at all.
var requestsPerMinute = builder.Configuration.GetValue("Helios:RequestsPerMinute", 600); // 0 turns the general limit off
var signInsPerMinute = Math.Max(1, builder.Configuration.GetValue("Helios:SignInsPerMinute", 10)); // password guessing: 10 a minute per address unless a host needs more (many people signing in behind one address, a load test)
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    if (requestsPerMinute > 0)
        o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
            RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = requestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("login", http => HttpMethods.IsPost(http.Request.Method)
        ? RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = signInsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
        : RateLimitPartition.GetNoLimiter("not-an-attempt")); // only submitted sign-ins count, not page views
});

// Limits that keep one client from tying the host up. Nothing in Helios uploads files, so a request body can be small.
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    // Listening is set up in code here, which replaces the "urls" setting, so the HTTP addresses are repeated first.
    var httpAddresses = httpUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(address => Uri.TryCreate(address.Replace("://*", "://0.0.0.0").Replace("://+", "://0.0.0.0"), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp ? uri : null)
        .OfType<Uri>().ToList();
    static void ListenOn(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions k, Uri uri, int port)
    {
        if (uri.IsLoopback && uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) k.ListenLocalhost(port);
        else if (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)) k.Listen(ip, port);
        else k.ListenAnyIP(port);
    }

    var taken = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
    foreach (var uri in httpAddresses) ListenOn(k, uri, uri.Port);

    // One port per app, on the first address Helios listens on (so it is as reachable as Helios is), skipping any port something else already holds.
    if (appHttpRange is not null && httpAddresses.Count > 0)
        foreach (var port in Enumerable.Range(appHttpRange.Start, appHttpRange.Count))
        {
            if (taken.Contains(port) || httpAddresses.Any(u => u.Port == port) || port == httpsPort || port == acmePort) { appPortsSkipped.Add(port); continue; }
            ListenOn(k, httpAddresses[0], port);
        }

    // The HTTPS port, the challenge port and the HTTPS app ports come from the live section, which Helios rewrites while it runs (LivePorts).
    // The certificate comes from the store on every connection, so installing or renewing one needs no restart, and its intermediate certificates are sent too.
    k.ConfigureHttpsDefaults(h =>
    {
        h.ServerCertificateSelector = (_, _) => k.ApplicationServices.GetRequiredService<CertificateStore>().Current;
        h.OnAuthenticate = (_, ssl) =>
        {
            if (k.ApplicationServices.GetRequiredService<CertificateStore>().Context is { } context)
            {
                ssl.ServerCertificateSelectionCallback = null;
                ssl.ServerCertificate = null;
                ssl.ServerCertificateContext = context; // the certificate with its intermediates
            }
        };
    });
    Helios.Host.Network.LivePorts.ApplyAtStartup(liveEndpoints, httpsOptions, acmeOptions, certificateAtStartup, acmeEnabled,
        AppPortSettings.HttpsRangeAtStartup(databasePath, appPortDefaults), acmeEnabled ? publicAddresses.Ipv6() : null);
    k.Configure(builder.Configuration.GetSection(Helios.Host.Network.LivePorts.Section), reloadOnChange: true);

    k.Limits.MaxRequestBodySize = 1024 * 1024;
    k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(1);
});

var app = builder.Build();
if (appPortsSkipped.Count > 0)
    app.Logger.LogWarning("App ports {Ports} are already in use by something else, so apps given those ports will not open until they are free (then restart Helios).", Helios.Host.Library.TcpPortProbe.Describe(appPortsSkipped));
app.Lifetime.ApplicationStopped.Register(dataGuard.Dispose); // free the data folder when this copy stops

await app.Services.MigrateHeliosDataAsync();

// "--recover": reset the oldest admin's password to a starter password written to a file, then exit without starting the web server.
if (recoverRequested)
{
    var exit = await AdminRecovery.RunAsync(app.Services, dataFolder, Console.Out);
    dataGuard.Dispose();
    return exit;
}

// The setup code exists only while no admin has been set up. The recovery file goes once no admin has a starter password any more.
{
    var setupCode = app.Services.GetRequiredService<SetupCode>();
    bool setUp;
    using (var scope = app.Services.CreateScope()) setUp = await scope.ServiceProvider.GetRequiredService<AccountService>().IsSetUpAsync(CancellationToken.None);
    if (!setUp) setupCode.Ensure();
    else
    {
        setupCode.Clear(); // a leftover from before the admin existed
        await AdminRecovery.RemoveSpentFileAsync(app.Services, dataFolder);
    }
}

// Prepared downloads live only in memory, so anything left in staging from a previous run is stale.
if (Directory.Exists(installerOptions.StagingRoot)) Directory.Delete(installerOptions.StagingRoot, recursive: true);

if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/Error");

app.UseMiddleware<Helios.Host.Network.NetworkMiddleware>(); // first: the real visitor address and scheme, and the HTTPS redirect, before anything else looks at them
app.UseMiddleware<Helios.Host.Network.HostCheckMiddleware>(); // a page on the internet pointing its own name at this PC gets nothing
app.UseMiddleware<AppOriginMiddleware>(); // before the portal's headers: the app address has its own policy
app.UseMiddleware<Helios.Host.Network.FetchMetadataMiddleware>(); // the portal only answers requests its own pages (or the person) started; see the class
app.UseBrowserBinding(); // every portal visitor gets the cookie a sign-in is tied to, before an app on another port could plant one
app.UseHeliosSecurityHeaders();
app.UseMiddleware<Helios.Host.Acme.AcmeChallengeMiddleware>();
// The portal's own CSS and scripts (wwwroot/css and wwwroot/js) are public files, answered before anything that looks at who is asking: no request limit, no sign-in, no database
// read for a cookie. They are endpoints of their own (MapStaticAssets: compressed once at build time, fingerprinted addresses the browser may keep for a year) in a small
// pipeline for their paths that ends the request when an asset matches; a path under them that matches nothing carries on to the pages as it always did.
app.UseWhen(c => c.Request.Path.StartsWithSegments("/css") || c.Request.Path.StartsWithSegments("/js"), assets =>
{
    assets.UseRouting();
    assets.UseEndpoints(endpoints => endpoints.MapStaticAssets());
});
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets().AllowAnonymous();   // asset requests never reach here (the branch above answers them); this gives the pages the list of fingerprinted names (WithStaticAssets)
app.MapRazorPages().WithStaticAssets();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", platform = ProviderManifestLoader.CurrentPlatform() })).AllowAnonymous();
app.MapSetup();
app.MapAuth();
app.MapUsers();
app.MapProviderInstall();

app.MapGet("/api/providers", async (IReadOnlyList<LoadedProvider> providers, IInstallRecordStore installs, CancellationToken ct) =>
{
    var installed = (await installs.ListAllAsync(ct)).ToLookup(r => r.ProviderId);
    return providers.Select(p => new
    {
        p.Manifest.Id,
        p.Manifest.DisplayName,
        p.Manifest.Systems,
        p.Manifest.License,
        p.Manifest.LegalNotice,
        integrityMode = p.Manifest.Source.Integrity?.Digest ?? "github-api",
        compatible = p.IsCompatible,
        problems = p.Problems,
        installed = installed[p.Manifest.Id].Select(r => new
        {
            r.Version,
            integrity = r.Integrity.ToString(),
            current = r.IsCurrent,
            r.InstalledAt,
        }),
    });
}).RequireAuthorization(HeliosClaims.MemberPolicy);

app.Lifetime.ApplicationStarted.Register(() => systemLog.Event("Helios started", $"version {HostInfo.Create(dataFolder).Version}"));
app.Lifetime.ApplicationStopping.Register(() => systemLog.Event("Helios is stopping"));
app.Run();
return 0;

public partial class Program;
