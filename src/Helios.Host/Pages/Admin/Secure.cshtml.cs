// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography.X509Certificates;
using Helios.Domain;
using Helios.Host.Acme;
using Helios.Host.Network;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin;

/// <summary>
/// Admin-only (everything under /Admin is): how other devices reach Helios securely. The page answers, in order: where other devices open Helios and
/// whether it works (the status box), how people will reach Helios (one choice, the public IP address first, with its steps), which ports apps use,
/// and everything else under Advanced (an uploaded certificate, the home network certificate, redirect, HSTS and proxies). See doc/design/admin-secure.html.
/// </summary>
public sealed class SecureModel(CertificateStore certificates, HttpsOptions https, AcmeService acme, AcmeSettingsStore acmeSettings, AcmeOptions acmeOptions, NetworkSettingsStore network, HomeCertificateService home, LivePorts ports, Helios.Host.Audit.AuditLog audit, TimeProvider clock,
    IPublicAddresses addresses, Helios.Host.Library.AppPortSettings appPorts, Helios.Host.Library.AppOriginOptions appOrigin) : PageModel
{
    /// <summary>The ways people can reach Helios, as the page offers them.</summary>
    public static readonly string[] Ways = ["local", "ip", "domain", "home"];

    private const long MaxUploadBytes = 256 * 1024;

    [BindProperty] public IFormFile? Certificate { get; set; }
    [BindProperty] public IFormFile? Key { get; set; }
    [BindProperty] public string? Password { get; set; }


    [BindProperty] public string? AutoDomain { get; set; }
    [BindProperty] public string? AutoEmail { get; set; }
    [BindProperty] public bool AutoTerms { get; set; }
    [BindProperty] public bool AutoTest { get; set; }


    [BindProperty] public string? HomeNames { get; set; }
    [BindProperty] public string? HomeExtra { get; set; }
    [BindProperty] public bool NetRedirect { get; set; }
    [BindProperty] public bool NetHsts { get; set; }
    [BindProperty] public string? NetProxies { get; set; }

    /// <summary>Which way's steps are shown: chosen with ?reach=, else the way Helios is set up now (the public IP address when nothing is).</summary>
    [BindProperty(SupportsGet = true)] public string? Reach { get; set; }

    /// <summary>How Helios is reached now: local, ip, domain, home, or own (a certificate the admin uploaded).</summary>
    public string Current { get; private set; } = "local";

    /// <summary>The address other devices open (https), or null while there is no working secure port.</summary>
    public string? ShareUrl { get; private set; }

    /// <summary>Where apps open for those devices, and whether that is a host of their own (not just a port of their own).</summary>
    public string? AppsAt { get; private set; }
    public bool AppsOwnHost { get; private set; }

    public Helios.Host.Library.AppPortRanges Ranges { get; private set; } = Helios.Host.Library.AppPortRanges.None;
    public int PortsInUse { get; private set; }

    /// <summary>This computer's public IPv6 address and its address on the home network, as found on its adapters.</summary>
    public System.Net.IPAddress? Ipv6 { get; private set; }
    public System.Net.IPAddress? Lan { get; private set; }

    /// <summary>A problem the admin must act on, shown above everything (renewals failing near expiry, or an expired certificate).</summary>
    public string? Attention { get; private set; }

    public CertificateInfo? Info { get; private set; }
    public bool ChainAssembled => certificates.ChainAssembled;
    public AuthorityInfo? Authority { get; private set; }
    public bool HomeInUse => network.Current.HomeCertificateInUse;
    public AcmeSettings Auto { get; private set; } = new();
    public int AcmePort => acmeOptions.Port;
    public bool AcmeListening => acmeOptions.Listening;
    public int Port => https.Port;
    public bool Listening => https.Listening;
    public DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>A result for one of the buttons, shown at the top: (tone, text).</summary>
    public (string Tone, string Text)? Result { get; private set; }

    /// <summary>Where to open Helios over HTTPS from another device: this host's name as the browser reached it, and the HTTPS port.</summary>
    public string Address => $"https://{Request.Host.Host}:{https.Port}";

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    private async Task LoadAsync(CancellationToken ct)
    {
        Info = certificates.Describe();
        Authority = home.Describe();
        Auto = acmeSettings.Read();
        Ranges = await appPorts.GetAsync(ct);
        PortsInUse = await appPorts.UsedSlotsAsync(ct);
        Ipv6 = addresses.Ipv6();
        Lan = addresses.LanIpv4();

        Current = Auto.Enabled ? (System.Net.IPAddress.TryParse(Auto.Domain, out _) ? "ip" : "domain")
            : HomeInUse && Info is not null ? "home"
            : Info is not null ? "own" : "local";
        if (Reach is null || !Ways.Contains(Reach)) Reach = Current is "local" or "own" ? "ip" : Current;

        ShareUrl = null; AppsAt = null; AppsOwnHost = false;
        if (Info is not null && https.Listening && !Info.Expired(Now))
        {
            var host = SecureAddress.Host(Info, Auto, Request);
            ShareUrl = SecureAddress.Url(host, https.Port);
            (AppsAt, AppsOwnHost) = SecureAddress.Apps(host, https.Port, Info, appOrigin, Ranges.Https);
        }

        Attention = null;
        if (Info is not null && Info.Expired(Now))
            Attention = $"The certificate expired {Info.NotAfter.ToLocalTime():yyyy-MM-dd HH:mm}. Browsers on other devices now warn before opening Helios."
                + (Auto.Enabled ? $" Renewing it did not work: {Auto.LastAttemptMessage}" : " Install a new one under Advanced.");
        else if (Info is not null && Auto.Enabled && Auto.CertificateIsAutomatic && Auto.LastAttemptOk == false && AcmeRules.CloseToExpiry(Info, Now))
            Attention = $"Renewing the certificate has not worked since {Auto.LastAttemptAt?.ToLocalTime():yyyy-MM-dd HH:mm}. Let's Encrypt said: {Auto.LastAttemptMessage} The certificate expires {Info.NotAfter.ToLocalTime():yyyy-MM-dd HH:mm}; after that, browsers on other devices will warn.";
        AutoDomain ??= Auto.Domain;
        AutoEmail ??= Auto.Email;
        if (Request.Method == "GET")
        {
            AutoTerms = Auto.AcceptedTerms;
            AutoTest = Auto.UseStaging;
            NetRedirect = network.Current.RedirectToHttps;
            HomeNames ??= string.Join(Environment.NewLine, network.Current.HomeNames.Count > 0 ? network.Current.HomeNames : HomeCertificateService.SuggestedNames());
            NetHsts = network.Current.Hsts;
            NetProxies = string.Join(Environment.NewLine, network.Current.TrustedProxies);
        }
    }

    /// <summary>Turns automatic certificates on with the admin's domain, email and agreement to the terms. Nothing is requested yet.</summary>
    public async Task<IActionResult> OnPostAutoSaveAsync()
    {
        string? problem = AcmeRules.CheckAddress(AutoDomain, out var domain) ?? AcmeRules.CheckEmail(AutoEmail);
        if (problem is null && !AutoTerms) problem = "Tick the box to agree to the Let's Encrypt Subscriber Agreement.";
        if (problem is not null)
        {
            Result = ("bad", problem);
        }
        else
        {
            acmeSettings.Update(s => { s.Enabled = true; s.Domain = domain; s.Email = (AutoEmail ?? "").Trim(); s.AcceptedTerms = true; s.UseStaging = AutoTest; });
            await ports.RefreshAsync(); // opens the challenge port now
            Result = acmeOptions.Listening
                ? ("ok", $"Saved. Make sure port 80 on your router forwards to this PC's port {acmeOptions.Port}, then press Get certificate.")
                : ("warn", $"Saved, but port {acmeOptions.Port} is used by another program, so Helios cannot answer Let's Encrypt's check. Free that port (or set Helios:AcmePort), then press Get certificate.");
        }

        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>Makes (or renews) the home network certificate for the names in the box, creating the authority the first time.</summary>
    public async Task<IActionResult> OnPostHomeCreateAsync()
    {
        var names = (HomeNames ?? "").Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var extra = (HomeExtra ?? "").Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var error = home.Issue(names, extra);
        if (error is null)
        {
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Made a home network certificate", string.Join(", ", names));
            await ports.RefreshAsync(); // opens the secure ports now
            Result = ("ok", https.Listening
                ? "Certificate made and installed. Download the authority certificate below and install it once on each device that will play."
                : $"Certificate made and installed, but port {https.Port} is used by another program, so Helios cannot open its secure port. Free that port (or set Helios:HttpsPort).");
        }
        else
        {
            Result = ("bad", error);
        }

        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>The authority's public certificate, to copy to each device. It holds no secret.</summary>
    public IActionResult OnGetHomeDownload()
    {
        var pem = home.AuthorityPem();
        if (pem is null) return NotFound();
        return File(System.Text.Encoding.ASCII.GetBytes(pem), "application/x-x509-ca-cert", "helios-home-authority.crt");
    }

    public async Task<IActionResult> OnPostHomeResetAsync()
    {
        home.Reset();
        await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Deleted the home network authority", null);
        Result = ("ok", "The authority is deleted. Make a new certificate to create a new one, and install the new authority certificate on every device.");
        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>Saves the redirect, HSTS and trusted-proxy choices. They apply to the very next request; no restart.</summary>
    public async Task<IActionResult> OnPostNetSaveAsync()
    {
        var problem = ProxyRange.CheckList(NetProxies, out var proxies);
        var certificate = certificates.Describe();
        var settings = acmeSettings.Read();
        if (problem is null && NetRedirect && (certificate is null || !https.Listening))
            problem = "Install a certificate first, so the secure port is open before visitors are sent to it.";
        if (problem is null && NetHsts && (certificate is null || certificate.SelfSigned || (settings.CertificateIsAutomatic && settings.UseStaging)))
            problem = "HSTS needs a certificate browsers trust. A self-signed or test certificate would lock browsers out of this address for six months.";

        if (problem is not null)
        {
            Result = ("bad", problem);
        }
        else
        {
            network.Update(s => { s.RedirectToHttps = NetRedirect; s.Hsts = NetHsts; s.TrustedProxies = proxies; });
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Changed redirect and proxy settings",
                $"Redirect to HTTPS: {(NetRedirect ? "on" : "off")}; HSTS: {(NetHsts ? "on" : "off")}; trusted proxies: {(proxies.Count == 0 ? "none" : string.Join(", ", proxies))}");
            Result = ("ok", "Saved. This applies to the next request.");
        }

        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostAutoGetAsync(CancellationToken ct)
    {
        if (!acmeOptions.Listening) await ports.RefreshAsync(ct);
        if (!acmeOptions.Listening)
        {
            Result = ("warn", $"Port {acmeOptions.Port} is used by another program, so Helios cannot answer Let's Encrypt's check. Free that port (or set Helios:AcmePort) and try again.");
        }
        else
        {
            var (ok, message) = await acme.ObtainAsync(User.Identity!.Name ?? "an admin", ct);
            Result = (ok ? "ok" : "bad", message);
        }

        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>The public IP address or domain steps in one: saves the choice, then asks Let's Encrypt straight away.</summary>
    public async Task<IActionResult> OnPostSetupAsync(CancellationToken ct)
    {
        await OnPostAutoSaveAsync();
        if (Result is ("ok", _)) await OnPostAutoGetAsync(ct);
        return Page();
    }

    /// <summary>After a test certificate worked: the same address from Let's Encrypt's real servers.</summary>
    public async Task<IActionResult> OnPostRealAsync(CancellationToken ct)
    {
        acmeSettings.Update(s => s.UseStaging = false);
        return await OnPostAutoGetAsync(ct);
    }

    /// <summary>"Only on this PC": stops renewals and turns redirect and HSTS off, so nothing sends other devices to the secure address. The certificate stays until removed.</summary>
    public async Task<IActionResult> OnPostLocalOnlyAsync()
    {
        acmeSettings.Update(s => { s.Enabled = false; s.CertificateIsAutomatic = false; });
        network.Update(s => { s.RedirectToHttps = false; s.Hsts = false; });
        await ports.RefreshAsync();
        await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Set Helios to be used only on this PC", "Automatic certificates, redirect and HSTS off");
        Result = ("ok", "Helios is set up for this PC only: automatic certificates, the redirect and HSTS are off. Any installed certificate keeps working until you remove it (Advanced).");
        Reach = "local";
        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostAutoOffAsync()
    {
        acmeSettings.Update(s => { s.Enabled = false; s.CertificateIsAutomatic = false; });
        await ports.RefreshAsync(); // closes the challenge port now
        Result = ("ok", "Automatic certificates are off and will not renew. The current certificate keeps working until it expires.");
        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostUploadAsync(CancellationToken ct)
    {
        if (Certificate is null || Certificate.Length == 0)
        {
            Result = ("bad", "Choose a certificate file first.");
        }
        else if (Certificate.Length > MaxUploadBytes || (Key?.Length ?? 0) > MaxUploadBytes)
        {
            Result = ("bad", "That file is too large to be a certificate.");
        }
        else
        {
            var cert = await ReadAsync(Certificate, ct);
            var key = Key is { Length: > 0 } ? await ReadAsync(Key, ct) : null;
            var error = certificates.Install(cert, key, Password);
            if (error is null)
            {
                acmeSettings.Update(s => s.CertificateIsAutomatic = false); // an uploaded certificate is the admin's to renew
                network.Update(s => s.HomeCertificateInUse = false);
                var info = certificates.Describe()!;
                await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Installed an HTTPS certificate", $"{string.Join(", ", info.Names)}, valid until {info.NotAfter:yyyy-MM-dd}");
                await ports.RefreshAsync(ct); // opens the secure ports now
                Result = https.Listening
                    ? ("ok", "Certificate installed. It is already in use.")
                    : ("warn", $"Certificate installed, but port {https.Port} is used by another program, so Helios cannot open its secure port. Free that port (or set Helios:HttpsPort).");
            }
            else
            {
                Result = ("bad", error);
            }
        }

        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync()
    {
        certificates.Remove();
        acmeSettings.Update(s => s.CertificateIsAutomatic = false);
        network.Update(s => s.HomeCertificateInUse = false);
        await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Removed the HTTPS certificate", null);
        await ports.RefreshAsync(); // closes the secure ports now
        Result = ("ok", "Certificate removed. The secure ports are closed.");
        await LoadAsync(HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>Asks Helios's own secure port for its certificate, the way another device would, and checks it is the installed one.</summary>
    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        await LoadAsync(HttpContext.RequestAborted);
        if (Info is null) { Result = ("bad", "No certificate is installed."); return Page(); }
        if (!https.Listening) await ports.RefreshAsync(ct);
        if (!https.Listening) { Result = ("warn", $"A certificate is installed but port {https.Port} is used by another program, so Helios cannot open its secure port. Free that port (or set Helios:HttpsPort), then test again."); return Page(); }

        string? seen = null, seenIssuer = null;
        using var handler = new HttpClientHandler
        {
            // Only reading the certificate the port presents; nothing is sent that could be sensitive.
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => { seen = cert?.Thumbprint; seenIssuer = cert?.Issuer; return true; },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            using var response = await client.GetAsync($"https://localhost:{https.Port}/api/health", ct);
            Result = seen is not null && string.Equals(seen, Info.Thumbprint, StringComparison.OrdinalIgnoreCase)
                ? ("ok", $"The secure port answered with this certificate. Open Helios from other devices at {Address}.")
                : ("warn", $"The secure port answered, but with a different certificate ({seenIssuer}) from the one installed. If that names antivirus or a proxy, it is inspecting secure connections on this PC and replacing the certificate, and other devices should still see the installed one. Otherwise restart Helios and test again.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Result = ("bad", $"Nothing answered on port {https.Port}. Check that nothing else uses it and that the firewall allows it. ({e.Message})");
        }

        return Page();
    }

    private static async Task<byte[]> ReadAsync(IFormFile file, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        return memory.ToArray();
    }
}
