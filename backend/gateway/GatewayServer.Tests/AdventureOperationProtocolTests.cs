using LiteNetLib.Utils;
using System;

namespace GatewayServer.Tests;

public sealed class AdventureOperationProtocolTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RecoveryCoordinator_AnySyncOrPermitFailure_CleansUpOnce(int failureIndex)
    {
        int sent = 0, commits = 0, revokes = 0, disconnects = 0;
        var sends = new Func<bool>[]
        {
            () => ++sent != failureIndex + 1,
            () => ++sent != failureIndex + 1,
            () => ++sent != failureIndex + 1,
            () => ++sent != failureIndex + 1,
            () => ++sent != failureIndex + 1,
        };
        var coordinator = new AdventureRecoveryCoordinator(sends,
            () => { commits++; return true; }, () => revokes++, () => disconnects++);

        Assert.False(coordinator.Execute());
        Assert.Equal(0, commits);
        Assert.Equal(1, revokes);
        Assert.Equal(1, disconnects);
        Assert.Equal(failureIndex + 1, sent);
    }

    [Fact]
    public void RecoveryCoordinator_AllSendsCommitOnceWithoutCleanup()
    {
        int commits = 0, revokes = 0, disconnects = 0;
        var coordinator = new AdventureRecoveryCoordinator(
            [() => true, () => true, () => true, () => true, () => true], () => { commits++; return true; },
            () => revokes++, () => disconnects++);
        Assert.True(coordinator.Execute());
        Assert.Equal(1, commits);
        Assert.Equal(0, revokes);
        Assert.Equal(0, disconnects);
    }
    [Fact]
    public void InitialPermit_IsBlockedUntilZoneReadyAndFullSyncAreBothComplete()
    {
        Assert.False(AdventurePermitIssueBoundary.CanIssueInitialPermit(zoneReady: false, fullSyncSent: false));
        Assert.False(AdventurePermitIssueBoundary.CanIssueInitialPermit(zoneReady: true, fullSyncSent: false));
        Assert.False(AdventurePermitIssueBoundary.CanIssueInitialPermit(zoneReady: false, fullSyncSent: true));
        Assert.True(AdventurePermitIssueBoundary.CanIssueInitialPermit(zoneReady: true, fullSyncSent: true));
    }

    [Fact]
    public void PermitAuthority_RenewsBeyondFifteenMinutes_AndRejectsOldGatewayFence()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime issuedAt = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        SessionOwnershipLookup ownership = Owned(session, "gateway-a", issuedAt, fence: 41);

        IssuedAdventureOperationPermit initial = authority.Issue(session, 7, issuedAt, "gateway-a");
        var request = RequestFor(initial);
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.Validate(request, session, issuedAt.AddMinutes(15), "gateway-a", ownership, out _));

        IssuedAdventureOperationPermit renewed = authority.Issue(session, initial.Epoch, issuedAt.AddMinutes(15), "gateway-a");
        Assert.Equal(initial.Epoch, renewed.Epoch);
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.Validate(request, session, issuedAt.AddMinutes(15), "gateway-a", ownership, out _));
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.Validate(RequestFor(renewed), session, issuedAt.AddMinutes(15), "gateway-a", ownership, out _));

        SessionOwnershipLookup stolen = Owned(session, "gateway-b", issuedAt.AddMinutes(15), fence: 42);
        Assert.Equal(AdventurePermitValidation.OwnershipLost,
            authority.Validate(RequestFor(renewed), session, issuedAt.AddMinutes(15), "gateway-a", stolen, out _));
    }

    [Fact]
    public void PermitAuthority_RevokeSession_IsIndexedAndChurnDoesNotRetainPermits()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 256; i++)
        {
            GatewaySession session = NewSession("session-" + i, "user-" + i, i + 1);
            authority.Issue(session, 1, now, "gateway-a");
            authority.RevokeSession(session.SessionId);
        }

        Assert.Equal(0, authority.OutstandingPermitCount);
    }

    [Fact]
    public void PermitAuthority_EarlyRefreshHammer_IsIdempotentWithoutGraceAliases()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        IssuedAdventureOperationPermit initial = authority.Issue(session, 7, now, "gateway-a");

        for (int i = 0; i < 32; i++)
        {
            DateTime refreshAt = now.AddMinutes(1).AddSeconds(i);
            Assert.True(authority.TryPrepareRefreshReplacement(session, initial.Epoch, refreshAt, "gateway-a",
                out PreparedAdventureOperationPermitReplacement? prepared));
            Assert.NotNull(prepared);
            Assert.True(prepared!.IsNoOp);
            Assert.Equal(initial.Value, prepared.Permit.Value);
            Assert.True(authority.CommitReplacement(prepared, refreshAt));
        }

        Assert.Equal(1, authority.OutstandingPermitCount);
        Assert.Equal(0, authority.OutstandingRefreshAliasCount);
        Assert.Equal(1, authority.IndexedSessionCount);
    }

    [Fact]
    public void PermitAuthority_RefreshWindowAndExpiredRecovery_CreateReplacementOnlyWhenDue()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime issuedAt = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        IssuedAdventureOperationPermit initial = authority.Issue(session, 7, issuedAt, "gateway-a");
        DateTime due = initial.ExpiresAtUtc.Subtract(AdventureOperationPermitAuthority.RefreshLeadTime);

        Assert.True(authority.TryPrepareRefreshReplacement(session, initial.Epoch, due, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? prepared));
        Assert.NotNull(prepared);
        Assert.False(prepared!.IsNoOp);
        Assert.NotEqual(initial.Value, prepared.Permit.Value);
        Assert.True(authority.CommitReplacement(prepared, due));
        Assert.Equal(1, authority.OutstandingRefreshAliasCount);

        DateTime afterExpiry = prepared.Permit.ExpiresAtUtc.AddTicks(1);
        Assert.True(authority.TryPrepareRefreshReplacement(session, prepared.Permit.Epoch, afterExpiry, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? recovered));
        Assert.NotNull(recovered);
        Assert.False(recovered!.IsNoOp);
        Assert.NotEqual(prepared.Permit.Value, recovered.Permit.Value);
    }

    [Fact]
    public void PermitAuthority_RefreshReplayWithinGrace_ReturnsSameReplacement_AndAliasesStayBounded()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        SessionOwnershipLookup ownership = Owned(session, "gateway-a", now, fence: 41);
        IssuedAdventureOperationPermit old = authority.Issue(session, 1, now, "gateway-a");
        DateTime due = old.ExpiresAtUtc.Subtract(AdventureOperationPermitAuthority.RefreshLeadTime);
        Assert.True(authority.TryPrepareRefreshReplacement(session, old.Epoch, due, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? prepared));
        Assert.True(authority.CommitReplacement(prepared!, due));

        DateTime replayAt = due.Add(AdventureOperationPermitAuthority.RefreshReplacementGrace).AddTicks(-1);
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.ValidateRefresh(RefreshFor(old), session, replayAt, "gateway-a", ownership,
                out IssuedAdventureOperationPermit? replay));
        Assert.Equal(prepared!.Permit.Value, replay!.Value);
        Assert.True(authority.TryPrepareRefreshReplacement(session, replay.Epoch, replayAt, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? replayPrepared));
        Assert.True(replayPrepared!.IsNoOp);
        Assert.Equal(prepared.Permit.Value, replayPrepared.Permit.Value);

        // Transfer rebinding は refresh window の外でも必要なので Issue を使う。三世代でも grace は二つだけ。
        IssuedAdventureOperationPermit one = authority.Issue(session, 1, due, "gateway-a");
        IssuedAdventureOperationPermit two = authority.Issue(session, 1, due, "gateway-a");
        Assert.Equal(2, authority.OutstandingRefreshAliasCount);
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.ValidateRefresh(RefreshFor(old), session, due, "gateway-a", ownership, out _));
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.ValidateRefresh(RefreshFor(one), session, due, "gateway-a", ownership, out _));
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.ValidateRefresh(RefreshFor(two), session, due, "gateway-a", ownership, out _));
    }

    [Fact]
    public void PermitAuthority_RevokeSession_ClearsActiveGraceAndIndexesAfter4096SessionChurn()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        var sessions = new List<GatewaySession>();
        for (int i = 0; i < 4096; i++)
        {
            GatewaySession session = NewSession("session-" + i, "user-" + i, i + 1);
            sessions.Add(session);
            authority.Issue(session, 1, now, "gateway-a");
            authority.Issue(session, 1, now, "gateway-a");
        }

        Assert.Equal(4096, authority.OutstandingPermitCount);
        Assert.Equal(4096, authority.OutstandingRefreshAliasCount);
        foreach (GatewaySession session in sessions)
            authority.RevokeSession(session.SessionId);

        Assert.Equal(0, authority.OutstandingPermitCount);
        Assert.Equal(0, authority.OutstandingRefreshAliasCount);
        Assert.Equal(0, authority.IndexedSessionCount);
    }

    [Fact]
    public void PermitAuthority_ExpirySweepDequeuesOnlyDueEntries()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession renewable = NewSession("renewable", "renewable-user", 1);
        authority.Issue(renewable, 1, now, "gateway-a");
        // current は heap に載せず、superseded token の grace だけが due entry になる。
        authority.Issue(renewable, 1, now, "gateway-a");
        for (int i = 0; i < 4095; i++)
            authority.Issue(NewSession("future-" + i, "future-user-" + i, i + 2), 1, now.AddSeconds(1), "gateway-a");

        long before = authority.ExpiryDequeuedCount;
        authority.Issue(renewable, 1,
            now.Add(AdventureOperationPermitAuthority.RefreshReplacementGrace).AddTicks(1), "gateway-a");

        Assert.Equal(before + 1, authority.ExpiryDequeuedCount);
        Assert.Equal(4096, authority.OutstandingPermitCount);
    }

    [Fact]
    public void PermitAuthority_ExpiredPermitRefresh_RechecksOwnerAndAllowsSafeReissue()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime issuedAt = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        IssuedAdventureOperationPermit expired = authority.Issue(session, 7, issuedAt, "gateway-a");
        DateTime afterExpiry = issuedAt.Add(AdventureOperationPermitAuthority.Lifetime).AddTicks(1);
        SessionOwnershipLookup ownership = Owned(session, "gateway-a", afterExpiry, fence: 41);

        Assert.Equal(AdventurePermitValidation.Expired,
            authority.Validate(RequestFor(expired), session, afterExpiry, "gateway-a", ownership, out _));
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.ValidateRefresh(RefreshFor(expired), session, afterExpiry, "gateway-a", ownership, out _));

        SessionOwnershipLookup stolen = Owned(session, "gateway-b", afterExpiry, fence: 42);
        Assert.Equal(AdventurePermitValidation.OwnershipLost,
            authority.ValidateRefresh(RefreshFor(expired), session, afterExpiry, "gateway-a", stolen, out _));
    }

    [Fact]
    public void PermitAuthority_ExpiredCurrentSurvivesLargeAliasSweep_ThenRefreshRecoveryAndRevoke()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime issuedAt = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("recovery", "recovery-user", fence: 41);
        IssuedAdventureOperationPermit old = authority.Issue(session, 7, issuedAt, "gateway-a");

        // 4095 他 session の superseded token を heap に置く。current は各 session 1 件なので
        // outstanding は上限ちょうどで、sweep は grace entry だけを amortized に処理する。
        for (int i = 0; i < 4095; i++)
        {
            GatewaySession other = NewSession("other-" + i, "other-user-" + i, i + 100);
            authority.Issue(other, 1, issuedAt, "gateway-a");
            authority.Issue(other, 1, issuedAt, "gateway-a");
        }

        DateTime afterExpiry = old.ExpiresAtUtc.AddTicks(1);
        SessionOwnershipLookup ownership = Owned(session, "gateway-a", afterExpiry, fence: 41);
        Assert.Equal(AdventurePermitValidation.Expired,
            authority.Validate(RequestFor(old), session, afterExpiry, "gateway-a", ownership, out _));

        long beforeSweep = authority.ExpiryDequeuedCount;
        Assert.True(authority.TryPrepareRefreshReplacement(session, old.Epoch, afterExpiry, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? prepared));
        Assert.NotNull(prepared);
        Assert.False(prepared!.IsNoOp);
        Assert.Equal(beforeSweep + 4095, authority.ExpiryDequeuedCount);
        Assert.Equal(0, authority.OutstandingRefreshAliasCount);
        Assert.True(authority.CommitReplacement(prepared, afterExpiry));
        Assert.Equal(4096, authority.OutstandingPermitCount);
        Assert.Equal(1, authority.OutstandingRefreshAliasCount);

        // 期限切れ A を提示した refresh は B を再送できるが、通常 operation は消費不能である。
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.ValidateRefresh(RefreshFor(old), session, afterExpiry, "gateway-a", ownership,
                out IssuedAdventureOperationPermit? replay));
        Assert.Equal(prepared.Permit.Value, replay!.Value);
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.Validate(RequestFor(old), session, afterExpiry, "gateway-a", ownership, out _));

        authority.RevokeSession(session.SessionId);
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.Validate(RequestFor(prepared.Permit), session, afterExpiry, "gateway-a", ownership, out _));
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.ValidateRefresh(RefreshFor(old), session, afterExpiry, "gateway-a", ownership, out _));
    }

    [Fact]
    public void PermitAuthority_ExpiredCurrentRemainsBoundedUntilSessionRevoke()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime issuedAt = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 4096; i++)
            authority.Issue(NewSession("session-" + i, "user-" + i, i + 1), 1, issuedAt, "gateway-a");

        Assert.Throws<InvalidOperationException>(() => authority.Issue(
            NewSession("blocked", "blocked-user", 5000), 1,
            issuedAt.Add(AdventureOperationPermitAuthority.Lifetime).AddTicks(1), "gateway-a"));
        authority.RevokeSession("session-0");
        IssuedAdventureOperationPermit replacement = authority.Issue(
            NewSession("replacement", "replacement-user", 5001), 1,
            issuedAt.Add(AdventureOperationPermitAuthority.Lifetime).AddTicks(1), "gateway-a");

        Assert.Equal(4096, authority.OutstandingPermitCount);
        Assert.Equal("replacement", replacement.SessionId);
    }

    [Fact]
    public void PermitOwnershipLookup_ExceptionFailsClosed()
    {
        Assert.False(AdventurePermitOwnershipLookup.TryLookup(
            () => throw new InvalidOperationException("store unavailable"), out SessionOwnershipLookup ownership));
        Assert.Equal(SessionOwnershipStatus.Unknown, ownership.Status);
    }

    [Fact]
    public void PermitAuthority_RejectsOwnershipRecordForDifferentSessionOrZone()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        IssuedAdventureOperationPermit permit = authority.Issue(session, 1, now, "gateway-a");
        SessionOwnershipLookup otherSession = new(SessionOwnershipStatus.OwnedBySelf,
            new SessionOwnership("other-session", "gateway-a", session.CurrentZoneId, now.AddMinutes(1), 41));
        SessionOwnershipLookup otherZone = new(SessionOwnershipStatus.OwnedBySelf,
            new SessionOwnership(session.SessionId, "gateway-a", session.CurrentZoneId + 1, now.AddMinutes(1), 41));

        Assert.Equal(AdventurePermitValidation.OwnershipLost,
            authority.Validate(RequestFor(permit), session, now, "gateway-a", otherSession, out _));
        Assert.Equal(AdventurePermitValidation.OwnershipLost,
            authority.Validate(RequestFor(permit), session, now, "gateway-a", otherZone, out _));
    }

    [Fact]
    public void PermitAuthority_ReplayedRefreshOldTokenReturnsTheSameReplacement()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        SessionOwnershipLookup ownership = Owned(session, "gateway-a", now, 41);
        IssuedAdventureOperationPermit old = authority.Issue(session, 1, now, "gateway-a");
        DateTime due = old.ExpiresAtUtc.Subtract(AdventureOperationPermitAuthority.RefreshLeadTime);
        Assert.True(authority.TryPrepareRefreshReplacement(session, old.Epoch, due, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? prepared));
        Assert.True(authority.CommitReplacement(prepared!, due));
        IssuedAdventureOperationPermit replacement = prepared!.Permit;

        Assert.Equal(AdventurePermitValidation.Valid,
            authority.ValidateRefresh(RefreshFor(old), session, due, "gateway-a", ownership, out IssuedAdventureOperationPermit? replay));
        Assert.Equal(replacement.Value, replay!.Value);
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.Validate(RequestFor(old), session, due, "gateway-a", ownership, out _));
    }

    [Fact]
    public void PermitAuthority_StagedReplacementDoesNotSupersedeUntilAllRecoverySendsCommit()
    {
        var authority = new AdventureOperationPermitAuthority();
        DateTime now = new(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc);
        GatewaySession session = NewSession("session", "user", fence: 41);
        SessionOwnershipLookup ownership = Owned(session, "gateway-a", now, fence: 41);
        IssuedAdventureOperationPermit old = authority.Issue(session, 7, now, "gateway-a");

        DateTime due = old.ExpiresAtUtc.Subtract(AdventureOperationPermitAuthority.RefreshLeadTime);
        Assert.True(authority.TryPrepareRefreshReplacement(session, old.Epoch, due, "gateway-a",
            out PreparedAdventureOperationPermitReplacement? prepared));
        Assert.NotNull(prepared);
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.Validate(RequestFor(old), session, due, "gateway-a", ownership, out _));

        Assert.True(authority.CommitReplacement(prepared!, due));
        Assert.Equal(AdventurePermitValidation.UnknownOrSuperseded,
            authority.Validate(RequestFor(old), session, due, "gateway-a", ownership, out _));
        Assert.Equal(AdventurePermitValidation.Valid,
            authority.Validate(RequestFor(prepared!.Permit), session, due, "gateway-a", ownership, out _));
    }

    [Fact]
    public void ZoneRequestAndResult_RoundTrip_AllFencingFields()
    {
        var request = new AdventureZoneInteractionRequestPacket
        {
            NodeId = "grass.ore", InteractionKind = 2,
            InteractionExecutionId = "0123456789abcdef0123456789abcdef", AdventureOperationPermit = "permit",
            OperationSequence = 4, SessionId = "session", ZoneInstanceId = "zone-instance",
            TransferGeneration = 3, UserId = "user",
        };
        AdventureZoneInteractionRequestPacket receivedRequest = RoundTrip(request);
        Assert.Equal(request.NodeId, receivedRequest.NodeId);
        Assert.Equal(request.InteractionExecutionId, receivedRequest.InteractionExecutionId);
        Assert.Equal(request.AdventureOperationPermit, receivedRequest.AdventureOperationPermit);
        Assert.Equal(request.OperationSequence, receivedRequest.OperationSequence);
        Assert.Equal(request.SessionId, receivedRequest.SessionId);
        Assert.Equal(request.ZoneInstanceId, receivedRequest.ZoneInstanceId);
        Assert.Equal(request.TransferGeneration, receivedRequest.TransferGeneration);
        Assert.Equal(request.UserId, receivedRequest.UserId);

        var result = new AdventureZoneInteractionResultPacket
        {
            NodeId = request.NodeId, InteractionKind = request.InteractionKind,
            InteractionExecutionId = request.InteractionExecutionId, AdventureOperationPermit = request.AdventureOperationPermit,
            OperationSequence = request.OperationSequence, SessionId = request.SessionId, ZoneInstanceId = request.ZoneInstanceId,
            TransferGeneration = request.TransferGeneration, UserId = request.UserId, Verified = false, ResultCode = "NotReady",
        };
        AdventureZoneInteractionResultPacket receivedResult = RoundTrip(result);
        Assert.Equal(result.ResultCode, receivedResult.ResultCode);
        Assert.Equal(result.Verified, receivedResult.Verified);
        Assert.Equal(result.TransferGeneration, receivedResult.TransferGeneration);
        Assert.Equal(result.UserId, receivedResult.UserId);
    }

    [Fact]
    public void EquipmentRequests_RoundTrip_AdventureFencingFields()
    {
        var equip = new EquipmentEquipRequestPacket
        {
            SlotIndex = 4, AdventureOperationPermit = "permit", OperationSequence = 7,
            InteractionExecutionId = "execution", SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 3,
        };
        EquipmentEquipRequestPacket receivedEquip = RoundTrip(equip);
        Assert.Equal(equip.SlotIndex, receivedEquip.SlotIndex);
        Assert.Equal(equip.AdventureOperationPermit, receivedEquip.AdventureOperationPermit);
        Assert.Equal(equip.OperationSequence, receivedEquip.OperationSequence);
        Assert.Equal(equip.InteractionExecutionId, receivedEquip.InteractionExecutionId);
        Assert.Equal(equip.SessionId, receivedEquip.SessionId);
        Assert.Equal(equip.ZoneInstanceId, receivedEquip.ZoneInstanceId);
        Assert.Equal(equip.TransferGeneration, receivedEquip.TransferGeneration);

        var unequip = new EquipmentUnequipRequestPacket
        {
            EquipSlot = 2, AdventureOperationPermit = "permit", OperationSequence = 8,
            InteractionExecutionId = "execution-2", SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 3,
        };
        EquipmentUnequipRequestPacket receivedUnequip = RoundTrip(unequip);
        Assert.Equal(unequip.EquipSlot, receivedUnequip.EquipSlot);
        Assert.Equal(unequip.AdventureOperationPermit, receivedUnequip.AdventureOperationPermit);
        Assert.Equal(unequip.OperationSequence, receivedUnequip.OperationSequence);
        Assert.Equal(unequip.InteractionExecutionId, receivedUnequip.InteractionExecutionId);
        Assert.Equal(unequip.SessionId, receivedUnequip.SessionId);
        Assert.Equal(unequip.ZoneInstanceId, receivedUnequip.ZoneInstanceId);
        Assert.Equal(unequip.TransferGeneration, receivedUnequip.TransferGeneration);
    }

    [Fact]
    public void AdventurePermit_RoundTrips_ModeAndBindingFields()
    {
        var packet = new AdventureOperationPermitPacket
        {
            IsAdventureMode = true,
            AdventureOperationPermit = "permit",
            AdventurePermitEpoch = 4,
            ExpiresAtUnixMilliseconds = 12_345,
            SessionId = "session",
            ZoneId = 2,
            ZoneInstanceId = "zone",
            TransferGeneration = 6,
        };

        AdventureOperationPermitPacket received = RoundTrip(packet);
        Assert.True(received.IsAdventureMode);
        Assert.Equal(packet.AdventureOperationPermit, received.AdventureOperationPermit);
        Assert.Equal(packet.AdventurePermitEpoch, received.AdventurePermitEpoch);
        Assert.Equal(packet.TransferGeneration, received.TransferGeneration);
    }

    [Fact]
    public void PermitRefreshRequest_RoundTrips_CurrentBindingFields()
    {
        var request = new AdventureOperationPermitRefreshRequestPacket
        {
            AdventureOperationPermit = "permit", SessionId = "session", ZoneInstanceId = "zone", TransferGeneration = 9,
        };
        AdventureOperationPermitRefreshRequestPacket received = RoundTrip(request);
        Assert.Equal(request.AdventureOperationPermit, received.AdventureOperationPermit);
        Assert.Equal(request.SessionId, received.SessionId);
        Assert.Equal(request.ZoneInstanceId, received.ZoneInstanceId);
        Assert.Equal(request.TransferGeneration, received.TransferGeneration);
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T? received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(reader);
        return Assert.IsType<T>(received);
    }

    private static GatewaySession NewSession(string sessionId, string userId, long fence) => new()
    {
        SessionId = sessionId, UserId = userId, ClientPeer = null!, CurrentZoneId = 12,
        CurrentZoneManagerId = "zone-12", CurrentTransferSequence = 3, OwnershipFencingToken = fence,
    };

    private static SessionOwnershipLookup Owned(GatewaySession session, string gateway, DateTime now, long fence)
        => new(SessionOwnershipStatus.OwnedBySelf,
            new SessionOwnership(session.SessionId, gateway, session.CurrentZoneId, now.AddMinutes(30), fence));

    private static AdventureInteractionRequestPacket RequestFor(IssuedAdventureOperationPermit permit) => new()
    {
        AdventureOperationPermit = permit.Value, OperationSequence = 1,
        InteractionExecutionId = Guid.NewGuid().ToString("N"), SessionId = permit.SessionId,
        ZoneInstanceId = permit.ZoneInstanceId, TransferGeneration = permit.TransferGeneration,
    };

    private static AdventureOperationPermitRefreshRequestPacket RefreshFor(IssuedAdventureOperationPermit permit) => new()
    {
        AdventureOperationPermit = permit.Value, SessionId = permit.SessionId,
        ZoneInstanceId = permit.ZoneInstanceId, TransferGeneration = permit.TransferGeneration,
    };
}
