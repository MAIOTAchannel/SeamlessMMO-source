using LiteNetLib;
using GatewayServer;
using Xunit;

namespace GatewayServer.Tests;

/// <summary>
/// Gateway 用 NetManager の初期化保証テスト（#24 再発防止）。
/// LiteNetLib の EnableStatistics が false だと、パケット損失統計が常に 0 になり
/// SLO 違反を見逃すため、生成時に必ず true に設定されていることを保証する。
/// </summary>
public class GatewayNetManagerFactoryTests
{
    [Fact]
    public void Create_EnablesStatistics_AndSetsChannelCount()
    {
        var listener = new EventBasedNetListener();
        NetManager net = GatewayNetManagerFactory.Create(listener);

        Assert.True(net.EnableStatistics, "EnableStatistics must be true for packet loss measurement to work");
        Assert.Equal(NetChannels.Count, net.ChannelsCount);
        Assert.Equal(0, net.MtuOverride);
    }

    [Fact]
    public void CreateZoneEvent_ConfiguresDedicatedChannelAndFixedMtuBeforeStart()
    {
        var listener = new EventBasedNetListener();
        var policy = new Seamless.Networking.BoundedEventChannelPolicy(
            new Seamless.Networking.BoundedEventChannelCapacity(2, 3),
            Seamless.Networking.BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>());

        NetManager net = GatewayNetManagerFactory.CreateZoneEvent(listener, policy);

        Assert.True(net.EnableStatistics);
        Assert.Equal(NetChannels.ZonePeerCount, net.ChannelsCount);
        Assert.False(net.MtuDiscovery);
        Assert.Equal(0, net.MtuOverride);
    }
}
