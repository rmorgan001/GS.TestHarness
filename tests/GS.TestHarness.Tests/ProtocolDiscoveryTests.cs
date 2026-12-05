using System.Net;
using GS.TestHarness.Engine.Checks;

namespace GS.TestHarness.Tests;

public class ProtocolDiscoveryTests
{
    [Theory]
    [InlineData("192.168.1.35", "255.255.255.0", "192.168.1.255")]
    [InlineData("10.17.48.1", "255.255.0.0", "10.17.255.255")]
    public void Directed_broadcast_uses_the_network_mask(string address, string mask, string expected)
    {
        var result = ProtocolChecks.DirectedBroadcastAddress(IPAddress.Parse(address), IPAddress.Parse(mask));

        Assert.Equal(IPAddress.Parse(expected), result);
    }

    [Fact]
    public void IPv6_multicast_address_has_the_interface_scope()
    {
        var group = IPAddress.Parse("ff12::a1:9aca");

        var result = ProtocolChecks.ScopedIPv6MulticastAddress(group, 6);

        Assert.Equal(group.GetAddressBytes(), result.GetAddressBytes());
        Assert.Equal(6, result.ScopeId);
        Assert.Equal(0, group.ScopeId);
    }
}
