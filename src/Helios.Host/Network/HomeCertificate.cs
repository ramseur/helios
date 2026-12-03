// SPDX-License-Identifier: BUSL-1.1
using System.Formats.Asn1;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Helios.Domain;
using Microsoft.AspNetCore.DataProtection;

namespace Helios.Host.Network;

/// <summary>What an admin is shown about the home network authority. Never includes its private key.</summary>
public sealed record AuthorityInfo(string Subject, DateTimeOffset NotAfter, string Fingerprint, IReadOnlyList<string> AllowedNames);

/// <summary>
/// A certificate authority of Helios's own, for people with no domain name. The admin installs its certificate once on each device that will play;
/// after that the devices trust the HTTPS certificate Helios makes for the PC's name and addresses. Because trusting an authority means trusting what it
/// signs, this one is limited by a name constraint to private addresses and local names: even if its key were stolen it could not vouch for a public site.
/// The key never leaves the data folder and is protected like the session keys.
/// </summary>
public sealed class HomeCertificateService
{
    /// <summary>Server certificates are valid for 396 days (397 with the day it is back-dated), under the 398 days iPhones and Macs accept without complaint.</summary>
    public const int ServerDays = 396;
    public const int AuthorityDays = 3650;

    private static readonly string[] AlwaysAllowedNames = ["localhost", ".local", ".lan", ".home", ".home.arpa", ".internal"];

    // 127/8, 10/8, 172.16/12, 192.168/16, 169.254/16, ::1/128, fc00::/7, fe80::/10
    private static readonly (string Address, int Prefix)[] AllowedRanges =
        [("127.0.0.0", 8), ("10.0.0.0", 8), ("172.16.0.0", 12), ("192.168.0.0", 16), ("169.254.0.0", 16), ("::1", 128), ("fc00::", 7), ("fe80::", 10)];

    private readonly string _folder;
    private readonly IDataProtector _protector;
    private readonly CertificateStore _certificates;
    private readonly NetworkSettingsStore _settings;
    private readonly Helios.Host.Audit.AuditLog _audit;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public HomeCertificateService(string dataFolder, IDataProtectionProvider protection, CertificateStore certificates, NetworkSettingsStore settings, Helios.Host.Audit.AuditLog audit, TimeProvider clock)
    {
        _folder = Path.Combine(dataFolder, "certs");
        _protector = protection.CreateProtector("Helios.HomeAuthority");
        _certificates = certificates;
        _settings = settings;
        _audit = audit;
        _clock = clock;
    }

    private string PfxPath => Path.Combine(_folder, "home-authority.pfx");
    private string PasswordPath => Path.Combine(_folder, "home-authority.pass");

    public bool Exists => File.Exists(PfxPath) && File.Exists(PasswordPath);

    /// <summary>The names and addresses a first certificate would sensibly cover: this PC's name, localhost, and its addresses on the home network.</summary>
    public static IReadOnlyList<string> SuggestedNames()
    {
        var names = new List<string> { Environment.MachineName.ToLowerInvariant(), "localhost" };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                foreach (var address in nic.GetIPProperties().UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsAllowedAddress(a)))
                    names.Add(address.ToString());
        }
        catch (NetworkInformationException) { /* no list of addresses available; the admin types them */ }

        return names.Distinct().ToList();
    }

    public AuthorityInfo? Describe()
    {
        using var authority = Load();
        return authority is null ? null : new AuthorityInfo(authority.Subject, authority.NotAfter, Convert.ToHexString(authority.GetCertHash(HashAlgorithmName.SHA256)), AllowedNamesFor(authority));
    }

    /// <summary>The authority's public certificate (never its key), as the file an admin copies to each device.</summary>
    public string? AuthorityPem()
    {
        using var authority = Load();
        return authority?.ExportCertificatePem();
    }

    /// <summary>
    /// Creates the authority if there is none, makes a server certificate for <paramref name="names"/>, and installs it. Returns an error in plain words, or null.
    /// <paramref name="extraAllowed"/> widens what a NEW authority may sign (other local names); it cannot change an existing one.
    /// </summary>
    public string? Issue(IReadOnlyList<string> names, IReadOnlyList<string>? extraAllowed = null)
    {
        var cleaned = names.Select(n => n.Trim().ToLowerInvariant()).Where(n => n.Length > 0).Distinct().ToList();
        if (cleaned.Count == 0) return "Enter at least one name or address for this PC.";
        if (cleaned.Count > 20) return "That is more names than one certificate should carry.";

        lock (_gate)
        {
            X509Certificate2? authority = null;
            try
            {
                authority = Load();
                if (authority is null) authority = CreateAuthority(cleaned, extraAllowed ?? []);

                var allowed = AllowedNamesFor(authority);
                foreach (var name in cleaned)
                {
                    var problem = Covered(name, allowed);
                    if (problem is not null) return problem;
                }

                var issued = IssueServer(authority, cleaned);
                var error = _certificates.InstallIssued(issued.ChainPem, issued.KeyPem);
                if (error is not null) return error;

                _settings.Update(s => { s.HomeCertificateInUse = true; s.HomeNames = cleaned; });
                return null;
            }
            catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
            {
                return "The certificate could not be made: " + e.Message;
            }
            finally
            {
                authority?.Dispose();
            }
        }
    }

    /// <summary>Deletes the authority. Every device that trusted it must be given the new one. The installed certificate stays until replaced.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            foreach (var path in new[] { PfxPath, PasswordPath })
            {
                try { File.Delete(path); }
                catch (IOException) { /* the next Issue will fail to read it and say so */ }
            }

            _settings.Update(s => { s.HomeCertificateInUse = false; });
        }
    }

    /// <summary>Renews the server certificate when it has under 30 days left. Called by the renewal service; returns what happened, or null if nothing was due.</summary>
    public async Task<string?> RenewIfDueAsync()
    {
        var current = _settings.Current;
        var info = _certificates.Describe();
        if (!current.HomeCertificateInUse || info is null || info.NotAfter - _clock.GetUtcNow() > RenewWindow) return null;

        var error = Issue(current.HomeNames);
        await (error is null
            ? _audit.OkAsync("Helios (automatic renewal)", AuditAreas.Settings, "Renewed the home network certificate", string.Join(", ", current.HomeNames))
            : _audit.BadAsync("Helios (automatic renewal)", AuditAreas.Settings, "Could not renew the home network certificate", error));
        return error ?? "Renewed.";
    }

    private static readonly TimeSpan RenewWindow = TimeSpan.FromDays(30);

    // ----------------------------------------------------------------- the authority

    private X509Certificate2? Load()
    {
        try
        {
            if (!Exists) return null;
            var password = _protector.Unprotect(File.ReadAllText(PasswordPath));
            return X509CertificateLoader.LoadPkcs12FromFile(PfxPath, password, X509KeyStorageFlags.Exportable);
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private X509Certificate2 CreateAuthority(IReadOnlyList<string> names, IReadOnlyList<string> extraAllowed)
    {
        var dns = AlwaysAllowedNames.Concat(extraAllowed.Select(n => n.Trim().ToLowerInvariant()).Where(n => n.Length > 0)).Concat(names.Where(n => !IPAddress.TryParse(n, out _))).Distinct().ToList();

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=Helios home network authority ({Environment.MachineName})", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(NameConstraints(dns));

        var now = _clock.GetUtcNow();
        using var made = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(AuthorityDays));

        var password = RandomNumberGenerator.GetHexString(48);
        var pfx = made.Export(X509ContentType.Pfx, password);
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(PfxPath, pfx);
        File.WriteAllText(PasswordPath, _protector.Protect(password));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(PfxPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(PasswordPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.Exportable);
    }

    private IssuedPair IssueServer(X509Certificate2 authority, IReadOnlyList<string> names)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={names[0]}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true)); // server authentication
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));

        var alt = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var ip)) alt.AddIpAddress(ip);
            else alt.AddDnsName(name);
        }

        request.CertificateExtensions.Add(alt.Build());

        var now = _clock.GetUtcNow();
        using var leaf = request.Create(authority, now.AddDays(-1), now.AddDays(ServerDays), RandomNumberGenerator.GetBytes(16));
        return new IssuedPair(leaf.ExportCertificatePem() + "\n" + authority.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    private sealed record IssuedPair(string ChainPem, string KeyPem);

    // ----------------------------------------------------------------- what the authority may sign

    /// <summary>The name constraint: only these local names, and only addresses in the private ranges.</summary>
    private static X509Extension NameConstraints(IReadOnlyList<string> dnsNames)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0))) // permittedSubtrees
            {
                foreach (var name in dnsNames)
                    using (writer.PushSequence())
                        writer.WriteCharacterString(UniversalTagNumber.IA5String, name, new Asn1Tag(TagClass.ContextSpecific, 2)); // dNSName

                foreach (var (address, prefix) in AllowedRanges)
                    using (writer.PushSequence())
                    {
                        var bytes = IPAddress.Parse(address).GetAddressBytes();
                        var mask = new byte[bytes.Length];
                        for (var bit = 0; bit < prefix; bit++) mask[bit / 8] |= (byte)(0x80 >> (bit % 8));
                        writer.WriteOctetString([.. bytes, .. mask], new Asn1Tag(TagClass.ContextSpecific, 7)); // iPAddress: address then mask
                    }
            }
        }

        return new X509Extension(new Oid("2.5.29.30"), writer.Encode(), critical: true);
    }

    /// <summary>The constraint written back out as plain names, read from the authority's own certificate.</summary>
    private static IReadOnlyList<string> AllowedNamesFor(X509Certificate2 authority)
    {
        var names = new List<string>();
        var extension = authority.Extensions.OfType<X509Extension>().FirstOrDefault(e => e.Oid?.Value == "2.5.29.30");
        if (extension is null) return names;

        var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER);
        var sequence = reader.ReadSequence();
        var permitted = sequence.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0));
        while (permitted.HasData)
        {
            var subtree = permitted.ReadSequence();
            if (subtree.PeekTag().TagValue == 2) names.Add(subtree.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 2)));
        }

        return names;
    }

    /// <summary>Whether the authority may sign a certificate for this name or address. Returns an error in plain words, or null.</summary>
    private static string? Covered(string name, IReadOnlyList<string> allowedNames)
    {
        if (IPAddress.TryParse(name, out var ip))
            return IsAllowedAddress(ip) ? null : $"{name} is not a private network address. The home network authority only signs for addresses such as 192.168.x.x, 10.x.x.x and 172.16-31.x.x.";

        foreach (var allowed in allowedNames)
        {
            if (allowed.StartsWith('.') ? name.EndsWith(allowed, StringComparison.Ordinal) : name == allowed) return null;
        }

        return $"{name} is outside what this authority is limited to (this PC's name, localhost, and names ending in .local, .lan, .home, .home.arpa or .internal). Use one of those, or make a new authority that allows it (every device must then trust the new one).";
    }

    public static bool IsAllowedAddress(IPAddress address)
    {
        address = ProxyRange.Normalize(address);
        foreach (var (text, prefix) in AllowedRanges)
            if (new ProxyRange(IPAddress.Parse(text), prefix).Contains(address)) return true;
        return false;
    }
}
