// SPDX-License-Identifier: BUSL-1.1
using System.Net;

namespace Helios.Host.Audit;

/// <summary>An address as an admin would want to read it in the audit log. The address itself is still what the connection (or a trusted proxy) said it was.</summary>
public static class ClientAddress
{
    /// <summary>"this computer (localhost)" for the machine Helios runs on, a plain IPv4 address when it arrived in IPv6 form (::ffff:192.168.1.20), otherwise the address without any zone suffix.</summary>
    public static string Describe(IPAddress? address)
    {
        if (address is null) return "an unknown address";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return "this computer (localhost)";
        var text = address.ToString();
        var zone = text.IndexOf('%');
        return zone >= 0 ? text[..zone] : text;
    }
}
