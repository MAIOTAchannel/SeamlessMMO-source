using LiteNetLib.Utils;
using NUnit.Framework;

/// <summary>
/// クライアント側のギルド状態保持と、パケットの往復変換を検証するテスト。
///
/// 所属・勧誘のルールはサーバー側（backend/gateway/GatewayServer.Tests）で固定しているため、
/// ここでは「サーバーが送ってきた値をそのまま反映できているか」だけを見る。
/// </summary>
[TestFixture]
public class ClientGuildSystemTests
{
    // -------------------------------------------------------------------------
    // パケットの往復変換
    // -------------------------------------------------------------------------

    [Test]
    public void GuildStatePacket_RoundTrips_AllFields()
    {
        var packet = new GuildStatePacket
        {
            GuildId = "guild-1",
            Name = "テスト団",
            MasterUserId = "user-1",
            MemberCount = 3,
        };

        GuildStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.GuildId, received.GuildId);
        Assert.AreEqual(packet.Name, received.Name);
        Assert.AreEqual(packet.MasterUserId, received.MasterUserId);
        Assert.AreEqual(packet.MemberCount, received.MemberCount);
    }

    [Test]
    public void GuildMemberStatePacket_RoundTrips_AllFields()
    {
        var packet = new GuildMemberStatePacket
        {
            GuildId = "guild-1",
            MemberIndex = 2,
            UserId = "user-3",
            ZoneName = "Zone_2",
            IsMaster = true,
            IsOnline = false,
        };

        GuildMemberStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.GuildId, received.GuildId);
        Assert.AreEqual(packet.MemberIndex, received.MemberIndex);
        Assert.AreEqual(packet.UserId, received.UserId);
        Assert.AreEqual(packet.ZoneName, received.ZoneName);
        Assert.AreEqual(packet.IsMaster, received.IsMaster);
        Assert.AreEqual(packet.IsOnline, received.IsOnline);
    }

    [Test]
    public void GuildInvitePacket_RoundTrips_AllFields()
    {
        var packet = new GuildInvitePacket
        {
            GuildId = "guild-1",
            GuildName = "テスト団",
            FromUserId = "user-1",
            ExpiresInSec = 60,
        };

        GuildInvitePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.GuildId, received.GuildId);
        Assert.AreEqual(packet.GuildName, received.GuildName);
        Assert.AreEqual(packet.FromUserId, received.FromUserId);
        Assert.AreEqual(packet.ExpiresInSec, received.ExpiresInSec);
    }

    [Test]
    public void GuildCandidatePacket_RoundTrips_AllFields()
    {
        var packet = new GuildCandidatePacket
        {
            CandidateIndex = 1,
            CandidateCount = 4,
            UserId = "user-5",
            ZoneName = "Zone_Default",
        };

        GuildCandidatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.CandidateIndex, received.CandidateIndex);
        Assert.AreEqual(packet.CandidateCount, received.CandidateCount);
        Assert.AreEqual(packet.UserId, received.UserId);
        Assert.AreEqual(packet.ZoneName, received.ZoneName);
    }

    [Test]
    public void GuildRequestPackets_RoundTrip_TheirFields()
    {
        Assert.AreEqual("user-2", RoundTrip(new GuildInviteRequestPacket { TargetUserId = "user-2" }).TargetUserId);
        Assert.AreEqual("user-3", RoundTrip(new GuildKickRequestPacket { TargetUserId = "user-3" }).TargetUserId);

        var response = RoundTrip(new GuildInviteResponsePacket { GuildId = "guild-1", Accept = true });
        Assert.AreEqual("guild-1", response.GuildId);
        Assert.IsTrue(response.Accept);

        // 空のパケットも往復できること（設立・脱退・候補要求）。
        Assert.IsNotNull(RoundTrip(new GuildCreateRequestPacket()));
        Assert.IsNotNull(RoundTrip(new GuildLeaveRequestPacket()));
        Assert.IsNotNull(RoundTrip(new GuildCandidateRequestPacket()));
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();

        processor.Write(writer, packet);

        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;

        processor.SubscribeReusable<T>(h => { received = h; });
        processor.ReadAllPackets(reader);

        Assert.IsNotNull(received);
        return received;
    }
}
