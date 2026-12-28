using System.Collections.Generic;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// クライアント側のパーティ状態保持（ガント 51 番）とパケット往復を検証するテスト。
/// 編成ルールそのものは backend/gateway/GatewayServer.Tests/PartyServiceTests.cs で固定しているため、
/// ここでは「サーバーが送ってきた値をそのまま反映できているか」だけを見る。
/// </summary>
[TestFixture]
public class ClientPartySystemTests
{
    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
    }

    [Test]
    public void PartyState_SizesTheMemberListAndKeepsIdentity()
    {
        ClientPartySystem system = CreateSystem();

        SendState(system, "party-1", "a", memberCount: 2);

        Assert.AreEqual("party-1", system.PartyId);
        Assert.AreEqual("a", system.LeaderUserId);
        Assert.AreEqual(2, system.Members.Count);
        Assert.IsTrue(system.HasParty);
    }

    [Test]
    public void PartyMemberState_FillsTheMatchingIndexIncludingZoneName()
    {
        ClientPartySystem system = CreateSystem();
        SendState(system, "party-1", "a", memberCount: 2);

        SendMember(system, "party-1", 1, "b", "Zone_2", isLeader: false, isOnline: true);

        ClientPartyMember member = system.Members[1];
        Assert.AreEqual("b", member.UserId);
        Assert.AreEqual("Zone_2", member.ZoneName);
        Assert.IsFalse(member.IsLeader);
        Assert.IsTrue(member.IsOnline);
    }

    [Test]
    public void PartyMemberState_IgnoresStaleDeliveriesFromAnotherParty()
    {
        ClientPartySystem system = CreateSystem();
        SendState(system, "party-1", "a", memberCount: 1);

        SendMember(system, "party-OLD", 0, "zzz", "Zone_9", isLeader: true, isOnline: true);

        Assert.AreNotEqual("zzz", system.Members[0].UserId);
    }

    [Test]
    public void PartyState_WithZeroMembersClearsEverything()
    {
        ClientPartySystem system = CreateSystem();
        SendState(system, "party-1", "a", memberCount: 2);
        SendMember(system, "party-1", 0, "a", "Zone_Default", isLeader: true, isOnline: true);

        SendState(system, "party-1", string.Empty, memberCount: 0);

        Assert.IsFalse(system.HasParty);
        Assert.AreEqual(string.Empty, system.PartyId);
        Assert.AreEqual(string.Empty, system.LeaderUserId);
        Assert.AreEqual(0, system.Members.Count);
    }

    [Test]
    public void Invite_IsStoredAndClearedOnResponse()
    {
        ClientPartySystem system = CreateSystem();

        Invoke(system, "OnPartyInvite", new PartyInvitePacket
        {
            PartyId = "party-7",
            FromUserId = "a",
            ExpiresInSec = 60,
        });

        Assert.AreEqual("party-7", system.PendingInvitePartyId);
        Assert.AreEqual("a", system.PendingInviteFromUserId);

        // Gateway 未接続でも手元の招待は消える（結果は編成の配信で確定する）。
        system.RespondToInvite(accept: false);

        Assert.AreEqual(string.Empty, system.PendingInvitePartyId);
    }

    [Test]
    public void Candidates_AreSizedByCountAndFilledByIndex()
    {
        ClientPartySystem system = CreateSystem();

        SendCandidate(system, index: 0, count: 2, userId: "b", zoneName: "Zone_Default");
        SendCandidate(system, index: 1, count: 2, userId: "c", zoneName: "Zone_2");

        Assert.AreEqual(2, system.Candidates.Count);
        Assert.AreEqual("b", system.Candidates[0].UserId);
        Assert.AreEqual("Zone_2", system.Candidates[1].ZoneName);
    }

    [Test]
    public void Candidates_AreClearedByTheEmptyMarkerPacket()
    {
        ClientPartySystem system = CreateSystem();
        SendCandidate(system, 0, 1, "b", "Zone_Default");

        // CandidateIndex = -1 / CandidateCount = 0 は「候補なし」を伝えるだけのパケット。
        SendCandidate(system, index: -1, count: 0, userId: string.Empty, zoneName: string.Empty);

        Assert.AreEqual(0, system.Candidates.Count);
    }

    [Test]
    public void PartyChanged_FiresOnEveryDelivery()
    {
        ClientPartySystem system = CreateSystem();
        int changes = 0;
        system.PartyChanged += () => changes++;

        SendState(system, "party-1", "a", memberCount: 1);
        SendMember(system, "party-1", 0, "a", "Zone_Default", true, true);
        SendCandidate(system, 0, 1, "b", "Zone_Default");

        Assert.AreEqual(3, changes);
    }

    // -------------------------------------------------------------------------
    // パケットの往復変換
    // -------------------------------------------------------------------------

    [Test]
    public void PartyStatePacket_RoundTrips_AllFields()
    {
        var packet = new PartyStatePacket { PartyId = "party-1", LeaderUserId = "a", MemberCount = 3 };

        PartyStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.PartyId, received.PartyId);
        Assert.AreEqual(packet.LeaderUserId, received.LeaderUserId);
        Assert.AreEqual(packet.MemberCount, received.MemberCount);
    }

    [Test]
    public void PartyMemberStatePacket_RoundTrips_AllFields()
    {
        var packet = new PartyMemberStatePacket
        {
            PartyId = "party-1",
            MemberIndex = 2,
            UserId = "c",
            ZoneName = "Zone_2",
            IsLeader = true,
            IsOnline = false,
        };

        PartyMemberStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.PartyId, received.PartyId);
        Assert.AreEqual(packet.MemberIndex, received.MemberIndex);
        Assert.AreEqual(packet.UserId, received.UserId);
        Assert.AreEqual(packet.ZoneName, received.ZoneName);
        Assert.AreEqual(packet.IsLeader, received.IsLeader);
        Assert.AreEqual(packet.IsOnline, received.IsOnline);
    }

    [Test]
    public void PartyInviteAndCandidatePackets_RoundTrip_AllFields()
    {
        PartyInvitePacket invite = RoundTrip(new PartyInvitePacket
        {
            PartyId = "party-1",
            FromUserId = "a",
            ExpiresInSec = 60,
        });
        Assert.AreEqual("party-1", invite.PartyId);
        Assert.AreEqual("a", invite.FromUserId);
        Assert.AreEqual(60, invite.ExpiresInSec);

        PartyCandidatePacket candidate = RoundTrip(new PartyCandidatePacket
        {
            CandidateIndex = 1,
            CandidateCount = 4,
            UserId = "d",
            ZoneName = "Zone_Default",
        });
        Assert.AreEqual(1, candidate.CandidateIndex);
        Assert.AreEqual(4, candidate.CandidateCount);
        Assert.AreEqual("d", candidate.UserId);
        Assert.AreEqual("Zone_Default", candidate.ZoneName);
    }

    [Test]
    public void PartyRequestPackets_RoundTrip()
    {
        Assert.AreEqual("b", RoundTrip(new PartyInviteRequestPacket { TargetUserId = "b" }).TargetUserId);
        Assert.AreEqual("c", RoundTrip(new PartyKickRequestPacket { TargetUserId = "c" }).TargetUserId);

        PartyInviteResponsePacket response = RoundTrip(new PartyInviteResponsePacket
        {
            PartyId = "party-1",
            Accept = true,
        });
        Assert.AreEqual("party-1", response.PartyId);
        Assert.IsTrue(response.Accept);

        Assert.IsNotNull(RoundTrip(new PartyLeaveRequestPacket()));
        Assert.IsNotNull(RoundTrip(new PartyCandidateRequestPacket()));
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private ClientPartySystem CreateSystem()
    {
        var obj = new GameObject("ClientPartySystem");
        _createdObjects.Add(obj);
        return obj.AddComponent<ClientPartySystem>();
    }

    private static void SendState(ClientPartySystem system, string partyId, string leaderUserId, int memberCount)
    {
        Invoke(system, "OnPartyState", new PartyStatePacket
        {
            PartyId = partyId,
            LeaderUserId = leaderUserId,
            MemberCount = memberCount,
        });
    }

    private static void SendMember(
        ClientPartySystem system,
        string partyId,
        int index,
        string userId,
        string zoneName,
        bool isLeader,
        bool isOnline)
    {
        Invoke(system, "OnPartyMemberState", new PartyMemberStatePacket
        {
            PartyId = partyId,
            MemberIndex = index,
            UserId = userId,
            ZoneName = zoneName,
            IsLeader = isLeader,
            IsOnline = isOnline,
        });
    }

    private static void SendCandidate(ClientPartySystem system, int index, int count, string userId, string zoneName)
    {
        Invoke(system, "OnPartyCandidate", new PartyCandidatePacket
        {
            CandidateIndex = index,
            CandidateCount = count,
            UserId = userId,
            ZoneName = zoneName,
        });
    }

    private static void Invoke(ClientPartySystem system, string methodName, object packet)
    {
        MethodInfo method = typeof(ClientPartySystem).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, $"{methodName} が見つかりません。");
        method.Invoke(system, new[] { packet });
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
