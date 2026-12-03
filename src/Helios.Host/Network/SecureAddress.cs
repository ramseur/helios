// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Sockets;
using Helios.Host.Acme;
using Helios.Host.Library;

namespace Helios.Host.Network;

/// <summary>
/// The secure address other devices use to open Helios, and where apps open for them: what the Security page shows in its status box and the
/// device check page checks.
/// </summary>
public static class SecureAddress
{
    /// <summary>
    /// The host people type: the address automatic certificates are for, else the first name on the installed certificate that is not this PC's own
    /// (localhost, 127.0.0.1), else the host this page was opened at. An IPv6 address comes in brackets.
    /// </summary>
    public static string Host(CertificateInfo? certificate, AcmeSettings automatic, HttpRequest request)
    {
        if (automatic.Enabled && automatic.CertificateIsAutomatic && automatic.Domain.Length > 0) return Bracketed(automatic.Domain);
        var name = certificate?.Names.FirstOrDefault(n => !n.StartsWith("*.", StringComparison.Ordinal) && !HostCheckMiddleware.IsThisPc(n));
        return name is not null ? Bracketed(name) : request.Host.Host;
    }

    public static string Url(string host, int port) => port == 443 ? $"https://{host}" : $"https://{host}:{port}";

    /// <summary>Where apps open for someone who signed in at <paramref name="host"/> over HTTPS: the first app port on another address on the certificate, or on the same host.</summary>
    public static (string? Origin, bool OwnHost) Apps(string host, int port, CertificateInfo? certificate, AppOriginOptions options, PortRange? range)
    {
        var visit = new DefaultHttpContext().Request;
        visit.Scheme = "https";
        visit.Host = HostString.FromUriComponent(port == 443 ? host : $"{host}:{port}");
        var other = string.IsNullOrWhiteSpace(options.Host) ? AppAddress.OtherAddress(visit, certificate?.Names ?? []) : null;
        var origin = AppAddress.For(visit, options, range, range is null ? null : 0, other);
        var ownHost = origin is not null && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && !string.Equals(uri.Host, visit.Host.Host, StringComparison.OrdinalIgnoreCase);
        return (origin, ownHost);
    }

    private static string Bracketed(string name) =>
        IPAddress.TryParse(name, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 && !name.StartsWith('[') ? $"[{name}]" : name;
}
