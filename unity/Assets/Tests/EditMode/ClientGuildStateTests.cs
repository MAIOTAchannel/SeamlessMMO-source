using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class ClientGuildStateTests
{
    private static readonly ClientGuildIdentity Identity = new("alice", "11111111-1111-1111-1111-111111111111");
    private const string SourceOperation = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    [Test]
    public void End_CommitsAtomicallyOnce_AndPartialEndLeavesLiveUnchanged()
    {
        ClientGuildState state = NewState();
        int changes = 0;
        state.Changed += () => changes++;
        Commit(state, 1, "guild-a", 1, "Guild A", "alice", new[] { Member("alice", 1), Member("bob", 2) });
        ClientGuildSnapshot live = state.Snapshot;

        Assert.AreEqual(1, state.ApplyBegin(Identity, 1, Begin(2, "guild-a", 2, "Guild A", "alice", 2)));
        Assert.AreEqual(1, state.ApplyMember(Identity, 1, MemberPacket(2, "guild-a", 2, 0, "alice", 1)));
        Assert.AreEqual(0, state.ApplyEnd(Identity, 1, End(2, "guild-a", 2, 2)));

        Assert.AreSame(live, state.Snapshot);
        Assert.AreEqual(1, changes);
        Assert.IsFalse(state.HasPendingBatch);
        Assert.IsTrue(state.RecoveryRequired);
    }

    [TestCase("sequence")]
    [TestCase("guild")]
    [TestCase("revision")]
    [TestCase("index")]
    public void MemberHeaderMismatch_LatchesRecoveryWithoutChangingLive(string mismatch)
    {
        ClientGuildState state = NewState();
        Commit(state, 1, "guild-a", 1, "Guild A", "alice", new[] { Member("alice", 1) });
        ClientGuildSnapshot live = state.Snapshot;
        Assert.AreEqual(1, state.ApplyBegin(Identity, 1, Begin(2, "guild-a", 2, "Guild A", "alice", 1)));

        GuildState2MemberPacket packet = MemberPacket(2, "guild-a", 2, 0, "alice", 1);
        switch (mismatch)
        {
            case "sequence": packet.BatchSequence = 3; break;
            case "guild": packet.GuildId = "guild-b"; break;
            case "revision": packet.Revision = 3; break;
            case "index": packet.MemberIndex = 1; break;
        }

        Assert.AreEqual(0, state.ApplyMember(Identity, 1, packet));
        Assert.AreSame(live, state.Snapshot);
        Assert.IsFalse(state.HasPendingBatch);
        Assert.IsTrue(state.RecoveryRequired);
    }

    [TestCase("sequence")]
    [TestCase("guild")]
    [TestCase("revision")]
    [TestCase("count")]
    [TestCase("source")]
    public void EndHeaderMismatch_LatchesRecoveryWithoutChangingLive(string mismatch)
    {
        ClientGuildState state = NewState();
        Commit(state, 1, "guild-a", 1, "Guild A", "alice", new[] { Member("alice", 1) });
        ClientGuildSnapshot live = state.Snapshot;
        Assert.AreEqual(1, state.ApplyBegin(Identity, 1, Begin(2, "guild-a", 2, "Guild A", "alice", 1, SourceOperation)));
        Assert.AreEqual(1, state.ApplyMember(Identity, 1, MemberPacket(2, "guild-a", 2, 0, "alice", 1)));
        GuildState2EndPacket packet = End(2, "guild-a", 2, 1, SourceOperation);
        switch (mismatch)
        {
            case "sequence": packet.BatchSequence = 3; break;
            case "guild": packet.GuildId = "guild-b"; break;
            case "revision": packet.Revision = 3; break;
            case "count": packet.MemberCount = 0; break;
            case "source": packet.SourceOperationId = string.Empty; break;
        }

        Assert.AreEqual(0, state.ApplyEnd(Identity, 1, packet));
        Assert.AreSame(live, state.Snapshot);
        Assert.IsTrue(state.RecoveryRequired);
    }

    [Test]
    public void MaximumMembers_IsAccepted_AndFiftyOneIsRejectedBeforePendingAllocation()
    {
        ClientGuildState accepted = NewState();
        Assert.AreEqual(1, accepted.ApplyBegin(Identity, 1, Begin(1, "guild-a", 1, "Guild A", "alice", 50)));
        for (int index = 0; index < 50; index++)
            Assert.AreEqual(1, accepted.ApplyMember(Identity, 1, MemberPacket(1, "guild-a", 1, index, index == 0 ? "alice" : $"user-{index}", index + 1)));
        Assert.AreEqual(1, accepted.ApplyEnd(Identity, 1, End(1, "guild-a", 1, 50)));
        Assert.AreEqual(50, accepted.Snapshot.Members.Count);

        ClientGuildState rejected = NewState();
        Assert.AreEqual(0, rejected.ApplyBegin(Identity, 1, Begin(1, "guild-a", 1, "Guild A", "alice", 51)));
        Assert.IsFalse(rejected.HasPendingBatch);
        Assert.IsTrue(rejected.RecoveryRequired);
    }

    [Test]
    public void DuplicateOversizeInvalidScalarAndNullPackets_AreRejectedSafely()
    {
        ClientGuildState duplicate = NewState();
        Assert.AreEqual(1, duplicate.ApplyBegin(Identity, 1, Begin(1, "guild-a", 1, "Guild A", "alice", 2)));
        Assert.AreEqual(1, duplicate.ApplyMember(Identity, 1, MemberPacket(1, "guild-a", 1, 0, "alice", 1)));
        Assert.AreEqual(0, duplicate.ApplyMember(Identity, 1, MemberPacket(1, "guild-a", 1, 1, "alice", 2)));
        Assert.IsTrue(duplicate.RecoveryRequired);

        Assert.AreEqual(0, NewState().ApplyBegin(Identity, 1, Begin(1, new string('g', 129), 1, "Guild A", "alice", 1)));
        Assert.AreEqual(0, NewState().ApplyBegin(Identity, 1, Begin(1, "guild-a", 1, new string('n', 25), "alice", 1)));
        Assert.AreEqual(0, NewState().ApplyBegin(Identity, 1, Begin(1, "guild-a", 1, "Guild A", "alice\ud800", 1)));
        Assert.AreEqual(0, NewState().ApplyBegin(Identity, 1, Begin(1, "guild-a", 1, "Guild A", "alice", 1, SourceOperation.ToUpperInvariant())));
        Assert.AreEqual(0, NewState().ApplyBegin(Identity, 1, null));
        Assert.AreEqual(0, NewState().ApplyMember(Identity, 1, null));
        Assert.AreEqual(0, NewState().ApplyEnd(Identity, 1, null));
    }

    [Test]
    public void GenerationAndSequence_AreStrict_AndMaxSequenceExhaustsTheGeneration()
    {
        ClientGuildState state = NewState();
        Assert.AreEqual(0, state.ApplyBegin(Identity, 0, Begin(1, "guild-a", 1, "Guild A", "alice", 1)));
        Assert.AreEqual(0, state.ApplyBegin(Identity, 2, Begin(1, "guild-a", 1, "Guild A", "alice", 1)));
        Assert.AreEqual(0, state.ApplyBegin(Identity, 1, Begin(2, "guild-a", 1, "Guild A", "alice", 1)));
        Assert.AreEqual(1, state.Initialize(Identity, 2));

        SetNextSequence(state, long.MaxValue);
        Commit(state, 2, "guild-a", 1, "Guild A", "alice", new[] { Member("alice", 1) }, sequence: long.MaxValue);
        Assert.AreEqual(0, state.NextSequence);
        ClientGuildSnapshot exhaustedLive = state.Snapshot;
        Assert.AreEqual(0, state.ApplyBegin(Identity, 2, Begin(1, "guild-a", 2, "Guild A", "alice", 1)));
        Assert.AreEqual(0, state.ApplyMember(Identity, 2, MemberPacket(1, "guild-a", 2, 0, "alice", 1)));
        Assert.AreEqual(0, state.ApplyEnd(Identity, 2, End(1, "guild-a", 2, 1)));
        Assert.AreSame(exhaustedLive, state.Snapshot);
        Assert.IsFalse(state.RecoveryRequired);
        Assert.AreEqual(1, state.Initialize(Identity, 3));
        Assert.AreEqual(1, state.ApplyBegin(Identity, 3, Begin(1, "guild-a", 1, "Guild A", "alice", 1)));
    }

    [Test]
    public void Initialize_OnlyExactBindingIsIdempotent_AndOnlyHigherGenerationResets()
    {
        ClientGuildState state = NewState();
        Assert.AreEqual(0, state.ApplyBegin(Identity, 1, Begin(2, "guild-a", 1, "Guild A", "alice", 1)));
        Assert.AreEqual(1, state.Initialize(Identity, 2));
        Assert.AreEqual(0, state.ApplyBegin(Identity, 2, Begin(2, "guild-a", 1, "Guild A", "alice", 1)));
        ClientGuildSnapshot recoveryLive = state.Snapshot;
        ClientGuildIdentity foreign = new("bob", "33333333-3333-3333-3333-333333333333");

        Assert.AreEqual(1, state.Initialize(Identity, 2));
        Assert.AreSame(recoveryLive, state.Snapshot);
        Assert.IsTrue(state.RecoveryRequired);
        Assert.AreEqual(0, state.Initialize(Identity, 1));
        Assert.AreSame(recoveryLive, state.Snapshot);
        Assert.IsTrue(state.RecoveryRequired);
        Assert.AreEqual(0, state.Initialize(foreign, 2));
        Assert.AreSame(recoveryLive, state.Snapshot);
        Assert.IsTrue(state.RecoveryRequired);

        Assert.AreEqual(1, state.Initialize(Identity, 3));
        Assert.IsFalse(state.RecoveryRequired);
        Assert.IsFalse(state.HasPendingBatch);
        Assert.IsFalse(state.Snapshot.IsKnown);
        Assert.AreEqual(1, state.NextSequence);
    }

    [Test]
    public void RevisionAndPresence_RejectOld_AllowEqualCanonicalPresenceOverlay()
    {
        ClientGuildState state = NewState();
        int changes = 0;
        state.Changed += () => changes++;
        Commit(state, 1, "guild-a", 5, "Guild A", "alice", new[] { Member("alice", 1, "Zone A", true) });
        ClientGuildSnapshot old = state.Snapshot;

        Assert.AreEqual(0, Commit(state, 1, "guild-a", 4, "Guild A", "alice", new[] { Member("alice", 1) }));
        Assert.AreSame(old, state.Snapshot);
        Assert.IsFalse(state.RecoveryRequired);

        Assert.AreEqual(1, Commit(state, 1, "guild-a", 5, "Guild A", "alice", new[] { Member("alice", 1, "Zone B", false) }));
        Assert.AreEqual("Zone B", state.Snapshot.Members[0].ZoneName);
        Assert.IsFalse(state.Snapshot.Members[0].IsOnline);
        Assert.AreEqual(2, changes);

        ClientGuildSnapshot live = state.Snapshot;
        Assert.AreEqual(0, Commit(state, 1, "guild-a", 5, "Renamed", "alice", new[] { Member("alice", 1) }));
        Assert.AreSame(live, state.Snapshot);
        Assert.IsTrue(state.RecoveryRequired);
    }

    [Test]
    public void CompleteOlderRevision_ConsumesSequenceWithoutRecovery_ThenAcceptsTheFollowingRevision()
    {
        ClientGuildState state = NewState();
        int changes = 0;
        state.Changed += () => changes++;
        Assert.AreEqual(1, Commit(state, 1, "guild-a", 5, "Guild A", "alice", new[] { Member("alice", 1) }));
        ClientGuildSnapshot live = state.Snapshot;

        Assert.AreEqual(0, Commit(state, 1, "guild-a", 4, "Guild A", "alice", new[] { Member("alice", 1) }));
        Assert.AreSame(live, state.Snapshot);
        Assert.AreEqual(3, state.NextSequence);
        Assert.AreEqual(1, changes);
        Assert.IsFalse(state.RecoveryRequired);

        Assert.AreEqual(1, Commit(state, 1, "guild-a", 6, "Guild A", "alice", new[] { Member("alice", 1, "Zone Next", false) }));
        Assert.AreEqual(4, state.NextSequence);
        Assert.AreEqual(6, state.Snapshot.Revision);
        Assert.AreEqual(2, changes);
    }

    [Test]
    public void CompleteOlderRevisionAtMaximumSequence_ExhaustsWithoutEvent()
    {
        ClientGuildState state = NewState();
        int changes = 0;
        state.Changed += () => changes++;
        Assert.AreEqual(1, Commit(state, 1, "guild-a", 5, "Guild A", "alice", new[] { Member("alice", 1) }));
        SetNextSequence(state, long.MaxValue);
        ClientGuildSnapshot live = state.Snapshot;

        Assert.AreEqual(0, Commit(state, 1, "guild-a", 4, "Guild A", "alice", new[] { Member("alice", 1) }, sequence: long.MaxValue));
        Assert.AreSame(live, state.Snapshot);
        Assert.AreEqual(0, state.NextSequence);
        Assert.AreEqual(1, changes);
        Assert.IsFalse(state.RecoveryRequired);
    }

    [Test]
    public void AbsenceAndGeneration_ControlDifferentGuildTransitions_AndFreezeSourceOperation()
    {
        ClientGuildState blocked = NewState();
        Commit(blocked, 1, "guild-a", 1, "Guild A", "alice", new[] { Member("alice", 1) });
        Assert.AreEqual(0, Commit(blocked, 1, "guild-b", 1, "Guild B", "alice", new[] { Member("alice", 1) }));
        Assert.IsTrue(blocked.RecoveryRequired);

        ClientGuildState state = NewState();
        Commit(state, 1, "guild-a", 1, "Guild A", "alice", new[] { Member("alice", 1) });
        Assert.AreEqual(string.Empty, state.Snapshot.SourceOperationId);
        Assert.AreEqual(1, Commit(state, 1, string.Empty, 0, string.Empty, string.Empty, Array.Empty<ClientGuildMemberState>(), SourceOperation));
        Assert.IsTrue(state.Snapshot.IsKnown);
        Assert.IsFalse(state.Snapshot.HasGuild);
        Assert.AreEqual(SourceOperation, state.Snapshot.SourceOperationId);
        Assert.AreEqual(1, Commit(state, 1, "guild-b", 1, "Guild B", "alice", new[] { Member("alice", 1) }));

        Assert.AreEqual(1, state.Initialize(Identity, 2));
        Assert.AreEqual(1, Commit(state, 2, "guild-c", 1, "Guild C", "alice", new[] { Member("alice", 1) }, SourceOperation));
        Assert.AreEqual("guild-c", state.Snapshot.GuildId);
        Assert.AreEqual(SourceOperation, state.Snapshot.SourceOperationId);
    }

    [Test]
    public void Invalidation_IsBoundToTheCurrentIdentityAndGeneration()
    {
        ClientGuildState state = NewState();
        ClientGuildIdentity other = new("bob", "33333333-3333-3333-3333-333333333333");
        Assert.AreEqual(0, state.Invalidate(Identity, 2));
        Assert.AreEqual(0, state.Invalidate(other, 1));
        Assert.IsTrue(state.HasBinding);
        Assert.AreEqual(1, state.Invalidate(Identity, 1));
        Assert.IsFalse(state.HasBinding);
        Assert.IsFalse(state.Snapshot.IsKnown);
    }

    [Test]
    public void PacketRoundTrip_PreservesLongValuesBeyondDoublePrecisionAndAtInt64Maximum()
    {
        const long preciseLong = 9007199254740993L;
        GuildState2MemberPacket member = RoundTrip(new GuildState2MemberPacket
        {
            ProtocolVersion = 2, BatchSequence = long.MaxValue, GuildId = "guild-a", Revision = preciseLong,
            MemberIndex = 0, JoinOrder = long.MaxValue, UserId = "alice", ZoneName = "Zone", IsOnline = true,
        });
        GuildInviteDelivery2Packet invite = RoundTrip(new GuildInviteDelivery2Packet
        {
            ProtocolVersion = 2, GuildId = "guild-a", GuildName = "Guild A", FromUserId = "alice",
            InviteRevision = preciseLong, ExpiresInSec = 60,
        });

        Assert.AreEqual(long.MaxValue, member.BatchSequence);
        Assert.AreEqual(preciseLong, member.Revision);
        Assert.AreEqual(long.MaxValue, member.JoinOrder);
        Assert.AreEqual(preciseLong, invite.InviteRevision);
    }

    [Test]
    public void V2PacketLayout_MatchesBackendExactly_AndLegacyV1LayoutIsUnchanged()
    {
        AssertLayout(typeof(GuildCreateRequestPacket));
        AssertLayout(typeof(GuildInviteRequestPacket), ("TargetUserId", typeof(string), ""));
        AssertLayout(typeof(GuildInviteResponsePacket), ("GuildId", typeof(string), ""), ("Accept", typeof(bool), false));
        AssertLayout(typeof(GuildLeaveRequestPacket));
        AssertLayout(typeof(GuildKickRequestPacket), ("TargetUserId", typeof(string), ""));
        AssertLayout(typeof(GuildCandidateRequestPacket));
        AssertLayout(typeof(GuildInvitePacket), ("GuildId", typeof(string), ""), ("GuildName", typeof(string), ""), ("FromUserId", typeof(string), ""), ("ExpiresInSec", typeof(int), 0));
        AssertLayout(typeof(GuildStatePacket), ("GuildId", typeof(string), ""), ("Name", typeof(string), ""), ("MasterUserId", typeof(string), ""), ("MemberCount", typeof(int), 0));
        AssertLayout(typeof(GuildMemberStatePacket), ("GuildId", typeof(string), ""), ("MemberIndex", typeof(int), 0), ("UserId", typeof(string), ""), ("ZoneName", typeof(string), ""), ("IsMaster", typeof(bool), false), ("IsOnline", typeof(bool), false));
        AssertLayout(typeof(GuildCandidatePacket), ("CandidateIndex", typeof(int), 0), ("CandidateCount", typeof(int), 0), ("UserId", typeof(string), ""), ("ZoneName", typeof(string), ""));

        Type[] v2 = new[] { typeof(GuildCreateRequest2Packet), typeof(GuildAcceptInviteRequest2Packet), typeof(GuildLeaveRequest2Packet), typeof(GuildKickRequest2Packet), typeof(GuildInviteRequest2Packet), typeof(GuildDeclineInviteRequest2Packet), typeof(GuildInviteDelivery2Packet), typeof(GuildState2BeginPacket), typeof(GuildState2MemberPacket), typeof(GuildState2EndPacket), typeof(GuildTerminal2Packet) };
        string backend = File.ReadAllText(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "backend", "gateway", "GatewayServer", "GatewayControlPackets.cs")));
        foreach (Type type in v2)
            AssertBackendClassMatchesClient(backend, type);
    }

    private static ClientGuildState NewState()
    {
        var state = new ClientGuildState();
        Assert.AreEqual(1, state.Initialize(Identity, 1));
        return state;
    }

    private static ClientGuildMemberState Member(string user, long order, string zone = "Zone", bool online = true)
        => new(user, order, zone, online);

    private static int Commit(ClientGuildState state, long generation, string guildId, long revision, string name, string master,
        IReadOnlyList<ClientGuildMemberState> members, string sourceOperation = "", long? sequence = null)
    {
        long batch = sequence ?? state.NextSequence;
        if (state.ApplyBegin(Identity, generation, Begin(batch, guildId, revision, name, master, members.Count, sourceOperation)) == 0)
            return 0;
        for (int index = 0; index < members.Count; index++)
        {
            ClientGuildMemberState member = members[index];
            if (state.ApplyMember(Identity, generation, MemberPacket(batch, guildId, revision, index, member.UserId, member.JoinOrder, member.ZoneName, member.IsOnline)) == 0)
                return 0;
        }
        return state.ApplyEnd(Identity, generation, End(batch, guildId, revision, members.Count, sourceOperation));
    }

    private static GuildState2BeginPacket Begin(long sequence, string guildId, long revision, string name, string master, int count, string source = "") => new()
    {
        ProtocolVersion = 2, BatchSequence = sequence, GuildId = guildId, Revision = revision, Name = name, MasterUserId = master, MemberCount = count, SourceOperationId = source,
    };

    private static GuildState2MemberPacket MemberPacket(long sequence, string guildId, long revision, int index, string user, long order, string zone = "Zone", bool online = true) => new()
    {
        ProtocolVersion = 2, BatchSequence = sequence, GuildId = guildId, Revision = revision, MemberIndex = index, JoinOrder = order, UserId = user, ZoneName = zone, IsOnline = online,
    };

    private static GuildState2EndPacket End(long sequence, string guildId, long revision, int count, string source = "") => new()
    {
        ProtocolVersion = 2, BatchSequence = sequence, GuildId = guildId, Revision = revision, MemberCount = count, SourceOperationId = source,
    };

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(reader);
        return received;
    }

    private static void SetNextSequence(ClientGuildState state, long sequence)
        => typeof(ClientGuildState).GetField("_nextSequence", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(state, sequence);

    private static void AssertLayout(Type type, params (string Name, Type Type, object Default)[] expected)
    {
        object instance = Activator.CreateInstance(type);
        PropertyInfo[] properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
        Assert.AreEqual(expected.Length, properties.Length, type.Name);
        for (int index = 0; index < expected.Length; index++)
        {
            Assert.AreEqual(expected[index].Name, properties[index].Name, type.Name);
            Assert.AreEqual(expected[index].Type, properties[index].PropertyType, type.Name);
            Assert.AreEqual(expected[index].Default, properties[index].GetValue(instance), type.Name);
        }
    }

    private static void AssertBackendClassMatchesClient(string backend, Type type)
    {
        object instance = Activator.CreateInstance(type);
        string marker = $"public sealed class {type.Name}";
        int start = backend.IndexOf(marker, StringComparison.Ordinal);
        Assert.GreaterOrEqual(start, 0, type.Name);
        int end = backend.IndexOf("\n}", start, StringComparison.Ordinal) + 2;
        string body = backend.Substring(start, end - start);
        int cursor = 0;
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            string defaultLiteral = property.PropertyType == typeof(string) ? "string.Empty" : property.PropertyType == typeof(int) && Equals(property.GetValue(instance), 2) ? "2" : string.Empty;
            string line = $"public {PropertyTypeName(property.PropertyType)} {property.Name} {{ get; set; }}" + (defaultLiteral.Length == 0 ? string.Empty : $" = {defaultLiteral};");
            int found = body.IndexOf(line, cursor, StringComparison.Ordinal);
            Assert.GreaterOrEqual(found, 0, $"backend parity {type.Name}.{property.Name}");
            cursor = found + line.Length;
        }
    }

    private static string PropertyTypeName(Type type) => type == typeof(int) ? "int" : type == typeof(long) ? "long" : type == typeof(bool) ? "bool" : "string";
}
