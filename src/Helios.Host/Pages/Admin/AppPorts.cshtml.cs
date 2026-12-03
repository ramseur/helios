// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Acme;
using Helios.Domain;
using Helios.Host.Audit;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin;

/// <summary>
/// Admin-only: the ports an admin has made available for apps. Each app gets its own port, so it is its own browser origin and keeps its own saves.
/// Helios opens the HTTP range itself when it starts (so changing it takes a restart) and the HTTPS range while it runs. The ranges are set on the
/// Security page (its App ports section posts here and comes back); this page is where a refused range is explained and where ports are checked.
/// </summary>
public sealed class AppPortsModel(AppPortSettings ports, HttpsOptions https, AcmeOptions acme, Helios.Host.Network.LivePorts live, AuditLog audit,
    IPortProbe probe, AppOriginOptions origin, ListeningAppPorts listening) : PageModel
{
    [BindProperty] public string? HttpPorts { get; set; }
    [BindProperty] public string? HttpsPorts { get; set; }

    public AppPortRanges Saved { get; private set; } = AppPortRanges.None;
    public int Used { get; private set; }

    /// <summary>The address the person is using to sign in, and the different host apps are opened at (null when this address has no separate one).</summary>
    public string PortalAddress => Request.Host.Value ?? "";
    public string? AppHost { get; private set; }
    public string? Error { get; private set; }

    /// <summary>What "Check ports" found, one line per range checked.</summary>
    public IReadOnlyList<PortCheckLine> Checked { get; private set; } = [];

    /// <summary>The HTTP range Helios opened when it started, which can differ from the saved one until it is restarted.</summary>
    public PortRange? Listening { get; } = listening.Http;

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        HttpPorts = Saved.Http?.ToString();
        HttpsPorts = Saved.Https?.ToString();
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        var reserved = new List<int> { https.Port, acme.Port };
        if (Request.Host.Port is int own) reserved.Add(own);
        var result = await ports.SaveAsync(HttpPorts, HttpsPorts, reserved, ct);
        if (!result.Saved)
        {
            Error = result.Error;
            await LoadAsync(ct);
            return Page(); // keep what was typed
        }

        await live.RefreshAsync(ct); // the https app ports open or close now
        await LoadAsync(ct);
        await audit.OkAsync(User.Identity!.Name, AuditAreas.Settings, "Changed the app ports",
            $"HTTP: {Saved.Http?.ToString() ?? "none"}; HTTPS: {Saved.Https?.ToString() ?? "none"}");
        TempData["Message"] = Saved.Enabled
            ? "Saved. Each app opens on its own port, starting the next time it is opened. The https ports open now (while a certificate is installed); a changed http range opens the next time Helios starts."
            : "Saved. With no ports set, apps are served from one address and share browser storage. The http ports Helios opened close the next time it starts.";
        return RedirectToPage("/Admin/Secure", null, null, "ports");
    }

    /// <summary>Tries each saved port from this computer, on the same address apps are opened at.</summary>
    public async Task<IActionResult> OnPostCheckAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        HttpPorts = Saved.Http?.ToString();
        HttpsPorts = Saved.Https?.ToString();
        if (!Saved.Enabled) { Error = "Save a range first, then check it."; return Page(); }

        var lines = new List<PortCheckLine>();
        foreach (var (label, range) in new[] { ("http", Saved.Http), ("https", Saved.Https) })
        {
            if (range is null) continue;
            var appOrigin = AppAddress.For(Request, origin, range, 0);
            var host = Uri.TryCreate(appOrigin, UriKind.Absolute, out var uri) ? uri.Host : Request.Host.Host;
            var open = await TcpPortProbe.OpenPortsAsync(probe, host, range, ct);
            var closed = Enumerable.Range(range.Start, range.Count).Where(p => !open.Contains(p)).ToList();
            lines.Add(new PortCheckLine(label, host, range.Count, open.Count, TcpPortProbe.Describe(closed)));
        }
        Checked = lines;
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Saved = await ports.GetAsync(ct);
        Used = await ports.UsedSlotsAsync(ct);
        AppHost = Uri.TryCreate(AppAddress.For(Request, origin, Saved.For(Request.IsHttps), Saved.For(Request.IsHttps) is null ? null : 0), UriKind.Absolute, out var appAddress) ? appAddress.Host : null;

    }
}

/// <summary>The result of trying a range of ports: how many of them had something listening, and which did not.</summary>
public sealed record PortCheckLine(string Scheme, string Host, int Total, int Listening, string NotListening);
