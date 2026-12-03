// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.NetworkInformation;
using Helios.Host.Acme;
using Helios.Host.Library;

namespace Helios.Host.Network;

/// <summary>
/// The ports Helios opens and closes while it runs, with no restart: the HTTPS port (when a certificate is installed), the challenge port (when
/// automatic certificates are on, plus port 80 on this computer's own public IPv6 address, where Let's Encrypt checks an IPv6 address) and the
/// HTTPS app ports (one per app, when a certificate is installed), all secured by Helios itself with the
/// installed certificate. Kestrel reads them from a small configuration section that this class rewrites; Kestrel then binds or unbinds them.
/// The plain HTTP addresses and the HTTP app ports stay as they were opened at start-up.
/// A port that something else on this computer already uses is skipped (and reported), so it can never stop Helios.
/// </summary>
public sealed class LivePorts(LiveEndpointSource source, HttpsOptions https, AcmeOptions acme, CertificateStore certificates, AcmeSettingsStore acmeSettings,
    IPublicAddresses addresses, IServiceScopeFactory scopes, ILogger<LivePorts> log)
{
    public const string Section = "HeliosLive";

    /// <summary>Ports that should be open but are held by another program.</summary>
    public IReadOnlyList<int> Skipped => source.Skipped;

    /// <summary>Opens what Helios needs before it starts (from what is on disk), so the first start already listens.</summary>
    public static void ApplyAtStartup(LiveEndpointSource source, HttpsOptions https, AcmeOptions acme, bool certificate, bool automatic, PortRange? httpsApps, IPAddress? ipv6) =>
        Apply(source, https, acme, certificate, automatic, httpsApps, ipv6);

    /// <summary>Re-reads the certificate, the automatic-certificate setting and the HTTPS app range, and opens or closes ports to match. Call after any of them changes.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        PortRange? range;
        using (var scope = scopes.CreateScope())
            range = (await scope.ServiceProvider.GetRequiredService<AppPortSettings>().GetAsync(ct)).Https;
        var automatic = acmeSettings.Read().Enabled;
        Apply(source, https, acme, certificates.Current is not null, automatic, range, automatic ? addresses.Ipv6() : null);
        if (source.Skipped.Count > 0)
            log.LogWarning("Ports {Ports} are used by another program, so Helios could not open them.", TcpPortProbe.Describe(source.Skipped));
    }

    private static void Apply(LiveEndpointSource source, HttpsOptions https, AcmeOptions acme, bool certificate, bool automatic, PortRange? httpsApps, IPAddress? ipv6)
    {
        lock (source.Gate)
        {
            // A port counts as taken only if something other than Helios's own live ports holds it.
            HashSet<int> taken;
            try { taken = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).Where(p => !source.Held.Contains(p)).ToHashSet(); }
            catch (NetworkInformationException) { taken = []; }

            var endpoints = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var held = new HashSet<int>();
            var skipped = new List<int>();
            bool Open(string name, string scheme, int port, string host = "*")
            {
                if (taken.Contains(port)) { skipped.Add(port); return false; }
                endpoints[$"{Section}:Endpoints:{name}:Url"] = $"{scheme}://{host}:{port}";
                held.Add(port);
                return true;
            }

            https.Listening = certificate && Open("Https", "https", https.Port);
            acme.Listening = automatic && acme.Port > 0 && Open("Challenge", "http", acme.Port);
            // Only on that one address, and only for the check (see AcmeChallengeMiddleware). Port 80 already in use is simply not used: the
            // certificate is then asked for without the IPv6 address. Not reported as skipped: nothing the admin set up depends on it.
            var v6 = acme.Listening && ipv6 is not null && !taken.Contains(AcmeOptions.Ipv6Port) && acme.Port != AcmeOptions.Ipv6Port ? ipv6 : null;
            if (v6 is not null)
            {
                endpoints[$"{Section}:Endpoints:Challenge6:Url"] = $"http://[{v6}]:{AcmeOptions.Ipv6Port}";
                held.Add(AcmeOptions.Ipv6Port);
            }
            acme.Ipv6 = v6;
            if (certificate && httpsApps is not null)
            {
                foreach (var port in Enumerable.Range(httpsApps.Start, httpsApps.Count))
                    if (port != https.Port && port != acme.Port) Open("App" + port, "https", port);
            }

            source.Held = held;
            source.Skipped = skipped;
            source.Replace(endpoints);
        }
    }
}

/// <summary>
/// A configuration source whose values are replaced in code; Kestrel watches it and binds the endpoints it lists. It also remembers which
/// ports it holds, one per Helios host.
/// </summary>
public sealed class LiveEndpointSource : IConfigurationSource
{
    private readonly LiveProvider _provider = new();
    internal readonly object Gate = new();
    internal HashSet<int> Held { get; set; } = [];
    internal IReadOnlyList<int> Skipped { get; set; } = [];

    public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;
    public void Replace(Dictionary<string, string?> values) => _provider.Replace(values);

    private sealed class LiveProvider : ConfigurationProvider
    {
        public void Replace(Dictionary<string, string?> values)
        {
            Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
            OnReload();
        }
    }
}
