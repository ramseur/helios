// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Helios.Host.Acme;

namespace Helios.Host.Network;

/// <summary>The public addresses this computer has itself (not the router's), which Helios can put on its certificate as a second address for apps.</summary>
public interface IPublicAddresses
{
    /// <summary>A public IPv6 address of this computer, or null when it has none.</summary>
    IPAddress? Ipv6();

    /// <summary>This computer's address on the home network (a private IPv4 address), for the router's port forwarding, or null.</summary>
    IPAddress? LanIpv4();
}

/// <summary>
/// Reads the network adapters. With IPv6 there is no address translation, so the address on the adapter is the one the internet sees. Of the public
/// ones, the address that stays valid longest is chosen: Windows also gives out short-lived "temporary" addresses for outgoing connections, which
/// change every day. Tunnels (Teredo, 6to4) are skipped: they are not reachable the way a real address is.
/// </summary>
public sealed class SystemPublicAddresses : IPublicAddresses
{
    public IPAddress? Ipv6()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && IsUsable(a.Address))
                .OrderByDescending(a => OperatingSystem.IsWindows() ? a.AddressValidLifetime : 0) // elsewhere the first public one
                .Select(a => a.Address)
                .FirstOrDefault();
        }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>The private IPv4 address of an adapter that has a default gateway (so the one the router knows), or null.</summary>
    public IPAddress? LanIpv4()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !AcmeRules.IsPublic(a) && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal));
        }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>A public IPv6 address that is not a tunnel: Teredo (2001:0::/32) and 6to4 (2002::/16) are left out.</summary>
    public static bool IsUsable(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetworkV6 || !AcmeRules.IsPublic(ip)) return false;
        var b = ip.GetAddressBytes();
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0) return false; // Teredo
        if (b[0] == 0x20 && b[1] == 0x02) return false;                            // 6to4
        return true;
    }
}
