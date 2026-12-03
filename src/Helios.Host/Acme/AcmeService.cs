// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;

namespace Helios.Host.Acme;

/// <summary>
/// Gets an HTTPS certificate from the certificate authority and installs it, once on request and again when it is close to expiring. Only one
/// attempt runs at a time. Every attempt, successful or not, is saved with its result so the admin page can say what happened.
/// </summary>
public sealed class AcmeService(
    CertificateStore certificates,
    AcmeSettingsStore settings,
    IAcmeClient client,
    AcmeChallenges challenges,
    Helios.Host.Network.NetworkSettingsStore network,
    Helios.Host.Audit.AuditLog audit,
    TimeProvider clock,
    Helios.Host.Network.LivePorts ports,
    AcmeOptions options)
{
    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task<(bool Ok, string Message)> ObtainAsync(string actor, CancellationToken ct)
    {
        var current = settings.Read();
        if (!current.Enabled) return (false, "Automatic certificates are off.");
        if (!current.AcceptedTerms) return (false, "Accept the Let's Encrypt terms first.");
        if (AcmeRules.CheckAddress(current.Domain, out var domain) is { } problem) return (false, problem);
        if (!await _one.WaitAsync(0, ct)) return (false, "A certificate request is already running. Wait for it to finish.");

        try
        {
            // For a public IPv4 address, this computer's own public IPv6 address goes on the certificate too (when Helios is answering the check
            // there), so apps can use it as an address of their own, apart from the sign-in. If the check cannot reach it (a router that blocks
            // incoming IPv6, say), the certificate is asked for again without it, and apps share the address on their own ports instead.
            var request = new AcmeRequest(domain, current.Email, current.UseStaging);
            if (System.Net.IPAddress.TryParse(domain, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && options.Ipv6 is { } v6)
                request = request with { Also = [v6.ToString()] };
            string? withoutIpv6 = null;

            AcmeCertificate issued;
            try
            {
                try { issued = await client.ObtainAsync(request, challenges, ct); }
                catch (AcmeException e) when (request.Also is { Count: > 0 })
                {
                    withoutIpv6 = $" This computer's IPv6 address ({request.Also[0]}) could not be added ({e.Message.TrimEnd('.')}), so apps share {domain} on their own ports. To give apps their own address, let port 80 and the app ports in to this computer over IPv6 on the router, then press Renew now.";
                    issued = await client.ObtainAsync(request with { Also = null }, challenges, ct);
                }
            }
            catch (AcmeException e)
            {
                return await FailedAsync(actor, e.Message);
            }
            var covered = withoutIpv6 is null && request.Also is { Count: > 0 } ? $"{domain} and {request.Also[0]}" : domain;

            var error = certificates.InstallIssued(issued.ChainPem, issued.KeyPem);
            if (error is not null) return await FailedAsync(actor, "The certificate was issued but could not be installed: " + error);

            var info = certificates.Describe()!;
            var renewal = actor.StartsWith("Helios (", StringComparison.Ordinal);
            var message = $"Certificate installed for {covered}, valid until {info.NotAfter.ToLocalTime():yyyy-MM-dd HH:mm}." + (current.UseStaging
                ? " This is a test certificate: browsers will not trust it."
                : $" It renews itself around {AcmeRules.RenewsAround(info).ToLocalTime():yyyy-MM-dd HH:mm}.") + withoutIpv6;
            network.Update(s => s.HomeCertificateInUse = false);
            await ports.RefreshAsync(ct); // the first certificate opens the secure ports; a renewal changes nothing here
            settings.Update(s => { s.CertificateIsAutomatic = true; s.LastAttemptAt = clock.GetUtcNow(); s.LastAttemptOk = true; s.LastAttemptMessage = message; s.LastExpiryWarningAt = null; });
            // Every certificate, first or renewed, is reported to the admin in the audit log (owner, 2026-11-25).
            await audit.OkAsync(actor, AuditAreas.Settings,
                current.UseStaging ? "Got a test HTTPS certificate" : renewal ? "Renewed the HTTPS certificate" : "Got an HTTPS certificate from Let's Encrypt",
                $"{covered}, valid until {info.NotAfter.ToLocalTime():yyyy-MM-dd HH:mm}" + (current.UseStaging ? "" : $"; next renewal around {AcmeRules.RenewsAround(info).ToLocalTime():yyyy-MM-dd HH:mm}") + withoutIpv6);
            return (true, message);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<(bool, string)> FailedAsync(string actor, string message)
    {
        settings.Update(s => { s.LastAttemptAt = clock.GetUtcNow(); s.LastAttemptOk = false; s.LastAttemptMessage = message; });
        await audit.BadAsync(actor, AuditAreas.Settings, "Could not get an HTTPS certificate", message);
        return (false, message);
    }
}

/// <summary>
/// Renews an automatic certificate before it expires: checks shortly after start-up and then every few hours (often enough for a six-day IP address
/// certificate, which is renewed at half its life); never gets a first certificate by itself. If renewals keep failing and the certificate gets close to
/// expiring, it says so in the audit log (Needs attention) twice a day until it is fixed.
/// </summary>
public sealed class AcmeRenewalService(AcmeService acme, AcmeSettingsStore settings, CertificateStore certificates, Helios.Host.Network.HomeCertificateService home, Helios.Host.Audit.AuditLog audit, TimeProvider clock, ILogger<AcmeRenewalService> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WarnEvery = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken); // the start-up check: soon after Helios starts, once everything else is up
            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckAsync(stoppingToken);
                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            if (await home.RenewIfDueAsync() is { } renewed) log.LogInformation("Home network certificate: {Result}", renewed);

            var current = settings.Read();
            var now = clock.GetUtcNow();
            var installed = certificates.Describe();
            if (!AcmeRules.ShouldRenew(current, installed, now)) return;

            var tooSoon = current.LastAttemptOk == false && current.LastAttemptAt is { } last && now - last < Every; // do not hammer the authority after a failure
            if (!tooSoon)
            {
                var (ok, message) = await acme.ObtainAsync("Helios (automatic renewal)", ct);
                log.LogInformation("Automatic HTTPS certificate renewal: {Ok}. {Message}", ok, message);
                if (ok) return;
            }

            current = settings.Read();
            if (installed is not null && AcmeRules.CloseToExpiry(installed, now) && (current.LastExpiryWarningAt is not { } warned || now - warned >= WarnEvery))
            {
                settings.Update(s => s.LastExpiryWarningAt = now);
                await audit.BadAsync("Helios (automatic renewal)", AuditAreas.Settings, "The HTTPS certificate is about to expire",
                    $"It expires {installed.NotAfter.ToLocalTime():yyyy-MM-dd HH:mm} and renewing it has not worked: {current.LastAttemptMessage} Use Get certificate now on the Security page after fixing the cause.");
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Automatic HTTPS certificate renewal failed.");
        }
    }
}
