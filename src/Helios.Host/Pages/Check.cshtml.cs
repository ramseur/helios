// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Acme;
using Helios.Host.Library;
using Helios.Host.Network;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

/// <summary>
/// "Is this device ready?": opened on the phone, TV or PC someone wants to use, it checks there, in that browser, what apps need: a secure connection,
/// the apps' address reachable, threads, large memory, WebGPU, storage and controllers. Needs no sign-in, because it shows nothing private: only what
/// this browser can do, and the addresses anyone visiting already knows. See doc/design/device-check.html.
/// </summary>
public sealed class CheckModel(CertificateStore certificates, AcmeSettingsStore acme, HttpsOptions https, AppPortSettings ports, AppOriginOptions origin, NetworkSettingsStore network, TimeProvider clock) : PageModel
{
    /// <summary>The secure address to open instead, when this page was opened over plain http and Helios has one; else null.</summary>
    public string? SecureUrl { get; private set; }

    /// <summary>The apps' address for this visit (the first app port), its second choice (the shared host), or null when apps have no address here.</summary>
    public string? AppsUrl { get; private set; }
    public string? AppsFallbackUrl { get; private set; }

    public bool HomeCertificate { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var info = certificates.Describe();
        HomeCertificate = info is not null && network.Current.HomeCertificateInUse;
        if (!Request.IsHttps && info is not null && https.Listening && !info.Expired(clock.GetUtcNow()))
            SecureUrl = SecureAddress.Url(SecureAddress.Host(info, acme.Read(), Request), https.Port);

        var range = (await ports.GetAsync(ct)).For(Request.IsHttps);
        var other = string.IsNullOrWhiteSpace(origin.Host) ? AppAddress.OtherAddress(Request, info?.Names ?? []) : null;
        AppsUrl = AppAddress.For(Request, origin, range, range is null ? null : 0, other);
        AppsFallbackUrl = other is not null && range is not null ? AppAddress.For(Request, origin, range, 0) : null;

        // The page asks the apps' address whether it answers, and runs isolated, as an app's page does, so "threads" means what it will mean in an app.
        HttpContext.AllowConnect(string.Join(' ', new[] { AppsUrl, AppsFallbackUrl }.Where(u => u is not null)));
        HttpContext.Isolate();
    }
}
