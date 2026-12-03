// SPDX-License-Identifier: BUSL-1.1
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace Helios.Host;

/// <summary>The HTTPS port, and whether it is open now (Helios opens it while running whenever a certificate is installed; see <see cref="Network.LivePorts"/>).</summary>
public sealed record HttpsOptions(int Port, bool Listening = false)
{
    public bool Listening { get; set; } = Listening;
}

/// <summary>What an admin is shown about the installed certificate. Never includes the private key.</summary>
public sealed record CertificateInfo(string Subject, string Issuer, DateTimeOffset NotBefore, DateTimeOffset NotAfter, string Thumbprint, IReadOnlyList<string> Names, bool SelfSigned)
{
    public bool Expired(DateTimeOffset now) => now > NotAfter;
    public bool ExpiresSoon(DateTimeOffset now) => !Expired(now) && NotAfter - now < TimeSpan.FromDays(21);
}

/// <summary>
/// The certificate Helios serves HTTPS with, managed from Admin > Security instead of configuration files. It is stored in the data folder
/// as a PFX (the certificate, its intermediate certificates, and its private key) with a random password, and that password is kept protected by the
/// same data protection keys as the session cookies. The private key is never shown or sent anywhere. The certificate can be replaced while Helios runs.
/// </summary>
public sealed class CertificateStore
{
    private readonly string _folder;
    private readonly IDataProtector _protector;
    private volatile X509Certificate2? _current;
    private volatile SslStreamCertificateContext? _context;

    public CertificateStore(string dataFolder, IDataProtectionProvider protection)
    {
        _folder = Path.Combine(dataFolder, "certs");
        _protector = protection.CreateProtector("Helios.HttpsCertificate");
        Load();
    }

    private string PfxPath => Path.Combine(_folder, "https.pfx");
    private string PasswordPath => Path.Combine(_folder, "https.pass");

    /// <summary>The certificate being served (without its chain), or null when none is installed.</summary>
    public X509Certificate2? Current => _current;

    /// <summary>What a TLS handshake uses: the certificate with the intermediate certificates browsers need to trust it. Null when none is installed.</summary>
    public SslStreamCertificateContext? Context => _context;

    public CertificateInfo? Describe() => _current is { } c ? Describe(c) : null;

    private void Load()
    {
        try
        {
            if (!File.Exists(PfxPath) || !File.Exists(PasswordPath)) return;
            var password = _protector.Unprotect(File.ReadAllText(PasswordPath));
            Use(X509CertificateLoader.LoadPkcs12CollectionFromFile(PfxPath, password));
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _current = null; // unreadable (for example a restored backup made on another machine): the admin installs it again
            _context = null;
        }
    }

    /// <summary>
    /// Installs a certificate from an uploaded file: a PFX/P12 (with its password), or a PEM certificate (with any intermediate certificates after it)
    /// and its PEM private key. Returns an error in plain words, or null on success.
    /// </summary>
    public string? Install(byte[] certificate, byte[]? key, string? password)
    {
        X509Certificate2Collection all;
        try
        {
            all = Parse(certificate, key, password);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return key is null
                ? "That file could not be read as a certificate. Use a .pfx/.p12 file with its password, or a PEM certificate together with its private key file."
                : "The certificate and key files could not be read together. Check that the key belongs to that certificate and is not password protected.";
        }

        var leaf = all.OfType<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey);
        if (leaf is null) return "That certificate has no private key, so it cannot be used. Upload the .pfx file, or the certificate together with its private key.";
        var now = DateTimeOffset.UtcNow;
        if (now > leaf.NotAfter) return $"That certificate expired on {leaf.NotAfter:yyyy-MM-dd}.";
        if (now < leaf.NotBefore) return $"That certificate is not valid until {leaf.NotBefore:yyyy-MM-dd}.";

        try
        {
            Save(all);
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return "The certificate could not be saved: " + e.Message;
        }

        return null;
    }

    /// <summary>Installs a certificate and chain that a certificate authority issued (both PEM), as automatic certificates do.</summary>
    public string? InstallIssued(string chainPem, string keyPem) =>
        Install(System.Text.Encoding.UTF8.GetBytes(chainPem), System.Text.Encoding.UTF8.GetBytes(keyPem), null);

    private void Save(X509Certificate2Collection all)
    {
        // Re-save it with a password only this host can read, so an uploaded password is not kept.
        var stored = RandomNumberGenerator.GetHexString(48);
        var pfx = all.Export(X509ContentType.Pfx, stored)!;
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(PfxPath, pfx);
        File.WriteAllText(PasswordPath, _protector.Protect(stored));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(PfxPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(PasswordPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Use(X509CertificateLoader.LoadPkcs12Collection(pfx, stored));
    }

    private void Use(X509Certificate2Collection all)
    {
        var leaf = all.OfType<X509Certificate2>().First(c => c.HasPrivateKey);
        var others = new X509Certificate2Collection();
        foreach (var c in all.OfType<X509Certificate2>().Where(c => !ReferenceEquals(c, leaf))) others.Add(c);
        // If this computer cannot assemble the chain at all (Windows' own trust lookup can fail outright), the certificate is still saved and
        // served on its own; browsers that need the intermediate certificates then fetch them or warn. Failing to install a good certificate is worse.
        _context = RetryChainBuildOrNull(() => SslStreamCertificateContext.Create(leaf, others, offline: true));
        IntermediateCount = others.Count;
        _current = leaf;
    }

    /// <summary>True when the certificate's chain was assembled; false when this computer could not, so only the certificate itself is sent.</summary>
    public bool ChainAssembled => _current is null || _context is not null;

    /// <summary>How many certificates besides the server's own were saved with it (the issuing authority's, for a chain from a certificate authority).</summary>
    public int IntermediateCount { get; private set; }

    /// <summary>Like <see cref="RetryChainBuild{T}"/> but gives null instead of an error when every attempt fails.</summary>
    public static T? RetryChainBuildOrNull<T>(Func<T> build, int attempts = 8, int delayMilliseconds = 250) where T : class
    {
        try { return RetryChainBuild(build, attempts, delayMilliseconds); }
        catch (CryptographicException) { return null; }
    }

    /// <summary>
    /// Windows can fail the first chain builds in a process with "An unknown chain building error occurred" while it looks up trusted
    /// roots over a slow or blocked internet connection (a home server often has one); a later attempt succeeds, measured here at about
    /// 1.3 seconds. Keep trying for up to about 15 seconds before giving up, so installing a good certificate does not fail by chance.
    /// </summary>
    public static T RetryChainBuild<T>(Func<T> build, int attempts = 60, int delayMilliseconds = 250)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return build();
            }
            catch (CryptographicException) when (attempt < attempts)
            {
                Thread.Sleep(delayMilliseconds);
            }
        }
    }

    /// <summary>Forgets the certificate and deletes its files. Refresh the live ports afterwards to close the HTTPS ports.</summary>
    public void Remove()
    {
        _current = null;
        _context = null;
        foreach (var path in new[] { PfxPath, PasswordPath })
        {
            try { File.Delete(path); }
            catch (IOException) { /* still in use; the next restart will not load it without its password file */ }
        }
    }

    private static X509Certificate2Collection Parse(byte[] certificate, byte[]? key, string? password)
    {
        if (key is not null)
        {
            var certText = System.Text.Encoding.UTF8.GetString(certificate);
            var keyText = System.Text.Encoding.UTF8.GetString(key);
            var chain = new X509Certificate2Collection();
            chain.ImportFromPem(certText);
            if (chain.Count == 0) throw new CryptographicException("No certificate found.");

            // The first certificate in the file is the server's own; any after it are intermediates. Windows needs the key re-loaded from a PFX before TLS can use it.
            using var withKey = X509Certificate2.CreateFromPem(certText, keyText);
            var all = new X509Certificate2Collection { X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable) };
            for (var i = 1; i < chain.Count; i++) all.Add(chain[i]);
            return all;
        }

        return X509CertificateLoader.LoadPkcs12Collection(certificate, string.IsNullOrEmpty(password) ? null : password, X509KeyStorageFlags.Exportable);
    }

    private static CertificateInfo Describe(X509Certificate2 c)
    {
        var names = new List<string>();
        foreach (var extension in c.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            names.AddRange(extension.EnumerateDnsNames());
            names.AddRange(extension.EnumerateIPAddresses().Select(a => a.ToString()));
        }

        if (names.Count == 0) names.Add(c.GetNameInfo(X509NameType.SimpleName, false));
        return new CertificateInfo(c.Subject, c.Issuer, c.NotBefore, c.NotAfter, c.Thumbprint, names, c.Subject == c.Issuer);
    }
}
