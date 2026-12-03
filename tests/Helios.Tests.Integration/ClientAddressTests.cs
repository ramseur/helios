// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Host.Audit;

namespace Helios.Tests.Integration;

/// <summary>How a visitor's address reads in the audit log's sign-in entries.</summary>
public sealed class ClientAddressTests
{
    [Theory]
    [InlineData("::1", "this computer (localhost)")]
    [InlineData("127.0.0.1", "this computer (localhost)")]
    [InlineData("::ffff:127.0.0.1", "this computer (localhost)")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData("::ffff:192.168.1.20", "192.168.1.20")]
    [InlineData("2001:db8::7", "2001:db8::7")]
    [InlineData("fe80::1%12", "fe80::1")]
    public void An_address_is_shown_the_way_an_admin_would_read_it(string address, string expected) =>
        Assert.Equal(expected, ClientAddress.Describe(IPAddress.Parse(address)));

    [Fact]
    public void No_address_says_so_instead_of_leaving_a_gap() =>
        Assert.Equal("an unknown address", ClientAddress.Describe(null));
}
