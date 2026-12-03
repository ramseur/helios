// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace Helios.Host.Acme;

/// <summary>The port that answers Let's Encrypt's check (forward the router's port 80 to it; it serves nothing else), and whether it is open now (whenever automatic certificates are on).</summary>
public sealed record AcmeOptions(int Port, bool Listening = false)
{
    /// <summary>
    /// With IPv6 there is no router in between to forward a port, so Let's Encrypt checks this computer's own IPv6 address on port 80 itself. Helios
    /// answers there (the check and nothing else) while automatic certificates are on and this computer has a public IPv6 address.
    /// </summary>
    public const int Ipv6Port = 80;

    public bool Listening { get; set; } = Listening;

    /// <summary>The public IPv6 address Helios answers the check on (port 80), or null when it is not listening there.</summary>
    public System.Net.IPAddress? Ipv6 { get; set; }

    /// <summary>True for a connection that arrived on a port that only answers the certificate authority's check.</summary>
    public bool IsChallengePort(ConnectionInfo connection) =>
        (Port > 0 && connection.LocalPort == Port) || (Ipv6 is not null && connection.LocalPort == Ipv6Port && Ipv6.Equals(connection.LocalIpAddress));
}

/// <summary>What the admin chose for automatic certificates, and how the last attempt went. Saved in the data folder.</summary>
public sealed class AcmeSettings
{
    public bool Enabled { get; set; }
    public string Domain { get; set; } = "";
    public string Email { get; set; } = "";
    public bool AcceptedTerms { get; set; }

    /// <summary>Use Let's Encrypt's test servers: the certificate is not trusted by browsers, but nothing counts against the real limits.</summary>
    public bool UseStaging { get; set; }

    /// <summary>True when the installed certificate came from here (so renewal applies to it).</summary>
    public bool CertificateIsAutomatic { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>When the admin was last warned that the certificate is close to expiring without a successful renewal (so the warning is not repeated every check).</summary>
    public DateTimeOffset? LastExpiryWarningAt { get; set; }
    public bool? LastAttemptOk { get; set; }
    public string? LastAttemptMessage { get; set; }
}

/// <summary>Reads and writes the automatic-certificate settings and keeps the account key (protected), both in the data folder.</summary>
public sealed class AcmeSettingsStore(string dataFolder, IDataProtectionProvider protection)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly IDataProtector _protector = protection.CreateProtector("Helios.AcmeAccount");

    private string Folder => Path.Combine(dataFolder, "acme");
    private string SettingsPath => Path.Combine(Folder, "settings.json");

    public AcmeSettings Read() => ReadFile(dataFolder);

    /// <summary>Whether automatic certificates are on, read before Helios has started, to decide which ports to open.</summary>
    public static bool IsEnabledAtStartup(string dataFolder) => ReadFile(dataFolder).Enabled;

    private static AcmeSettings ReadFile(string dataFolder)
    {
        var path = Path.Combine(dataFolder, "acme", "settings.json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AcmeSettings>(File.ReadAllText(path), Json) ?? new() : new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Update(Action<AcmeSettings> change)
    {
        lock (_gate)
        {
            var settings = Read();
            change(settings);
            Directory.CreateDirectory(Folder);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, Json));
        }
    }

    /// <summary>
    /// The account key for one Let's Encrypt server (the real one and the test one have separate accounts), or null before an account exists.
    /// <paramref name="kind"/> keeps the keys of the two clients apart (each writes its own key format).
    /// </summary>
    public string? ReadAccountKey(bool staging, string kind = "")
    {
        try
        {
            var path = AccountKeyPath(staging, kind);
            return File.Exists(path) ? _protector.Unprotect(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveAccountKey(bool staging, string pem, string kind = "")
    {
        Directory.CreateDirectory(Folder);
        var path = AccountKeyPath(staging, kind);
        File.WriteAllText(path, _protector.Protect(pem));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private string AccountKeyPath(bool staging, string kind) => Path.Combine(Folder, $"account{kind}{(staging ? "-test" : "")}.key");
}

/// <summary>The answers Let's Encrypt is waiting to fetch while it checks that the domain is ours: token to key authorization. Held in memory only.</summary>
public sealed class AcmeChallenges
{
    private readonly ConcurrentDictionary<string, string> _answers = new();
    public void Publish(string token, string keyAuthorization) => _answers[token] = keyAuthorization;
    public void Clear() => _answers.Clear();
    public string? Find(string token) => _answers.TryGetValue(token, out var answer) ? answer : null;
}

/// <summary>
/// What is asked of the certificate authority: a domain name or a public IP address (<see cref="Domain"/>), and any further addresses (<see cref="Also"/>),
/// such as this computer's public IPv6 address, which apps then use as their own address.
/// </summary>
public sealed record AcmeRequest(string Domain, string Email, bool UseStaging, IReadOnlyList<string>? Also = null)
{
    /// <summary>Every name and address the certificate must cover.</summary>
    public IReadOnlyList<string> Names => [Domain, .. Also ?? []];
}

/// <summary>What comes back: the certificate chain (leaf first) and the private key made for it, both PEM.</summary>
public sealed record AcmeCertificate(string ChainPem, string KeyPem);

/// <summary>A failure to get a certificate, in words an admin can act on.</summary>
public sealed class AcmeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Talks to the certificate authority. The real one is <see cref="CertesAcmeClient"/>; tests use a fake.</summary>
public interface IAcmeClient
{
    Task<AcmeCertificate> ObtainAsync(AcmeRequest request, AcmeChallenges challenges, CancellationToken ct);
}

public static partial class AcmeRules
{
    /// <summary>Renew a 90-day certificate when it has less than this long left.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    /// <summary>
    /// How long before expiry a certificate is renewed: 30 days, except for a short-lived certificate (under 10 days, such as Let's Encrypt's
    /// six-day IP address certificates), which is renewed at half its life, leaving the other half to retry.
    /// </summary>
    public static TimeSpan RenewalWindow(CertificateInfo certificate)
    {
        var life = certificate.NotAfter - certificate.NotBefore;
        return life >= TimeSpan.FromDays(10) ? RenewBefore : life / 2;
    }

    /// <summary>When this certificate will be renewed, roughly (the renewal check runs every few hours).</summary>
    public static DateTimeOffset RenewsAround(CertificateInfo certificate) => certificate.NotAfter - RenewalWindow(certificate);

    /// <summary>True when an automatic certificate has under a quarter of its life left (or under two days), which means renewals have been failing.</summary>
    public static bool CloseToExpiry(CertificateInfo certificate, DateTimeOffset now)
    {
        var left = certificate.NotAfter - now;
        var life = certificate.NotAfter - certificate.NotBefore;
        return left < life / 4 || left < TimeSpan.FromDays(2);
    }

    /// <summary>
    /// Checks and cleans what the admin typed: a public domain name, or a public IPv4 or IPv6 address. Returns an error in plain words, or null
    /// (and the cleaned address). Private, local, shared and documentation addresses are refused, because a public authority will not issue for them.
    /// </summary>
    public static string? CheckAddress(string? input, out string address)
    {
        address = (input ?? "").Trim().Trim('[', ']');
        if (System.Net.IPAddress.TryParse(address, out var ip) && (address.Contains('.') || address.Contains(':')))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            address = ip.ToString();
            return IsPublic(ip) ? null : "That is a private or local address. Let's Encrypt only issues certificates for a public domain name or this network's public IP address (the one the internet sees).";
        }
        return CheckDomain(input, out address);
    }

    /// <summary>True for an address that is routed on the public internet: not loopback, private, link-local, shared (CGNAT), multicast, documentation or reserved.</summary>
    public static bool IsPublic(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any) || ip.Equals(System.Net.IPAddress.IPv6None)) return false;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224                               // this network, private, loopback, multicast and reserved
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)                                             // shared address space (CGNAT)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)               // link-local, private
                || (b[0] == 192 && b[1] == 168) || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2))  // private, IETF, documentation
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))                                             // benchmarking
                || (b[0] == 198 && b[1] == 51 && b[2] == 100) || (b[0] == 203 && b[1] == 0 && b[2] == 113)); // documentation
        }
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal) return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false;                       // 2001:db8::/32, documentation
        return (b[0] & 0xE0) == 0x20;                                                                          // 2000::/3, global unicast
    }

    [GeneratedRegex("^(?=.{4,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$")]
    private static partial Regex HostName();

    [GeneratedRegex("^[^@\\s]+@[^@\\s]+\\.[^@\\s]+$")]
    private static partial Regex EmailAddress();

    /// <summary>Checks and cleans the domain. Returns an error in plain words, or null (and the lower-cased domain).</summary>
    public static string? CheckDomain(string? input, out string domain)
    {
        domain = (input ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (domain.Length == 0) return "Enter the domain name that points at this host, such as play.example.com.";
        if (domain.Contains("://") || domain.Contains('/') || domain.Contains(':')) return "Enter just the domain name, without https:// or a port.";
        if (domain.StartsWith("*.")) return "Wildcard domains are not supported. Enter the exact name people will use.";
        if (!HostName().IsMatch(domain)) return "That doesn't look like a public domain name. It needs a name like play.example.com (an IP address won't work).";
        if (domain.EndsWith(".local") || domain.EndsWith(".lan") || domain.EndsWith(".internal") || domain.EndsWith(".home") || domain.EndsWith(".localhost"))
            return "Let's Encrypt only issues certificates for public domain names, not ones that end in .local, .lan, .home or .internal.";
        return null;
    }

    public static string? CheckEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) || EmailAddress().IsMatch(email.Trim()) ? null : "That doesn't look like an email address.";

    /// <summary>True when an automatic certificate should be renewed now: it came from here and is inside its <see cref="RenewalWindow"/>.</summary>
    public static bool ShouldRenew(AcmeSettings settings, CertificateInfo? installed, DateTimeOffset now) =>
        settings.Enabled && settings.CertificateIsAutomatic && installed is not null && installed.NotAfter - now < RenewalWindow(installed);
}
