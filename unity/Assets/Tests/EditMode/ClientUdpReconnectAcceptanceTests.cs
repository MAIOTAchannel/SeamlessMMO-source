using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>実 UDP で v2 admission、frozen command の再送、recorded replay terminal を検証する。</summary>
[TestFixture]
public sealed class ClientUdpReconnectAcceptanceTests
{
    private const int GatewayPort = 9050;
    private const string ConnectionKey = "SomeConnectionKey";
    private const string UserId = "udp-reconnect-user";
    private const string AuthToken = "fixture-auth-token";
    private const string AuthSessionId = "11111111-1111-1111-1111-111111111111";

    private readonly List<GameObject> _createdObjects = new();
    private LoopbackGateway _gateway;

    [TearDown]
    public void TearDown()
    {
        _gateway?.Dispose();
        _gateway = null;
        foreach (GameObject gameObject in _createdObjects)
            if (gameObject != null)
                UnityEngine.Object.DestroyImmediate(gameObject);
        _createdObjects.Clear();
    }

    [Test]
    public void RealUdpReconnect_ReplaysFrozenCommandOnceAndClearsOnlyAfterRecordedTerminal()
    {
        string resolvedConnectionKey = NetworkEndpointConfig.ResolveConnectionKey(ConnectionKey);
        _gateway = new LoopbackGateway(GatewayPort, resolvedConnectionKey, AuthSessionId);
        GameObject clientObject = new("UDP reconnect Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", GatewayPort);
        SetPrivateField(client, "_userId", UserId);
        SetPrivateField(client, "_authToken", AuthToken);

        // The production packet handlers must consume the complete admission bundle.
        ClientInventorySystem inventory = EnsureComponent<ClientInventorySystem>(clientObject);
        ClientStatusSystem status = EnsureComponent<ClientStatusSystem>(clientObject);
        ClientQuestSystem quest = EnsureComponent<ClientQuestSystem>(clientObject);
        ClientSkillSystem skill = EnsureComponent<ClientSkillSystem>(clientObject);
        client.AddPacketHandler(inventory);
        client.AddPacketHandler(status);
        client.AddPacketHandler(quest);
        client.AddPacketHandler(skill);

        Assert.IsTrue(client.NetManager.IsRunning, "client Awake must start its LiteNetLib manager.");
        Assert.IsTrue(client.BeginProgressReconnect(out string initialConnectError), initialConnectError);
        PumpUntil(client, "first admission", () => _gateway.HelloCount == 1 && client.SessionId == AuthSessionId);
        Assert.AreEqual(Client.SessionState.Connected, client.CurrentSessionState, "initial admission is the only transition that enables normal commands.");
        Assert.AreEqual(1, _gateway.HelloCount);
        Assert.AreEqual(UserId, _gateway.HelloUserIds[0]);
        Assert.AreEqual(AuthToken, _gateway.HelloAuthTokens[0]);

        // Normal client API path, not a direct processor callback or a hand-serialized packet.
        inventory.RequestDiscard(0, 1);
        PumpUntil(client, "first command", () => _gateway.CommandBytes.Count == 1);
        byte[] originalBytes = _gateway.CommandBytes[0];
        Assert.IsNotNull(client.PendingProgressCommand, "the command remains pending before any terminal result.");

        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "disconnect", () => GetPrivateField(client, "serverPeer") == null);
        Assert.IsNotNull(client.PendingProgressCommand, "disconnect must retain the frozen command.");

        NetworkEndpointConfig.GatewayEndpoint reconnectEndpoint = (NetworkEndpointConfig.GatewayEndpoint)client.GetType()
            .GetMethod("ResolveGatewayEndpoint", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(client, null);
        Assert.AreEqual("127.0.0.1", reconnectEndpoint.Host);
        Assert.AreEqual(GatewayPort, reconnectEndpoint.Port);
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "reconnect admission and replay", () => _gateway.HelloCount == 2 && _gateway.CommandBytes.Count == 2);
        Assert.AreEqual(Client.SessionState.Connected, client.CurrentSessionState, "reconnect becomes connected only after its full admission is accepted.");
        Assert.AreEqual(2, _gateway.HelloCount, "one reconnect produces exactly one second Hello2.");
        Assert.AreEqual(UserId, _gateway.HelloUserIds[1]);
        Assert.AreEqual(AuthToken, _gateway.HelloAuthTokens[1]);
        CollectionAssert.AreEqual(originalBytes, _gateway.CommandBytes[1], "reconnect must replay exact frozen bytes.");
        Assert.IsNotNull(client.PendingProgressCommand, "a retransmission alone must not clear pending state.");

        _gateway.SendRecordedReplayTerminal();
        PumpUntil(client, "recorded replay terminal", () => client.PendingProgressCommand == null);
        Assert.IsNull(client.PendingProgressCommand, "only the matching recorded terminal may complete the pending command.");
    }

    [Test]
    public void RealUdpGuildV2_ActivatesOnAccepted_ReplaysFrozenCreate_AndRequiresCommittedMatchingSourceBeforeTerminal()
    {
        string resolvedConnectionKey = NetworkEndpointConfig.ResolveConnectionKey(ConnectionKey);
        _gateway = new LoopbackGateway(GatewayPort, resolvedConnectionKey, AuthSessionId);
        GameObject clientObject = new("UDP guild Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", GatewayPort);
        SetPrivateField(client, "_userId", UserId);
        SetPrivateField(client, "_authToken", AuthToken);
        ClientGuildSystem guild = EnsureComponent<ClientGuildSystem>(clientObject);
        ClientInventorySystem inventory = EnsureComponent<ClientInventorySystem>(clientObject);
        ClientStatusSystem status = EnsureComponent<ClientStatusSystem>(clientObject);
        ClientQuestSystem quest = EnsureComponent<ClientQuestSystem>(clientObject);
        ClientSkillSystem skill = EnsureComponent<ClientSkillSystem>(clientObject);
        client.AddPacketHandler(inventory);
        client.AddPacketHandler(status);
        client.AddPacketHandler(quest);
        client.AddPacketHandler(skill);
        client.AddPacketHandler(guild);

        Assert.IsTrue(client.BeginProgressReconnect(out string initialError), initialError);
        PumpUntil(client, "guild accepted", () => _gateway.HelloCount == 1 && guild.Protocol2Active);
        Assert.AreEqual(Client.SessionState.Connected, client.CurrentSessionState);

        guild.RequestCreate();
        PumpUntil(client, "guild create", () => _gateway.GuildCommands.Count == 1);
        LoopbackGateway.ReceivedGuildCommand command = _gateway.GuildCommands[0];
        Assert.AreEqual("Create", command.Operation);
        Assert.IsNotNull(client.PendingGuildCommand);
        byte[] originalBytes = _gateway.GuildCommandBytes[0];

        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "guild disconnect", () => GetPrivateField(client, "serverPeer") == null);
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "guild replay admission", () => _gateway.HelloCount == 2 && _gateway.GuildCommands.Count == 2);
        CollectionAssert.AreEqual(originalBytes, _gateway.GuildCommandBytes[1]);
        Assert.AreEqual(command.OperationId, _gateway.GuildCommands[1].OperationId);
        Assert.IsNotNull(client.PendingGuildCommand);

        _gateway.SendGuildChangedTerminal(command.OperationId);
        PumpUntil(client, "unmatched guild terminal", () => _gateway.GuildTerminalCount == 1);
        Assert.IsNotNull(client.PendingGuildCommand, "Changed without a committed matching state source must not complete pending.");

        _gateway.SendGuildState(command.OperationId, 1);
        PumpUntil(client, "guild committed batch", () => guild.Protocol2Snapshot.IsKnown);
        Assert.IsFalse(guild.Protocol2RecoveryRequired);
        Assert.AreEqual("guild-udp", guild.Protocol2Snapshot.GuildId);
        Assert.AreEqual("guild-udp", guild.GuildId);
        Assert.AreEqual(1, guild.Members.Count);
        Assert.IsNotNull(client.PendingGuildCommand, "state alone must not complete a durable command.");
        _gateway.SendGuildChangedTerminal(command.OperationId);
        PumpUntil(client, "matched guild terminal", () => client.PendingGuildCommand == null);
        Assert.IsNull(client.PendingGuildCommand);
    }

    [Test]
    public void RealUdpGuildV2_DurableOperations_UseProductionPacketsAndCompleteOnlyAfterMatchingBatch()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild);
        ExecuteGuildOperation(client, guild, "Create", guild.RequestCreate, revision: 1, hasGuild: true);
        ExecuteGuildOperation(client, guild, "Leave", guild.RequestLeave, revision: 0, hasGuild: false);

        _gateway.SendGuildInvite("guild-udp", "Guild UDP", "owner", 2, 60);
        PumpUntil(client, "guild invite", () => guild.PendingInviteRevision == 2);
        _gateway.SendGuildInvite("guild-old", "Guild Old", "old", 1, 60);
        _gateway.SendGuildInvite("guild-other", "Guild Other", "other", 2, 60);
        PumpUntil(client, "stale guild invites", () => guild.PendingInviteRevision == 2);
        Assert.AreEqual("guild-udp", guild.PendingInviteGuildId);
        _gateway.SendGuildInvite("guild-next", "Guild Next", "next", 3, 60);
        PumpUntil(client, "higher guild invite", () => guild.PendingInviteRevision == 3);
        guild.RespondToInvite(accept: false);
        Assert.AreEqual("guild-next", guild.PendingInviteGuildId, "decline send must not optimistically clear authoritative invite.");
        ExecuteGuildOperation(client, guild, "AcceptInvite", () => guild.RespondToInvite(accept: true), revision: 2, hasGuild: true);
        ExecuteGuildOperation(client, guild, "Kick", () => guild.RequestKick("target"), revision: 3, hasGuild: true);

        _gateway.SendLegacyCandidate(0, 2, "alpha", "Zone");
        _gateway.SendLegacyCandidate(1, 2, "beta", "Zone");
        PumpUntil(client, "advisory candidates", () => guild.Candidates.Count == 2 && guild.Candidates[1].UserId == "beta");
        _gateway.SendLegacyCandidate(1, 2, "aardvark", "Zone");
        _gateway.SendLegacyCandidate(0, 9, "oversized", "Zone");
        PumpUntil(client, "candidate rejection", () => guild.Candidates[1].UserId == "beta");
        Assert.IsTrue(guild.HasGuild, "candidate packets are advisory and cannot change canonical guild state.");
    }

    [Test]
    public void RealUdpGuildV2_DifferentUserAdmissionNeverReplaysFrozenCommand()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild);
        guild.RequestCreate();
        PumpUntil(client, "guild pending before foreign reconnect", () => _gateway.GuildCommands.Count == 1);
        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "guild foreign disconnect", () => GetPrivateField(client, "serverPeer") == null);
        SetPrivateField(client, "_userId", "other-user");
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "foreign hello", () => _gateway.HelloCount == 2);
        PumpUntil(client, "foreign admission retires", () => GetPrivateField(client, "serverPeer") == null);
        Assert.AreEqual(1, _gateway.GuildCommands.Count, "a different user identity must never replay frozen guild bytes.");
        Assert.IsNotNull(client.PendingGuildCommand);
    }

    [Test]
    public void RealUdpGuildV2_DifferentAuthSessionForSameUserNeverReplaysFrozenCommand()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild);
        guild.RequestCreate();
        PumpUntil(client, "guild pending before foreign auth reconnect", () => _gateway.GuildCommands.Count == 1);
        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "guild auth disconnect", () => GetPrivateField(client, "serverPeer") == null);
        _gateway.AdmissionSessionId = "22222222-2222-2222-2222-222222222222";
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "foreign auth hello", () => _gateway.HelloCount == 2);
        PumpUntil(client, "foreign auth admission retires", () => GetPrivateField(client, "serverPeer") == null);
        Assert.AreEqual(1, _gateway.GuildCommands.Count, "a different signed AuthSessionId must never replay frozen guild bytes.");
        Assert.IsNotNull(client.PendingGuildCommand);
    }

    [Test]
    public void RealUdpGuildV2_MaxEndAllowsSameDrainTerminal_ThenRetiresAndResetsOnReconnect()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild);
        ClientGuildState state = (ClientGuildState)typeof(ClientGuildSystem).GetField("_protocol2State", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(guild);
        typeof(ClientGuildState).GetField("_nextSequence", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(state, long.MaxValue);
        _gateway.SetNextGuildSequence(long.MaxValue);

        guild.RequestCreate();
        PumpUntil(client, "max guild create", () => _gateway.GuildCommands.Count == 1);
        string operationId = _gateway.GuildCommands[0].OperationId;
        _gateway.SendGuildState(operationId, 1);
        _gateway.SendGuildChangedTerminal(operationId);
        PumpUntil(client, "max end terminal drain", () => client.PendingGuildCommand == null && guild.Protocol2SequenceExhausted);
        Assert.IsFalse(guild.Protocol2RecoveryRequired);
        guild.RequestLeave();
        Assert.AreEqual(1, _gateway.GuildCommands.Count, "exhausted generation must reject new durable guild commands.");

        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "max guild retire", () => GetPrivateField(client, "serverPeer") == null);
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "max guild reconnect", () => _gateway.HelloCount == 2 && guild.Protocol2Active && guild.Protocol2NextSequence == 1);
    }

    [Test]
    public void RealUdpGuildLegacyAdmission_AdmitsOnlyTheCurrentExplicitLegacyPeer()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild, legacyAdmissions: 1);
        Assert.IsFalse(guild.Protocol2Active);
        Assert.AreEqual(Client.SessionState.Connected, client.CurrentSessionState);
        Assert.IsTrue(IsCurrentLegacyBinding(client), "explicit v1 accepted must bind the current peer before legacy packets arrive.");
        Assert.IsTrue(IsPacketHandlerRegistered(client, guild));
        Assert.AreSame(client, GetPrivateField(guild, "_client"));

        DeliverLegacyGuildSnapshot(guild, CurrentClientPeer(client));

        Assert.AreEqual(UserId, guild.Members[0].UserId);
        Assert.AreEqual(0, guild.PendingInviteRevision);
        Assert.AreEqual("candidate", guild.Candidates[0].UserId);
    }

    [Test]
    public void RealUdpGuildV2Accepted_ClearsLegacyDisplayAndRejectsLegacyStateInvite()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild, legacyAdmissions: 1);
        Assert.IsTrue(IsCurrentLegacyBinding(client));
        DeliverLegacyGuildSnapshot(guild, CurrentClientPeer(client));

        int redraws = 0;
        guild.GuildChanged += () => redraws++;
        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "legacy disconnect", () => GetPrivateField(client, "serverPeer") == null);
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "v2 admission", () => _gateway.HelloCount == 2 && guild.Protocol2Active);

        Assert.IsEmpty(guild.GuildId);
        Assert.IsEmpty(guild.GuildName);
        Assert.IsEmpty(guild.MasterUserId);
        Assert.IsEmpty(guild.Members);
        Assert.IsEmpty(guild.Candidates);
        Assert.IsEmpty(guild.PendingInviteGuildId);
        Assert.Greater(redraws, 0, "v2 activation must redraw after clearing legacy display state.");

        NetPeer v2Peer = CurrentClientPeer(client);
        InvokeGuildCallback(guild, "OnGuildState", new GuildStatePacket { GuildId = "guild-stale", Name = "Stale Guild", MasterUserId = UserId, MemberCount = 1 }, v2Peer);
        InvokeGuildCallback(guild, "OnGuildInvite", new GuildInvitePacket { GuildId = "invite-stale", GuildName = "Stale Invite", FromUserId = "owner", ExpiresInSec = 60 }, v2Peer);
        Assert.IsEmpty(guild.GuildId);
        Assert.IsEmpty(guild.PendingInviteGuildId);
    }

    [Test]
    public void RealUdpGuildV2_OldPeerStateTerminalAndCandidatesAreInert()
    {
        Client client = CreateAdmittedGuildClient(out ClientGuildSystem guild);
        guild.RequestCreate();
        PumpUntil(client, "guild pending", () => _gateway.GuildCommands.Count == 1);
        NetPeer oldClientPeer = (NetPeer)GetPrivateField(client, "serverPeer");
        string operationId = _gateway.GuildCommands[0].OperationId;

        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "guild old peer disconnect", () => GetPrivateField(client, "serverPeer") == null);
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "guild current peer", () => _gateway.HelloCount == 2 && _gateway.GuildCommands.Count == 2);

        InvokeGuildCallback(guild, "OnGuildState2Begin", new GuildState2BeginPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, GuildId = "guild-old", Name = "Old", MasterUserId = UserId,
            Revision = 1, MemberCount = 1, SourceOperationId = operationId,
        }, oldClientPeer);
        InvokeGuildCallback(guild, "OnGuildState2End", new GuildState2EndPacket
        {
            ProtocolVersion = 2, BatchSequence = 1, GuildId = "guild-old", Revision = 1, MemberCount = 1, SourceOperationId = operationId,
        }, oldClientPeer);
        InvokeGuildCallback(guild, "OnGuildTerminal2", new GuildTerminal2Packet
        {
            ProtocolVersion = 2, Operation = "Create", OperationId = operationId, Outcome = "Changed", Recorded = true,
        }, oldClientPeer);
        InvokeGuildCallback(guild, "OnGuildCandidate", new GuildCandidatePacket
        {
            CandidateIndex = 0, CandidateCount = 1, UserId = "candidate", ZoneName = "Zone",
        }, oldClientPeer);

        Assert.IsFalse(guild.Protocol2Snapshot.IsKnown);
        Assert.IsEmpty(guild.Candidates);
        Assert.IsNotNull(client.PendingGuildCommand);
    }

    [Test]
    public void RealUdpGuildProofSession_DoesNotActivateOrAcceptV2GuildCallbacks()
    {
        string resolvedConnectionKey = NetworkEndpointConfig.ResolveConnectionKey(ConnectionKey);
        _gateway = new LoopbackGateway(GatewayPort, resolvedConnectionKey, AuthSessionId);
        GameObject clientObject = new("UDP proof guild Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", GatewayPort);
        SetPrivateField(client, "_userId", UserId);
        SetPrivateField(client, "_authToken", AuthToken);
        SetPrivateField(client, "<TradeProofEnabled>k__BackingField", true);
        ClientGuildSystem guild = EnsureComponent<ClientGuildSystem>(clientObject);

        Assert.IsTrue(client.TryReconnectTradeProofSession(out string proofError), proofError);
        PumpUntil(client, "proof accepted", () => _gateway.TradeHelloCount == 1 && client.SessionId == AuthSessionId);
        Assert.IsFalse(guild.Protocol2Active);

        _gateway.SendGuildState("proof-operation", 1);
        _gateway.SendLegacyCandidate(0, 1, "candidate", "Zone");
        PumpFor(client, 25);
        Assert.IsFalse(guild.Protocol2Snapshot.IsKnown);
        Assert.IsEmpty(guild.Candidates);
        Assert.IsEmpty(guild.GuildId);
    }

    [Test]
    public void RealUdpCommandMatrix_UsesNormalApisAndCommitsOnlyAfterRecordedTerminal()
    {
        string resolvedConnectionKey = NetworkEndpointConfig.ResolveConnectionKey(ConnectionKey);
        _gateway = new LoopbackGateway(GatewayPort, resolvedConnectionKey, AuthSessionId);
        GameObject clientObject = new("UDP command matrix Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", GatewayPort);
        SetPrivateField(client, "_userId", UserId);
        SetPrivateField(client, "_authToken", AuthToken);

        ClientInventorySystem inventory = EnsureComponent<ClientInventorySystem>(clientObject);
        ClientStatusSystem status = EnsureComponent<ClientStatusSystem>(clientObject);
        ClientQuestSystem quest = EnsureComponent<ClientQuestSystem>(clientObject);
        ClientSkillSystem skill = EnsureComponent<ClientSkillSystem>(clientObject);
        client.AddPacketHandler(inventory);
        client.AddPacketHandler(status);
        client.AddPacketHandler(quest);
        client.AddPacketHandler(skill);

        Assert.IsTrue(client.BeginProgressReconnect(out string initialConnectError), initialConnectError);
        PumpUntil(client, "matrix admission", () => _gateway.HelloCount == 1 && client.SessionId == AuthSessionId);
        Assert.AreEqual(1, _gateway.ConnectionRequests, "the resolver-derived connection key must admit the actual UDP peer.");

        var events = new List<string>();
        inventory.InventoryChanged += () => events.Add("state");
        status.StatusChanged += () => events.Add("state");
        quest.QuestsChanged += () => events.Add("state");
        skill.SkillsChanged += () => events.Add("state");
        skill.LoadoutChanged += () => events.Add("state");
        client.ProgressCommandCompleted += (_, _) => events.Add("terminal");

        (string operation, int mask, string payload, Action send)[] cases =
        {
            ("UseItem", 1, "0", () => inventory.RequestUse(0)),
            ("DiscardItem", 1, "1/2", () => inventory.RequestDiscard(1, 2)),
            ("Craft", 1, "recipe-matrix", () => inventory.RequestCraft("recipe-matrix")),
            ("Gather", 1, "node-matrix", () => inventory.RequestGather("node-matrix")),
            ("Equip", 3, "2", () => inventory.RequestEquip(2)),
            ("Unequip", 3, "1", () => inventory.RequestUnequip(ClientEquipmentSlot.Head)),
            ("Buy", 5, "potion/3", () => inventory.RequestBuy("potion", 3)),
            ("Sell", 5, "4/2", () => inventory.RequestSell(4, 2)),
            ("SetCharacterClass", 8, "1", () => status.RequestClassChange(ClientCharacterClass.Warrior)),
            ("AcceptQuest", 16, "quest-matrix", () => quest.RequestAccept("quest-matrix")),
            ("AbandonQuest", 16, "quest-matrix", () => quest.RequestAbandon("quest-matrix")),
            ("ClaimQuestReward", 24, "quest-matrix", () => quest.RequestClaim("quest-matrix")),
            ("UnlockSkill", 40, "skill-matrix", () => skill.RequestUnlock("skill-matrix")),
            ("AssignSkillLoadout", 32, "2/skill-matrix", () => skill.RequestAssignSlot(2, "skill-matrix")),
        };

        for (int index = 0; index < cases.Length; index++)
        {
            (string operation, int mask, string payload, Action send) commandCase = cases[index];
            long expectedSequence = 11 + index;
            long expectedRevision = index + 1;
            int eventCountBefore = events.Count;

            commandCase.send();
            PumpUntil(client, commandCase.operation + " UDP packet", () => _gateway.Commands.Count == index + 1);
            LoopbackGateway.ReceivedProgressCommand command = _gateway.Commands[index];
            Assert.AreEqual(commandCase.operation, command.Operation);
            Assert.AreEqual(commandCase.payload, command.Payload, commandCase.operation + " payload must survive normal API -> UDP serialization.");
            Assert.AreEqual(2, command.ProtocolVersion);
            Assert.AreEqual(7L, command.CommandEpoch, "the admitted client key must be carried on every command.");
            Assert.AreEqual(expectedSequence, command.Sequence);
            Assert.AreEqual(expectedRevision - 1, command.ExpectedProgressRevision);
            Assert.IsNotNull(client.PendingProgressCommand, "pending remains frozen until a matching terminal.");

            _gateway.SendUnknownTerminal(command);
            PumpUntil(client, commandCase.operation + " unknown terminal", () => _gateway.UnknownTerminalCount == index + 1);
            Assert.IsNotNull(client.PendingProgressCommand, "an accepted but unknown terminal must not clear pending.");
            Assert.AreEqual(eventCountBefore, events.Count, "unknown terminal must not commit staged state.");

            _gateway.SendCommandStateBundle(command, commandCase.mask, expectedRevision);
            PumpUntil(client, commandCase.operation + " command bundle", () => GetPrivateField(client, "_completedProgressBatch") != null);
            Assert.IsNotNull(client.PendingProgressCommand, "the complete state bundle alone must not complete a command.");
            Assert.AreEqual(eventCountBefore, events.Count, "state remains staged until the recorded success terminal.");

            _gateway.SendRecordedOkTerminal(command, expectedRevision);
            PumpUntil(client, commandCase.operation + " recorded terminal", () => client.PendingProgressCommand == null);
            Assert.IsNull(client.PendingProgressCommand);
            Assert.Greater(events.Count, eventCountBefore, "recorded success must commit its state before completion.");
            Assert.AreEqual("state", events[events.Count - 2], "state commit must occur before the success event.");
            Assert.AreEqual("terminal", events[events.Count - 1]);
        }

        Assert.AreEqual(14, _gateway.Commands.Count);
        Assert.AreEqual(14, events.FindAll(entry => entry == "terminal").Count);
    }

    [Test]
    public void RealUdpProgressRequestBoundary_RejectsAllOperationTypeAndScalarFailuresBeforePendingOrSend()
    {
        Client client = CreateAdmittedClient(out _, out _, out _, out _);
        foreach ((string operation, IClientProgressCommandPacket packet) in InvalidTypeCases())
        {
            Assert.IsFalse(InvokeTrySend(client, operation, packet), operation + " mismatched request type");
            Assert.IsNull(client.PendingProgressCommand, operation + " type mismatch must not freeze pending.");
        }
        foreach ((string operation, IClientProgressCommandPacket packet) in InvalidScalarCases())
        {
            Assert.IsFalse(InvokeTrySend(client, operation, packet), operation + " invalid scalar");
            Assert.IsNull(client.PendingProgressCommand, operation + " invalid scalar must not freeze pending.");
        }
        Assert.AreEqual(0, _gateway.Commands.Count, "production TrySendProgressCommand must reject before UDP send.");
    }

    [Test]
    public void RealUdpReconnect_DifferentAcceptedSessionDoesNotReplayOldPendingBytes()
    {
        Client client = CreateAdmittedClient(out ClientInventorySystem inventory, out _, out _, out _);
        inventory.RequestDiscard(0, 1);
        PumpUntil(client, "old pending command", () => _gateway.Commands.Count == 1);
        Assert.IsNotNull(client.PendingProgressCommand);

        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "old peer disconnect", () => GetPrivateField(client, "serverPeer") == null);
        _gateway.AdmissionSessionId = "22222222-2222-2222-2222-222222222222";
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "different-session admission", () => _gateway.HelloCount == 2 && client.SessionId == _gateway.AdmissionSessionId);

        Assert.AreEqual(1, _gateway.Commands.Count, "a different signed AuthSessionId must not replay bytes owned by the old session.");
        Assert.IsNotNull(client.PendingProgressCommand, "the old pending command remains locally frozen until its original identity can resume.");
    }

    [Test]
    public void RealUdpInvalidation_AtomicallyCommitsMutableFullStateWithoutTerminal()
    {
        Client client = CreateAdmittedClient(out ClientInventorySystem inventory, out ClientStatusSystem status, out ClientQuestSystem quest, out ClientSkillSystem skill);
        long originalItemCount = inventory.GetSlots()[0].Count;
        int originalLevel = status.Level;
        int catalogCount = inventory.GetShopEntries().Count;
        int recipeCount = inventory.GetRecipes().Count;
        string firstCatalogItemId = inventory.GetShopEntries()[0].ItemId;
        string firstRecipeId = inventory.GetRecipes()[0].RecipeId;
        var events = new List<string>();
        inventory.InventoryChanged += () => events.Add("state");
        status.StatusChanged += () => events.Add("state");
        quest.QuestsChanged += () => events.Add("state");
        skill.SkillsChanged += () => events.Add("state");
        skill.LoadoutChanged += () => events.Add("state");
        client.ProgressCommandCompleted += (_, _) => events.Add("terminal");

        _gateway.SendInvalidationBeginAndState(10);
        PumpUntil(client, "invalidation staged state", () => GetPrivateField(client, "_openProgressBatch") != null);
        Assert.IsNull(client.PendingProgressCommand);
        Assert.AreEqual(originalItemCount, inventory.GetSlots()[0].Count, "invalidation state must remain staged before End.");
        Assert.AreEqual(originalLevel, status.Level, "invalidation status must remain staged before End.");
        Assert.IsEmpty(events);

        _gateway.SendInvalidationEnd();
        PumpUntil(client, "invalidation commit", () => inventory.GetSlots()[0].Count == 12 && status.Level == 11);
        Assert.IsNull(client.PendingProgressCommand);
        Assert.Greater(events.FindAll(entry => entry == "state").Count, 0, "End atomically commits mutable full state.");
        Assert.AreEqual(0, events.FindAll(entry => entry == "terminal").Count, "invalidation must not synthesize a command terminal.");
        Assert.AreEqual(0, _gateway.SentTerminalCount);
        Assert.AreEqual(catalogCount, inventory.GetShopEntries().Count, "zero invalidation catalog count preserves admission catalog.");
        Assert.AreEqual(recipeCount, inventory.GetRecipes().Count, "zero invalidation recipe counts preserve admission recipes.");
        Assert.AreEqual(firstCatalogItemId, inventory.GetShopEntries()[0].ItemId);
        Assert.AreEqual(firstRecipeId, inventory.GetRecipes()[0].RecipeId);
    }

    [Test]
    public void RealUdpMaximumInvalidation_PreservesAckPeerUntilServerDisconnectThenPermitsOneReadmission()
    {
        Client client = CreateAdmittedClient(out ClientInventorySystem inventory, out _, out _, out _);
        inventory.RequestDiscard(0, 1);
        PumpUntil(client, "pending before max invalidation", () => _gateway.Commands.Count == 1);
        LoopbackGateway.ReceivedProgressCommand pending = _gateway.Commands[0];
        int stateEvents = 0;
        inventory.InventoryChanged += () => stateEvents++;
        NetPeer acknowledgedPeer = (NetPeer)GetPrivateField(client, "serverPeer");
        SetPrivateField(client, "_progressExpectedBatchSequence", long.MaxValue);
        _gateway.SetNextBatchSequence(long.MaxValue);
        _gateway.SendInvalidationBeginAndState(10);
        PumpUntil(client, "max invalidation staged", () => GetPrivateField(client, "_openProgressBatch") != null);
        _gateway.SendInvalidationEnd();
        PumpUntil(client, "max invalidation commit", () => (bool)GetPrivateField(client, "_progressBatchSequenceExhausted"));

        Assert.AreEqual(1, stateEvents, "the atomic invalidation publishes once.");
        Assert.AreSame(acknowledgedPeer, GetPrivateField(client, "serverPeer"));
        Assert.AreEqual(ConnectionState.Connected, acknowledgedPeer.ConnectionState);
        Assert.IsNotNull(GetPrivateField(client, "_progressReconnect"));
        Assert.AreEqual(Client.SessionState.Connected, client.CurrentSessionState);
        inventory.RequestDiscard(0, 1);
        Assert.AreEqual(1, _gateway.Commands.Count, "exhausted generation may not send another command.");
        Assert.IsFalse(client.TryAcceptProgressStatePacket(acknowledgedPeer, new InventorySlotStatePacket { SlotIndex = 0, ItemId = "late", Count = 1 }));
        Assert.IsFalse(client.RecoveryRequired);
        _gateway.SendRecordedOkTerminal(pending, 9);
        PumpUntil(client, "older replay after max invalidation", () => client.PendingProgressCommand == null);
        Assert.AreSame(acknowledgedPeer, GetPrivateField(client, "serverPeer"));
        Assert.AreEqual(ConnectionState.Connected, acknowledgedPeer.ConnectionState);
        Assert.IsNotNull(GetPrivateField(client, "_progressReconnect"));
        Assert.AreEqual(1, _gateway.HelloCount, "client must not auto-readmit before the server closes the ACK peer.");

        _gateway.DisconnectCurrentPeer();
        PumpUntil(client, "server ACK disconnect", () => GetPrivateField(client, "serverPeer") == null && GetPrivateField(client, "_progressReconnect") == null);
        Assert.AreEqual(Client.SessionState.Disconnected, client.CurrentSessionState);
        _gateway.AdmissionProgressRevision = 10;
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "one explicit max readmission", () => _gateway.HelloCount == 2 && client.CurrentSessionState == Client.SessionState.Connected);
        Assert.AreEqual(2, _gateway.HelloCount);
    }

    [Test]
    public void RealUdpInvalidation_OldRecordedTerminalClearsPendingWithoutRollingBack()
    {
        Client client = CreateAdmittedClient(out ClientInventorySystem inventory, out ClientStatusSystem status, out _, out _);
        inventory.RequestDiscard(0, 1);
        PumpUntil(client, "pending before invalidation", () => _gateway.Commands.Count == 1);
        LoopbackGateway.ReceivedProgressCommand command = _gateway.Commands[0];

        _gateway.SendInvalidationBeginAndState(10);
        PumpUntil(client, "invalidation before old terminal", () => GetPrivateField(client, "_openProgressBatch") != null);
        _gateway.SendInvalidationEnd();
        PumpUntil(client, "invalidation before old terminal commit", () => status.Level == 11 && inventory.GetSlots()[0].Count == 12);

        _gateway.SendRecordedOkTerminal(command, 9);
        PumpUntil(client, "old recorded terminal", () => client.PendingProgressCommand == null);
        Assert.AreEqual(11, status.Level, "old terminal must not roll the invalidated status back.");
        Assert.AreEqual(12, inventory.GetSlots()[0].Count, "old terminal without a bundle must not roll inventory back.");
        Assert.IsFalse(client.RecoveryRequired);
    }

    [Test]
    public void RealUdpInvalidation_FutureRecordedTerminalWithoutBundleLatchesAndKeepsPending()
    {
        Client client = CreateAdmittedClient(out ClientInventorySystem inventory, out ClientStatusSystem status, out _, out _);
        inventory.RequestDiscard(0, 1);
        PumpUntil(client, "pending before future terminal", () => _gateway.Commands.Count == 1);
        LoopbackGateway.ReceivedProgressCommand command = _gateway.Commands[0];

        _gateway.SendInvalidationBeginAndState(10);
        PumpUntil(client, "future terminal invalidation state", () => GetPrivateField(client, "_openProgressBatch") != null);
        _gateway.SendInvalidationEnd();
        PumpUntil(client, "future terminal invalidation commit", () => status.Level == 11 && inventory.GetSlots()[0].Count == 12);

        _gateway.SendRecordedOkTerminal(command, 11);
        PumpUntil(client, "future terminal recovery latch", () => client.RecoveryRequired);
        Assert.IsNotNull(client.PendingProgressCommand, "a future terminal without its matching bundle cannot clear pending.");
        Assert.AreEqual(11, status.Level);
        Assert.AreEqual(12, inventory.GetSlots()[0].Count);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void RealUdpMalformedCommandBatch_PreservesLiveStateAndRecoversOnExplicitReconnect(int malformedCase)
    {
        Client client = CreateAdmittedClient(out ClientInventorySystem inventory, out _, out _, out _);
        long originalItemCount = inventory.GetSlots()[0].Count;
        inventory.RequestDiscard(0, 1);
        PumpUntil(client, "pending malformed command", () => _gateway.Commands.Count == 1);
        LoopbackGateway.ReceivedProgressCommand command = _gateway.Commands[0];

        _gateway.SendMalformedCommandBatch(command, malformedCase);
        PumpUntil(client, "malformed command batch", () => client.RecoveryRequired);
        Assert.IsNotNull(client.PendingProgressCommand, "malformed stage input must leave pending intact.");
        Assert.AreEqual(originalItemCount, inventory.GetSlots()[0].Count, "malformed stage input must not mutate live UI state.");

        PumpUntil(client, "malformed disconnect", () => GetPrivateField(client, "serverPeer") == null);
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        PumpUntil(client, "full admission recovery", () => _gateway.HelloCount == 2 && !client.RecoveryRequired && _gateway.Commands.Count == 2);
        Assert.AreEqual(originalItemCount, inventory.GetSlots()[0].Count, "complete readmission restores canonical live state.");

        ProgressTerminalPacket staleTerminal = new()
        {
            ProtocolVersion = 2, Operation = command.Operation, Outcome = "Ok", Recorded = true,
            CommandEpoch = command.CommandEpoch, RequestedSequence = command.Sequence, NextSequence = command.Sequence + 1,
            ProgressRevision = command.ExpectedProgressRevision,
        };
        client.GetType().GetMethod("OnProgressTerminal", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.Invoke(client, new object[] { staleTerminal, _gateway.LastDisconnectedPeer });
        Assert.IsNotNull(client.PendingProgressCommand, "a terminal from the disconnected peer must not affect the current peer.");
    }

    private Client CreateAdmittedClient(
        out ClientInventorySystem inventory,
        out ClientStatusSystem status,
        out ClientQuestSystem quest,
        out ClientSkillSystem skill)
    {
        string resolvedConnectionKey = NetworkEndpointConfig.ResolveConnectionKey(ConnectionKey);
        _gateway = new LoopbackGateway(GatewayPort, resolvedConnectionKey, AuthSessionId);
        GameObject clientObject = new("UDP acceptance Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", GatewayPort);
        SetPrivateField(client, "_userId", UserId);
        SetPrivateField(client, "_authToken", AuthToken);
        inventory = EnsureComponent<ClientInventorySystem>(clientObject);
        status = EnsureComponent<ClientStatusSystem>(clientObject);
        quest = EnsureComponent<ClientQuestSystem>(clientObject);
        skill = EnsureComponent<ClientSkillSystem>(clientObject);
        client.AddPacketHandler(inventory);
        client.AddPacketHandler(status);
        client.AddPacketHandler(quest);
        client.AddPacketHandler(skill);
        Assert.IsTrue(client.BeginProgressReconnect(out string initialConnectError), initialConnectError);
        PumpUntil(client, "acceptance admission", () => _gateway.HelloCount == 1 && client.SessionId == AuthSessionId);
        return client;
    }

    private Client CreateAdmittedGuildClient(out ClientGuildSystem guild, int legacyAdmissions = 0)
    {
        string resolvedConnectionKey = NetworkEndpointConfig.ResolveConnectionKey(ConnectionKey);
        _gateway = new LoopbackGateway(GatewayPort, resolvedConnectionKey, AuthSessionId);
        _gateway.LegacyAdmissionsRemaining = legacyAdmissions;
        GameObject clientObject = new("UDP guild matrix Client");
        _createdObjects.Add(clientObject);
        Client client = clientObject.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", GatewayPort);
        SetPrivateField(client, "_userId", UserId);
        SetPrivateField(client, "_authToken", AuthToken);
        guild = EnsureComponent<ClientGuildSystem>(clientObject);
        InvokeLifecycle(guild, "Start");
        ClientInventorySystem inventory = EnsureComponent<ClientInventorySystem>(clientObject);
        ClientStatusSystem status = EnsureComponent<ClientStatusSystem>(clientObject);
        ClientQuestSystem quest = EnsureComponent<ClientQuestSystem>(clientObject);
        ClientSkillSystem skill = EnsureComponent<ClientSkillSystem>(clientObject);
        client.AddPacketHandler(inventory);
        client.AddPacketHandler(status);
        client.AddPacketHandler(quest);
        client.AddPacketHandler(skill);
        client.AddPacketHandler(guild);
        Assert.IsTrue(client.BeginProgressReconnect(out string error), error);
        ClientGuildSystem acceptedGuild = guild;
        PumpUntil(client, "guild matrix admission", () => legacyAdmissions > 0
            ? client.CurrentSessionState == Client.SessionState.Connected
            : acceptedGuild.Protocol2Active);
        return client;
    }

    private void ExecuteGuildOperation(Client client, ClientGuildSystem guild, string operation, Action send, long revision, bool hasGuild)
    {
        int before = _gateway.GuildCommands.Count;
        send?.Invoke();
        PumpUntil(client, operation + " UDP packet", () => _gateway.GuildCommands.Count == before + 1);
        LoopbackGateway.ReceivedGuildCommand command = _gateway.GuildCommands[before];
        Assert.AreEqual(operation, command.Operation);
        Assert.IsNotNull(client.PendingGuildCommand);
        _gateway.SendGuildState(command.OperationId, revision, hasGuild);
        PumpUntil(client, operation + " state", () => guild.Protocol2Snapshot.IsKnown && guild.Protocol2Snapshot.Revision == revision);
        _gateway.SendGuildChangedTerminal(command.Operation, command.OperationId, revision);
        PumpUntil(client, operation + " terminal", () => client.PendingGuildCommand == null);
    }

    private static T EnsureComponent<T>(GameObject gameObject) where T : MonoBehaviour
    {
        T component = gameObject.GetComponent<T>();
        if (component != null)
            return component;
        component = gameObject.AddComponent<T>();
        InvokeLifecycle(component, "Awake");
        return component;
    }

    private void PumpUntil(Client client, string phase, Func<bool> complete)
    {
        Stopwatch timeout = Stopwatch.StartNew();
        while (!complete())
        {
            _gateway.Poll();
            client.NetManager.PollEvents();
            Thread.Sleep(1);
            if (timeout.ElapsedMilliseconds > 5000)
                Assert.Fail("Timed out waiting for loopback UDP progress: " + phase +
                    "; gatewayPeer=" + _gateway.HasPeer + "; hello=" + _gateway.HelloCount + "; clientConnected=" + client.IsConnected +
                    "; recoveryRequired=" + client.RecoveryRequired + "; sessionIdSet=" + !string.IsNullOrEmpty(client.SessionId) +
                    "; clientPeer=" + (client.NetManager.FirstPeer != null) + "; connectionRequests=" + _gateway.ConnectionRequests +
                    "; gatewayConnected=" + _gateway.PeerConnectedCount + "; gatewayDisconnected=" + _gateway.PeerDisconnectedCount);
        }
    }

    private void PumpFor(Client client, int milliseconds)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < milliseconds)
        {
            _gateway.Poll();
            client.NetManager.PollEvents();
            Thread.Sleep(1);
        }
    }

    private static void InvokeGuildCallback(ClientGuildSystem guild, string methodName, object packet, NetPeer peer)
    {
        MethodInfo method = typeof(ClientGuildSystem).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, methodName + " callback must be registered.");
        method.Invoke(guild, new[] { packet, peer });
    }

    private static bool IsCurrentLegacyBinding(Client client)
    {
        NetPeer peer = CurrentClientPeer(client);
        return (bool)typeof(Client).GetMethod("IsCurrentLegacyGuildBinding", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(client, new object[] { peer });
    }

    private static NetPeer CurrentClientPeer(Client client) => (NetPeer)GetPrivateField(client, "serverPeer");

    private static void DeliverLegacyGuildSnapshot(ClientGuildSystem guild, NetPeer peer)
    {
        InvokeGuildCallback(guild, "OnGuildState", new GuildStatePacket
        {
            GuildId = "guild-legacy", Name = "Legacy Guild", MasterUserId = UserId, MemberCount = 1,
        }, peer);
        Assert.AreEqual("guild-legacy", guild.GuildId);
        InvokeGuildCallback(guild, "OnGuildMemberState", new GuildMemberStatePacket
        {
            GuildId = "guild-legacy", MemberIndex = 0, UserId = UserId, ZoneName = "Zone", IsMaster = true, IsOnline = true,
        }, peer);
        InvokeGuildCallback(guild, "OnGuildInvite", new GuildInvitePacket
        {
            GuildId = "invite-legacy", GuildName = "Invite Legacy", FromUserId = "owner", ExpiresInSec = 60,
        }, peer);
        InvokeGuildCallback(guild, "OnGuildCandidate", new GuildCandidatePacket
        {
            CandidateIndex = 0, CandidateCount = 1, UserId = "candidate", ZoneName = "Zone",
        }, peer);
    }

    private static bool IsPacketHandlerRegistered(Client client, ClientGuildSystem guild)
    {
        var field = typeof(NetworkManagerBase).GetField("registeredHandlers", BindingFlags.Instance | BindingFlags.NonPublic);
        var handlers = field.GetValue(client) as System.Collections.IEnumerable;
        foreach (object handler in handlers)
            if (ReferenceEquals(handler, guild))
                return true;
        return false;
    }

    private static void SetPrivateField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(instance, value);

    private static object GetPrivateField(object instance, string name)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance);

    private static void InvokeLifecycle(object instance, string methodName)
        => instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(instance, null);

    private static bool InvokeTrySend(Client client, string operation, IClientProgressCommandPacket packet)
        => (bool)typeof(Client).GetMethod("TrySendProgressCommand", BindingFlags.Instance | BindingFlags.Public)
            ?.MakeGenericMethod(packet.GetType()).Invoke(client, new object[] { operation, packet });

    private static IEnumerable<(string Operation, IClientProgressCommandPacket Packet)> InvalidTypeCases()
    {
        yield return ("UseItem", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("DiscardItem", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("Craft", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("Gather", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("Equip", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("Unequip", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("Buy", new InventoryUseRequestPacket { SlotIndex = 0 });
        yield return ("Sell", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("SetCharacterClass", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("AcceptQuest", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("AbandonQuest", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("ClaimQuestReward", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("UnlockSkill", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
        yield return ("AssignSkillLoadout", new ShopBuyRequestPacket { ItemId = "p", Count = 1 });
    }

    private static IEnumerable<(string Operation, IClientProgressCommandPacket Packet)> InvalidScalarCases()
    {
        yield return ("UseItem", new InventoryUseRequestPacket { SlotIndex = 24 });
        yield return ("DiscardItem", new InventoryDiscardRequestPacket { SlotIndex = 0, Count = 0 });
        yield return ("Craft", new CraftRequestPacket { RecipeId = new string('x', 129) });
        yield return ("Gather", new GatherRequestPacket { GatherNodeId = "bad\ud800" });
        yield return ("Equip", new EquipmentEquipRequestPacket { SlotIndex = -1 });
        yield return ("Unequip", new EquipmentUnequipRequestPacket { EquipSlot = 3 });
        yield return ("Buy", new ShopBuyRequestPacket { ItemId = new string('\u00e9', 65), Count = 1 });
        yield return ("Sell", new ShopSellRequestPacket { SlotIndex = 0, Count = 0 });
        yield return ("SetCharacterClass", new CharacterClassChangeRequestPacket { Class = 4 });
        yield return ("AcceptQuest", new QuestAcceptRequestPacket { QuestId = string.Empty });
        yield return ("AbandonQuest", new QuestAbandonRequestPacket { QuestId = string.Empty });
        yield return ("ClaimQuestReward", new QuestClaimRequestPacket { QuestId = string.Empty });
        yield return ("UnlockSkill", new SkillUnlockRequestPacket { SkillId = string.Empty });
        yield return ("AssignSkillLoadout", new SkillLoadoutAssignRequestPacket { Slot = 6, SkillId = "skill" });
    }

    private sealed class LoopbackGateway : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        private readonly NetManager _manager;
        private readonly NetPacketProcessor _processor = new();
        private readonly NetDataWriter _writer = new();
        private readonly string _authSessionId;
        private NetPeer _peer;
        private byte[] _currentControlBytes;
        private ProgressStateBatchBeginPacket _openInvalidation;
        private long _nextBatchSequence = 1;
        private long _nextGuildSequence = 1;

        public LoopbackGateway(int port, string connectionKey, string authSessionId)
        {
            _authSessionId = authSessionId;
            AdmissionSessionId = authSessionId;
            _listener.ConnectionRequestEvent += request => { ConnectionRequests++; request.AcceptIfKey(connectionKey); };
            _listener.PeerConnectedEvent += peer => { PeerConnectedCount++; _peer = peer; };
            _listener.PeerDisconnectedEvent += (peer, _) =>
            {
                PeerDisconnectedCount++;
                LastDisconnectedPeer = peer;
                if (_peer == peer)
                    _peer = null;
            };
            _listener.NetworkReceiveEvent += (peer, reader, channel, _) =>
            {
                try
                {
                    if (channel != NetworkManagerBase.ControlChannel)
                        return;
                    _currentControlBytes = reader.GetRemainingBytes();
                    _processor.ReadAllPackets(new NetDataReader(_currentControlBytes), peer);
                }
                finally
                {
                    reader.Recycle();
                }
            };

            _processor.SubscribeReusable<SessionHello2Packet, NetPeer>(OnHello);
            _processor.SubscribeReusable<SessionHelloTradePacket, NetPeer>(OnTradeHello);
            _processor.SubscribeReusable<InventoryDiscardRequestPacket, NetPeer>(OnDiscard);
            _processor.SubscribeReusable<InventoryUseRequestPacket, NetPeer>((packet, _) => Record("UseItem", packet, packet.SlotIndex.ToString()));
            _processor.SubscribeReusable<CraftRequestPacket, NetPeer>((packet, _) => Record("Craft", packet, packet.RecipeId));
            _processor.SubscribeReusable<GatherRequestPacket, NetPeer>((packet, _) => Record("Gather", packet, packet.GatherNodeId));
            _processor.SubscribeReusable<EquipmentEquipRequestPacket, NetPeer>((packet, _) => Record("Equip", packet, packet.SlotIndex.ToString()));
            _processor.SubscribeReusable<EquipmentUnequipRequestPacket, NetPeer>((packet, _) => Record("Unequip", packet, packet.EquipSlot.ToString()));
            _processor.SubscribeReusable<ShopBuyRequestPacket, NetPeer>((packet, _) => Record("Buy", packet, packet.ItemId + "/" + packet.Count));
            _processor.SubscribeReusable<ShopSellRequestPacket, NetPeer>((packet, _) => Record("Sell", packet, packet.SlotIndex + "/" + packet.Count));
            _processor.SubscribeReusable<CharacterClassChangeRequestPacket, NetPeer>((packet, _) => Record("SetCharacterClass", packet, packet.Class.ToString()));
            _processor.SubscribeReusable<QuestAcceptRequestPacket, NetPeer>((packet, _) => Record("AcceptQuest", packet, packet.QuestId));
            _processor.SubscribeReusable<QuestAbandonRequestPacket, NetPeer>((packet, _) => Record("AbandonQuest", packet, packet.QuestId));
            _processor.SubscribeReusable<QuestClaimRequestPacket, NetPeer>((packet, _) => Record("ClaimQuestReward", packet, packet.QuestId));
            _processor.SubscribeReusable<SkillUnlockRequestPacket, NetPeer>((packet, _) => Record("UnlockSkill", packet, packet.SkillId));
            _processor.SubscribeReusable<SkillLoadoutAssignRequestPacket, NetPeer>((packet, _) => Record("AssignSkillLoadout", packet, packet.Slot + "/" + packet.SkillId));
            _processor.SubscribeReusable<GuildCreateRequest2Packet, NetPeer>((packet, _) =>
            {
                GuildCommandBytes.Add((byte[])_currentControlBytes.Clone());
                GuildCommands.Add(new ReceivedGuildCommand("Create", packet.CanonicalOperationId, packet.Name));
            });
            _processor.SubscribeReusable<GuildAcceptInviteRequest2Packet, NetPeer>((packet, _) =>
                RecordGuild("AcceptInvite", packet.CanonicalOperationId, packet.GuildId + "/" + packet.FromUserId + "/" + packet.InviteRevision));
            _processor.SubscribeReusable<GuildLeaveRequest2Packet, NetPeer>((packet, _) => RecordGuild("Leave", packet.CanonicalOperationId, string.Empty));
            _processor.SubscribeReusable<GuildKickRequest2Packet, NetPeer>((packet, _) => RecordGuild("Kick", packet.CanonicalOperationId, packet.TargetUserId));
            _processor.SubscribeReusable<GuildDeclineInviteRequest2Packet, NetPeer>((_, _) => { });
            _manager = new NetManager(_listener);
            _manager.ChannelsCount = NetworkManagerBase.ChannelCount;
            Assert.IsTrue(_manager.Start(port), "loopback Gateway must bind the client default UDP port.");
        }

        public int HelloCount { get; private set; }
        public int TradeHelloCount { get; private set; }
        public int LegacyAdmissionsRemaining { get; set; }
        public int ConnectionRequests { get; private set; }
        public int PeerConnectedCount { get; private set; }
        public int PeerDisconnectedCount { get; private set; }
        public bool HasPeer => _peer != null;
        public NetPeer LastDisconnectedPeer { get; private set; }
        public string AdmissionSessionId { get; set; }
        public long AdmissionProgressRevision { get; set; }
        public List<string> HelloUserIds { get; } = new();
        public List<string> HelloAuthTokens { get; } = new();
        public List<byte[]> CommandBytes { get; } = new();
        public List<ReceivedProgressCommand> Commands { get; } = new();
        public int UnknownTerminalCount { get; private set; }
        public int CommandBundleCount { get; private set; }
        public int SentTerminalCount { get; private set; }
        public int GuildTerminalCount { get; private set; }
        public List<ReceivedGuildCommand> GuildCommands { get; } = new();
        public List<byte[]> GuildCommandBytes { get; } = new();

        public void Poll() => _manager.PollEvents();

        public void DisconnectCurrentPeer()
        {
            if (_peer != null)
                _peer.Disconnect();
        }

        public void SetNextBatchSequence(long sequence) => _nextBatchSequence = sequence;
        public void SetNextGuildSequence(long sequence) => _nextGuildSequence = sequence;

        public void SendRecordedReplayTerminal()
        {
            Assert.IsNotNull(_peer, "reconnected peer must exist before terminal delivery.");
            SentTerminalCount++;
            Send(_peer, new ProgressTerminalPacket
            {
                ProtocolVersion = 2,
                Operation = "DiscardItem",
                Outcome = "Ok",
                Recorded = true,
                CommandEpoch = 7,
                RequestedSequence = 11,
                NextSequence = 12,
                ProgressRevision = 0,
            });
        }

        public void SendGuildState(string sourceOperationId, long revision, bool hasGuild = true)
        {
            long sequence = _nextGuildSequence++;
            if (!hasGuild)
            {
                Send(_peer, new GuildState2BeginPacket { ProtocolVersion = 2, BatchSequence = sequence, MemberCount = 0, SourceOperationId = sourceOperationId });
                Send(_peer, new GuildState2EndPacket { ProtocolVersion = 2, BatchSequence = sequence, MemberCount = 0, SourceOperationId = sourceOperationId });
                return;
            }
            Send(_peer, new GuildState2BeginPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = "guild-udp",
                Revision = revision, Name = "Guild UDP", MasterUserId = UserId, MemberCount = 1, SourceOperationId = sourceOperationId });
            Send(_peer, new GuildState2MemberPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = "guild-udp",
                Revision = revision, MemberIndex = 0, JoinOrder = 1, UserId = UserId, ZoneName = "Zone", IsOnline = true });
            Send(_peer, new GuildState2EndPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = "guild-udp",
                Revision = revision, MemberCount = 1, SourceOperationId = sourceOperationId });
        }

        public void SendGuildChangedTerminal(string operationId)
            => SendGuildChangedTerminal("Create", operationId, 1);

        public void SendGuildChangedTerminal(string operation, string operationId, long revision)
        {
            GuildTerminalCount++;
            Send(_peer, new GuildTerminal2Packet { ProtocolVersion = 2, Operation = operation, OperationId = operationId,
                Outcome = "Changed", Recorded = true, GuildId = "guild-udp", Revision = revision });
        }

        public void SendGuildInvite(string guildId, string guildName, string fromUserId, long revision, int expiresInSec)
            => Send(_peer, new GuildInviteDelivery2Packet { ProtocolVersion = 2, GuildId = guildId, GuildName = guildName,
                FromUserId = fromUserId, InviteRevision = revision, ExpiresInSec = expiresInSec });

        public void SendLegacyCandidate(int index, int count, string userId, string zoneName)
            => Send(_peer, new GuildCandidatePacket { CandidateIndex = index, CandidateCount = count, UserId = userId, ZoneName = zoneName });

        public void SendLegacyGuildState(string guildId, string name, string masterUserId, int memberCount)
            => Send(_peer, new GuildStatePacket { GuildId = guildId, Name = name, MasterUserId = masterUserId, MemberCount = memberCount });

        public void SendLegacyGuildMember(string guildId, int memberIndex, string userId, string zoneName, bool isMaster, bool isOnline)
            => Send(_peer, new GuildMemberStatePacket { GuildId = guildId, MemberIndex = memberIndex, UserId = userId, ZoneName = zoneName,
                IsMaster = isMaster, IsOnline = isOnline });

        public void SendLegacyGuildInvite(string guildId, string guildName, string fromUserId, int expiresInSec)
            => Send(_peer, new GuildInvitePacket { GuildId = guildId, GuildName = guildName, FromUserId = fromUserId, ExpiresInSec = expiresInSec });

        public void SendUnknownTerminal(ReceivedProgressCommand command)
        {
            UnknownTerminalCount++;
            SentTerminalCount++;
            Send(_peer, new ProgressTerminalPacket
            {
                ProtocolVersion = command.ProtocolVersion, Operation = command.Operation, Outcome = "Unknown", Recorded = false,
                CommandEpoch = command.CommandEpoch, RequestedSequence = command.Sequence, NextSequence = command.Sequence,
                ProgressRevision = command.ExpectedProgressRevision,
            });
        }

        public void SendCommandStateBundle(ReceivedProgressCommand command, int mask, long revision)
        {
            CommandBundleCount++;
            var begin = new ProgressStateBatchBeginPacket
            {
                ProtocolVersion = 2, BatchSequence = NextBatchSequence(), Kind = 2, Operation = command.Operation,
                CommandEpoch = command.CommandEpoch, RequestedSequence = command.Sequence, ProgressRevision = revision,
                ChangedDomainMask = mask,
                InventorySlotCount = (mask & 1) != 0 ? 24 : 0, EquipmentSlotCount = (mask & 2) != 0 ? 3 : 0,
                CurrencyCount = (mask & 4) != 0 ? 1 : 0, StatusCount = (mask & 8) != 0 ? 1 : 0,
                QuestCount = (mask & 16) != 0 ? Client.CatalogQuestCount : 0, QuestObjectiveCount = (mask & 16) != 0 ? Client.CatalogQuestObjectiveCount : 0,
                SkillCount = (mask & 32) != 0 ? 10 : 0, SkillLoadoutCount = (mask & 32) != 0 ? 6 : 0,
                CompendiumCount = (mask & 64) != 0 ? Client.CatalogItemCount : 0,
            };
            Send(_peer, begin);
            SendMutableStateForMask(_peer, mask, revision);
            Send(_peer, new ProgressStateBatchEndPacket
            {
                ProtocolVersion = begin.ProtocolVersion, BatchSequence = begin.BatchSequence, Kind = begin.Kind, Operation = begin.Operation,
                CommandEpoch = begin.CommandEpoch, RequestedSequence = begin.RequestedSequence, ProgressRevision = begin.ProgressRevision,
                ChangedDomainMask = begin.ChangedDomainMask, InventorySlotCount = begin.InventorySlotCount, EquipmentSlotCount = begin.EquipmentSlotCount,
                CurrencyCount = begin.CurrencyCount, StatusCount = begin.StatusCount, QuestCount = begin.QuestCount, QuestObjectiveCount = begin.QuestObjectiveCount,
                SkillCount = begin.SkillCount, SkillLoadoutCount = begin.SkillLoadoutCount, CompendiumCount = begin.CompendiumCount,
                ShopCatalogCount = 0, RecipeCount = 0, RecipeIngredientCount = 0,
            });
        }

        public void SendRecordedOkTerminal(ReceivedProgressCommand command, long revision)
        {
            SentTerminalCount++;
            Send(_peer, new ProgressTerminalPacket
            {
                ProtocolVersion = command.ProtocolVersion, Operation = command.Operation, Outcome = "Ok", Recorded = true,
                CommandEpoch = command.CommandEpoch, RequestedSequence = command.Sequence, NextSequence = command.Sequence + 1,
                ProgressRevision = revision,
            });
        }

        public void SendInvalidationBeginAndState(long revision)
        {
            Assert.IsNull(_openInvalidation, "only one invalidation batch may be open.");
            _openInvalidation = new ProgressStateBatchBeginPacket
            {
                ProtocolVersion = 2, BatchSequence = NextBatchSequence(), Kind = 3, Operation = string.Empty,
                CommandEpoch = 0, RequestedSequence = 0, ProgressRevision = revision, ChangedDomainMask = 127,
                InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1,
                QuestCount = Client.CatalogQuestCount, QuestObjectiveCount = Client.CatalogQuestObjectiveCount, SkillCount = Client.CatalogSkillCount, SkillLoadoutCount = 6,
                CompendiumCount = Client.CatalogItemCount, ShopCatalogCount = 0, RecipeCount = 0, RecipeIngredientCount = 0,
            };
            Send(_peer, _openInvalidation);
            SendMutableFullState(_peer, revision);
        }

        public void SendInvalidationEnd()
        {
            Assert.IsNotNull(_openInvalidation, "invalidation End requires a matching Begin.");
            SendBatchEnd(_peer, _openInvalidation);
            _openInvalidation = null;
        }

        public void SendMalformedCommandBatch(ReceivedProgressCommand command, int malformedCase)
        {
            ProgressStateBatchBeginPacket begin = CreateCommandBegin(command);
            Send(_peer, begin);
            switch (malformedCase)
            {
                case 0:
                    var nested = CreateCommandBegin(command);
                    Send(_peer, nested);
                    break;
                case 1:
                    SendBatchEnd(_peer, begin);
                    break;
                case 2:
                    Send(_peer, new InventorySlotStatePacket { SlotIndex = 0, ItemId = "potion", Count = 5 });
                    Send(_peer, new InventorySlotStatePacket { SlotIndex = 0, ItemId = "potion", Count = 6 });
                    SendBatchEnd(_peer, begin);
                    break;
                default:
                    Assert.Fail("Unknown malformed batch case.");
                    break;
            }
        }

        public void Dispose() => _manager?.Stop();

        private void OnHello(SessionHello2Packet packet, NetPeer peer)
        {
            _nextBatchSequence = 1;
            _nextGuildSequence = 1;
            HelloCount++;
            HelloUserIds.Add(packet.UserId);
            HelloAuthTokens.Add(packet.AuthToken);
            if (LegacyAdmissionsRemaining > 0)
            {
                LegacyAdmissionsRemaining--;
                Send(peer, new SessionAcceptedPacket { SessionId = AdmissionSessionId, ZoneId = 1, ProtocolVersion = 1 });
                return;
            }
            SendFullAdmission(peer, HelloCount == 1 ? 7 : 8, HelloCount == 1 ? 11 : 29);
        }

        private void OnTradeHello(SessionHelloTradePacket _, NetPeer peer)
        {
            TradeHelloCount++;
            Send(peer, new SessionAcceptedPacket { SessionId = AdmissionSessionId, ZoneId = -1 });
        }

        private void OnDiscard(InventoryDiscardRequestPacket packet, NetPeer _)
        {
            CommandBytes.Add((byte[])_currentControlBytes.Clone());
            Record("DiscardItem", packet, packet.SlotIndex + "/" + packet.Count);
        }

        private void Record(string operation, IClientProgressCommandPacket packet, string payload)
            => Commands.Add(new ReceivedProgressCommand(operation, payload, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision));

        private ProgressStateBatchBeginPacket CreateCommandBegin(ReceivedProgressCommand command)
            => new()
            {
                ProtocolVersion = 2, BatchSequence = NextBatchSequence(), Kind = 2, Operation = command.Operation,
                CommandEpoch = command.CommandEpoch, RequestedSequence = command.Sequence, ProgressRevision = command.ExpectedProgressRevision + 1,
                ChangedDomainMask = 1, InventorySlotCount = 1,
            };

        private void SendMutableFullState(NetPeer peer, long revision)
        {
            for (int i = 0; i < 24; i++) Send(peer, new InventorySlotStatePacket { SlotIndex = i, ItemId = i == 0 ? "potion" : string.Empty, Count = i == 0 ? revision + 2 : 0 });
            for (int i = 0; i < 3; i++) Send(peer, new EquipmentSlotStatePacket { EquipSlot = i, ItemId = string.Empty });
            Send(peer, new CurrencyStatePacket { Gold = 10 + revision });
            Send(peer, new StatusStatePacket { Level = (int)revision + 1, ExperienceToNextLevel = 100, MaxHealth = 100, CurrentHealth = 100, MaxMana = 50, CurrentMana = 50, Attack = 10, Class = 0 });
            SendQuests(peer);
            for (int i = 0; i < 10; i++) Send(peer, new SkillStatePacket { SkillId = "skill-" + i, Name = "Skill", Description = "invalidation" });
            for (int i = 0; i < 6; i++) Send(peer, new SkillLoadoutStatePacket { Slot = i, SkillId = string.Empty });
            for (int i = 0; i < Client.CatalogItemCount; i++) Send(peer, new CompendiumEntryStatePacket { EntryId = "entry-" + i, Name = "Entry" });
        }

        private void SendMutableStateForMask(NetPeer peer, int mask, long revision)
        {
            if ((mask & 1) != 0)
                for (int i = 0; i < 24; i++) Send(peer, new InventorySlotStatePacket { SlotIndex = i, ItemId = i == 0 ? "potion" : string.Empty, Count = i == 0 ? revision + 2 : 0 });
            if ((mask & 2) != 0)
                for (int i = 0; i < 3; i++) Send(peer, new EquipmentSlotStatePacket { EquipSlot = i, ItemId = i == 0 ? "sword" : string.Empty });
            if ((mask & 4) != 0) Send(peer, new CurrencyStatePacket { Gold = 10 + revision });
            if ((mask & 8) != 0) Send(peer, new StatusStatePacket { Level = (int)revision + 1, ExperienceToNextLevel = 100, MaxHealth = 100, CurrentHealth = 100, MaxMana = 50, CurrentMana = 50, Attack = 10, Class = 1 });
            if ((mask & 16) != 0) SendQuests(peer);
            if ((mask & 32) != 0)
            {
                for (int i = 0; i < 10; i++) Send(peer, new SkillStatePacket { SkillId = "skill-" + i, Name = "Skill", Description = "matrix" });
                for (int i = 0; i < 6; i++) Send(peer, new SkillLoadoutStatePacket { Slot = i, SkillId = string.Empty });
            }
            if ((mask & 64) != 0)
                for (int i = 0; i < Client.CatalogItemCount; i++) Send(peer, new CompendiumEntryStatePacket { EntryId = "entry-" + i, Name = "Entry" });
        }

        private void SendBatchEnd(NetPeer peer, ProgressStateBatchBeginPacket begin)
            => Send(peer, new ProgressStateBatchEndPacket
            {
                ProtocolVersion = begin.ProtocolVersion, BatchSequence = begin.BatchSequence, Kind = begin.Kind, Operation = begin.Operation,
                CommandEpoch = begin.CommandEpoch, RequestedSequence = begin.RequestedSequence, ProgressRevision = begin.ProgressRevision,
                ChangedDomainMask = begin.ChangedDomainMask, InventorySlotCount = begin.InventorySlotCount, EquipmentSlotCount = begin.EquipmentSlotCount,
                CurrencyCount = begin.CurrencyCount, StatusCount = begin.StatusCount, QuestCount = begin.QuestCount, QuestObjectiveCount = begin.QuestObjectiveCount,
                SkillCount = begin.SkillCount, SkillLoadoutCount = begin.SkillLoadoutCount, CompendiumCount = begin.CompendiumCount,
                ShopCatalogCount = begin.ShopCatalogCount, RecipeCount = begin.RecipeCount, RecipeIngredientCount = begin.RecipeIngredientCount,
            });

        private void SendFullAdmission(NetPeer peer, long epoch, long nextSequence)
        {
            const int inventory = 24, equipment = 3, currency = 1, status = 1, quest = Client.CatalogQuestCount, objective = Client.CatalogQuestObjectiveCount;
            const int skill = Client.CatalogSkillCount, loadout = 6, compendium = Client.CatalogItemCount, catalog = Client.CatalogItemCount, recipe = Client.CatalogRecipeCount, ingredient = Client.CatalogRecipeIngredientCount;
            var begin = new ProgressStateBatchBeginPacket
            {
                ProtocolVersion = 2, BatchSequence = NextBatchSequence(), Kind = 1, Operation = string.Empty,
                CommandEpoch = 0, RequestedSequence = 0, ProgressRevision = AdmissionProgressRevision, ChangedDomainMask = 255,
                InventorySlotCount = inventory, EquipmentSlotCount = equipment, CurrencyCount = currency, StatusCount = status,
                QuestCount = quest, QuestObjectiveCount = objective, SkillCount = skill, SkillLoadoutCount = loadout,
                CompendiumCount = compendium, ShopCatalogCount = catalog, RecipeCount = recipe, RecipeIngredientCount = ingredient,
            };
            Send(peer, begin);
            for (int i = 0; i < inventory; i++) Send(peer, new InventorySlotStatePacket { SlotIndex = i, ItemId = i == 0 ? "potion" : string.Empty, Count = i == 0 ? 2 : 0 });
            for (int i = 0; i < equipment; i++) Send(peer, new EquipmentSlotStatePacket { EquipSlot = i, ItemId = string.Empty });
            Send(peer, new CurrencyStatePacket { Gold = 10 });
            Send(peer, new StatusStatePacket { Level = 1, ExperienceToNextLevel = 100, MaxHealth = 100, CurrentHealth = 100, MaxMana = 50, CurrentMana = 50, Attack = 10, Class = 0 });
            SendQuests(peer);
            for (int i = 0; i < skill; i++) Send(peer, new SkillStatePacket { SkillId = "skill-" + i, Name = "Skill", Description = "fixture" });
            for (int i = 0; i < loadout; i++) Send(peer, new SkillLoadoutStatePacket { Slot = i, SkillId = string.Empty });
            for (int i = 0; i < compendium; i++) Send(peer, new CompendiumEntryStatePacket { EntryId = "entry-" + i, Name = "Entry" });
            for (int i = 0; i < catalog; i++) Send(peer, new ShopCatalogEntryPacket { ItemId = "catalog-" + i, Name = "Catalog", EquipSlot = -1, MaxStack = 99 });
            for (int i = 0; i < recipe; i++)
            {
                string recipeId = "recipe-" + i;
                Send(peer, new RecipeStatePacket { RecipeId = recipeId, Name = "Recipe", ResultItemId = "result", ResultCount = 1, IngredientCount = 2 });
                Send(peer, new RecipeIngredientStatePacket { RecipeId = recipeId, IngredientIndex = 0, ItemId = "ingredient-a", Count = 1 });
                Send(peer, new RecipeIngredientStatePacket { RecipeId = recipeId, IngredientIndex = 1, ItemId = "ingredient-b", Count = 1 });
            }
            Send(peer, new ProgressStateBatchEndPacket
            {
                ProtocolVersion = begin.ProtocolVersion, BatchSequence = begin.BatchSequence, Kind = begin.Kind, Operation = begin.Operation,
                CommandEpoch = begin.CommandEpoch, RequestedSequence = begin.RequestedSequence, ProgressRevision = begin.ProgressRevision,
                ChangedDomainMask = begin.ChangedDomainMask, InventorySlotCount = begin.InventorySlotCount, EquipmentSlotCount = begin.EquipmentSlotCount,
                CurrencyCount = begin.CurrencyCount, StatusCount = begin.StatusCount, QuestCount = begin.QuestCount, QuestObjectiveCount = begin.QuestObjectiveCount,
                SkillCount = begin.SkillCount, SkillLoadoutCount = begin.SkillLoadoutCount, CompendiumCount = begin.CompendiumCount,
                ShopCatalogCount = begin.ShopCatalogCount, RecipeCount = begin.RecipeCount, RecipeIngredientCount = begin.RecipeIngredientCount,
            });
            Send(peer, new SessionAcceptedPacket { SessionId = AdmissionSessionId, ZoneId = 1, ProtocolVersion = 2, CommandEpoch = epoch, NextSequence = nextSequence, ProgressRevision = AdmissionProgressRevision });
        }

        private void SendQuests(NetPeer peer)
        {
            Send(peer, new QuestStatePacket { QuestId = "quest-0", Status = 0, Title = "Quest", Summary = "fixture", ObjectiveCount = 2 });
            Send(peer, new QuestObjectiveStatePacket { QuestId = "quest-0", ObjectiveIndex = 0, Description = "one", Required = 1 });
            Send(peer, new QuestObjectiveStatePacket { QuestId = "quest-0", ObjectiveIndex = 1, Description = "two", Required = 1 });
            Send(peer, new QuestStatePacket { QuestId = "quest-1", Status = 0, Title = "Quest", Summary = "fixture", ObjectiveCount = 1 });
            Send(peer, new QuestObjectiveStatePacket { QuestId = "quest-1", ObjectiveIndex = 0, Description = "one", Required = 1 });
            Send(peer, new QuestStatePacket { QuestId = "quest-2", Status = 0, Title = "Quest", Summary = "fixture", ObjectiveCount = 1 });
            Send(peer, new QuestObjectiveStatePacket { QuestId = "quest-2", ObjectiveIndex = 0, Description = "one", Required = 1 });
            // 残りを catalog 相当のクエスト数 / 目的数（Client の固定件数）に揃える。
            int remainingObjectives = Client.CatalogQuestObjectiveCount - 4;
            for (int quest = 3; quest < Client.CatalogQuestCount; quest++)
            {
                int objectives = remainingObjectives / (Client.CatalogQuestCount - quest);
                remainingObjectives -= objectives;
                Send(peer, new QuestStatePacket { QuestId = "quest-" + quest, Status = 0, Title = "Quest", Summary = "fixture", ObjectiveCount = objectives });
                for (int objective = 0; objective < objectives; objective++)
                    Send(peer, new QuestObjectiveStatePacket { QuestId = "quest-" + quest, ObjectiveIndex = objective, Description = "one", Required = 1 });
            }
        }

        private long NextBatchSequence() => _nextBatchSequence++;

        private void Send<T>(NetPeer peer, T packet) where T : class, new()
        {
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
        }

        public sealed class ReceivedProgressCommand
        {
            public ReceivedProgressCommand(string operation, string payload, int protocolVersion, long commandEpoch, long sequence, long expectedProgressRevision)
            {
                Operation = operation;
                Payload = payload;
                ProtocolVersion = protocolVersion;
                CommandEpoch = commandEpoch;
                Sequence = sequence;
                ExpectedProgressRevision = expectedProgressRevision;
            }

            public string Operation { get; }
            public string Payload { get; }
            public int ProtocolVersion { get; }
            public long CommandEpoch { get; }
            public long Sequence { get; }
            public long ExpectedProgressRevision { get; }
        }

        private void RecordGuild(string operation, string operationId, string payload)
        {
            GuildCommandBytes.Add((byte[])_currentControlBytes.Clone());
            GuildCommands.Add(new ReceivedGuildCommand(operation, operationId, payload));
        }

        public sealed class ReceivedGuildCommand
        {
            public ReceivedGuildCommand(string operation, string operationId, string payload)
            {
                Operation = operation;
                OperationId = operationId;
                Payload = payload;
            }

            public string Operation { get; }
            public string OperationId { get; }
            public string Payload { get; }
        }
    }
}
