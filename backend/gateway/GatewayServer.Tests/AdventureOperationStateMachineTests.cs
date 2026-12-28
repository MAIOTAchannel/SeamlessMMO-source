using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using GatewayServer.Persistence;

namespace GatewayServer.Tests;

/// <summary>VS-03 のユーザー個別 operation watermark/台帳の純粋な遷移を固定する。</summary>
public sealed class AdventureOperationStateMachineTests
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    [Fact]
    public void LegacyJson_UsesDefaultAdventureStateWithoutChangingSchemaVersion()
    {
        const string legacyJson = """
            {"SchemaVersion":2,"Status":{"Level":3},"Inventory":{},"Quests":{},"Skills":{},"Compendium":{}}
            """;

        PlayerProgressSnapshot snapshot = JsonSerializer.Deserialize<PlayerProgressSnapshot>(legacyJson, SnapshotJsonOptions)!;

        Assert.Equal(PlayerProgressSnapshot.CurrentSchemaVersion, snapshot.SchemaVersion);
        Assert.NotNull(snapshot.Adventure);
        Assert.Equal(0, snapshot.Adventure.TrailRecoveryVersion);
        Assert.Empty(snapshot.Adventure.PersonalCooldowns);
        Assert.Empty(snapshot.Adventure.PermitWatermarks);
        Assert.Empty(snapshot.Adventure.RecentOperationResults);
        Assert.Contains("\"Adventure\"", JsonSerializer.Serialize(snapshot, SnapshotJsonOptions));
    }

    [Fact]
    public void SnapshotSerialization_RoundTripsAdventurePersistenceFields()
    {
        AdventureOperationTransition recorded = AdventureOperationStateMachine.RecordTerminal(new()
        {
            TrailRecoveryVersion = 1,
            PersonalCooldowns = new[]
            {
                new AdventureCooldownDto { CooldownId = "ore-node", AvailableAtUnixMilliseconds = 1234 },
            },
        }, Request(12, 1, "gather:ore:1"), new(true, "Gathered", "ore +1"));
        PlayerProgressSnapshot snapshot = new()
        {
            Adventure = recorded.State,
        };

        PlayerProgressSnapshot restored = JsonSerializer.Deserialize<PlayerProgressSnapshot>(
            JsonSerializer.Serialize(snapshot, SnapshotJsonOptions),
            SnapshotJsonOptions)!;

        Assert.Equal(1, restored.Adventure.TrailRecoveryVersion);
        Assert.Equal("ore-node", Assert.Single(restored.Adventure.PersonalCooldowns).CooldownId);
        Assert.Equal(1, Assert.Single(restored.Adventure.PermitWatermarks).LastTerminalSequence);
        Assert.Equal("gather:ore:1", Assert.Single(restored.Adventure.RecentOperationResults).Fingerprint);
    }

    [Fact]
    public void RecordedTerminalState_CollectionsCannotBeCastAndMutated()
    {
        AdventureOperationTransition transition = AdventureOperationStateMachine.RecordTerminal(new()
        {
            PersonalCooldowns = new[]
            {
                new AdventureCooldownDto { CooldownId = "ore-node", AvailableAtUnixMilliseconds = 1 },
            },
        }, Request(1, 1, "same"), new(true, "Done"));
        AdventureProgressStateDto normalized = transition.State;

        IList<AdventureCooldownDto> cooldowns = Assert.IsAssignableFrom<IList<AdventureCooldownDto>>(normalized.PersonalCooldowns);
        IList<AdventurePermitWatermarkDto> watermarks = Assert.IsAssignableFrom<IList<AdventurePermitWatermarkDto>>(normalized.PermitWatermarks);
        IList<AdventureOperationResultDto> results = Assert.IsAssignableFrom<IList<AdventureOperationResultDto>>(normalized.RecentOperationResults);

        Assert.Throws<NotSupportedException>(() => cooldowns[0] = new AdventureCooldownDto());
        Assert.Throws<NotSupportedException>(() => watermarks[0] = new AdventurePermitWatermarkDto());
        Assert.Throws<NotSupportedException>(() => results[0] = new AdventureOperationResultDto());
    }

    [Fact]
    public void TerminalSuccess_ReplaysExactlyOnceForTheSameSequenceAndFingerprint()
    {
        AdventureOperationRequest request = Request(epoch: 7, sequence: 1, fingerprint: "gather:ore:execution-a");
        AdventureOperationTerminalResult success = new(true, "Gathered", "iron ore +1");

        AdventureOperationTransition committed = AdventureOperationStateMachine.RecordTerminal(new(), request, success);
        AdventureOperationEvaluation replay = AdventureOperationStateMachine.Evaluate(committed.State, request);

        Assert.Equal(AdventureOperationDecisionKind.RecordedTerminalResult, committed.Kind);
        Assert.Equal(AdventureOperationDecisionKind.ReplayTerminalResult, replay.Kind);
        Assert.Equal(success, replay.TerminalResult);
        Assert.Single(committed.State.RecentOperationResults);
        Assert.Equal(1, Assert.Single(committed.State.PermitWatermarks).LastTerminalSequence);
    }

    [Fact]
    public void SameSequenceWithAnotherFingerprint_IsRejected()
    {
        AdventureOperationTransition committed = AdventureOperationStateMachine.RecordTerminal(
            new(), Request(4, 1, "craft:trail:execution-a"), new(true, "Crafted"));

        AdventureOperationEvaluation result = AdventureOperationStateMachine.Evaluate(
            committed.State, Request(4, 1, "craft:trail:execution-b"));

        Assert.Equal(AdventureOperationDecisionKind.FingerprintMismatch, result.Kind);
        Assert.Null(result.TerminalResult);
    }

    [Fact]
    public void CraftTerminalThenEquipNextSequence_IsExecutable()
    {
        AdventureProgressStateDto afterCraft = Commit(
            new(), Request(4, 1, "craft:trail:execution-a"));

        AdventureOperationEvaluation equip = AdventureOperationStateMachine.Evaluate(
            afterCraft, Request(4, 2, "equip:4:execution-b"));

        Assert.Equal(AdventureOperationDecisionKind.Execute, equip.Kind);
    }

    [Fact]
    public void DuplicateStoredResultConflict_NormalizesIndependentlyOfInputOrder()
    {
        AdventureOperationResultDto first = new()
        {
            PermitEpoch = 5,
            Sequence = 1,
            Fingerprint = "same-fingerprint",
            Succeeded = true,
            ResultCode = "Zeta",
            Message = "later",
        };
        AdventureOperationResultDto second = first with { Succeeded = false, ResultCode = "Alpha", Message = "earlier" };

        AdventureProgressStateDto forward = AdventureOperationStateMachine.Normalize(new()
        {
            RecentOperationResults = new[] { first, second },
        });
        AdventureProgressStateDto reverse = AdventureOperationStateMachine.Normalize(new()
        {
            RecentOperationResults = new[] { second, first },
        });

        AdventureOperationResultDto expected = Assert.Single(forward.RecentOperationResults);
        Assert.Equal(expected, Assert.Single(reverse.RecentOperationResults));
        Assert.False(expected.Succeeded);
        Assert.Equal("Alpha", expected.ResultCode);
    }

    [Fact]
    public void GapsAndOldRequests_AreNeverAllowedToExecute()
    {
        AdventureProgressStateDto state = Commit(new(), Request(9, 1, "accept:a"));

        Assert.Equal(
            AdventureOperationDecisionKind.SequenceGap,
            AdventureOperationStateMachine.Evaluate(state, Request(9, 3, "claim:c")).Kind);
        Assert.Equal(
            AdventureOperationDecisionKind.InvalidRequest,
            AdventureOperationStateMachine.Evaluate(state, Request(9, 0, "invalid")).Kind);

        // sequence 0 は不正入力として実行されない。保存済み sequence を別内容で再送しても
        // fingerprint mismatch となり、業務処理へ戻らない。
        AdventureProgressStateDto advanced = Commit(state, Request(9, 2, "claim:b"));
        Assert.Equal(
            AdventureOperationDecisionKind.FingerprintMismatch,
            AdventureOperationStateMachine.Evaluate(advanced, Request(9, 1, "not-the-saved-fingerprint")).Kind);
    }

    [Fact]
    public void OlderPermitEpoch_IsRejectedEvenWhenItsResultIsStillInTheLedger()
    {
        AdventureProgressStateDto state = Commit(new(), Request(10, 1, "old-permit"));
        state = Commit(state, Request(11, 1, "new-permit"));

        AdventureOperationEvaluation old = AdventureOperationStateMachine.Evaluate(
            state, Request(10, 1, "old-permit"));

        Assert.Equal(AdventureOperationDecisionKind.StalePermitEpoch, old.Kind);
    }

    [Fact]
    public void LedgerEviction_StillUsesWatermarkToRejectPreviouslyCommittedSequence()
    {
        AdventureProgressStateDto state = new();
        for (int sequence = 1; sequence <= AdventureOperationStateMachine.MaxRecentOperationResults + 1; sequence++)
            state = Commit(state, Request(3, sequence, $"operation-{sequence}"));

        Assert.Equal(AdventureOperationStateMachine.MaxRecentOperationResults, state.RecentOperationResults.Count);
        Assert.DoesNotContain(state.RecentOperationResults, result => result.Sequence == 1);
        Assert.Equal(
            AdventureOperationDecisionKind.StaleOrExpiredSequence,
            AdventureOperationStateMachine.Evaluate(state, Request(3, 1, "operation-1")).Kind);
        Assert.Equal(
            AdventureOperationDecisionKind.Execute,
            AdventureOperationStateMachine.Evaluate(state, Request(3, AdventureOperationStateMachine.MaxRecentOperationResults + 2, "next")).Kind);
    }

    [Fact]
    public void DeterministicBusinessFailure_IsTerminalAndReplaysButSaveFailureLeavesSequenceRetryable()
    {
        AdventureOperationRequest request = Request(8, 1, "gather:full-inventory");
        AdventureOperationEvaluation beforeSave = AdventureOperationStateMachine.Evaluate(new(), request);
        AdventureOperationTransition persistedFailure = AdventureOperationStateMachine.RecordTerminal(
            beforeSave.State, request, new(false, "InventoryFull", "free one slot"));

        Assert.Equal(AdventureOperationDecisionKind.Execute, beforeSave.Kind);
        Assert.Equal(
            AdventureOperationDecisionKind.Execute,
            AdventureOperationStateMachine.Evaluate(beforeSave.State, request).Kind);
        Assert.Equal(
            AdventureOperationDecisionKind.ReplayTerminalResult,
            AdventureOperationStateMachine.Evaluate(persistedFailure.State, request).Kind);
        Assert.False(AdventureOperationStateMachine.Evaluate(persistedFailure.State, request).TerminalResult!.Succeeded);
    }

    [Fact]
    public void NullTerminalMessage_IsNormalizedToAnEmptyReplayableString()
    {
        AdventureOperationRequest request = Request(8, 1, "gather:success");
        AdventureOperationTransition transition = AdventureOperationStateMachine.RecordTerminal(
            new(), request, new AdventureOperationTerminalResult(true, "Gathered", null!));

        AdventureOperationEvaluation replay = AdventureOperationStateMachine.Evaluate(transition.State, request);

        Assert.Equal(AdventureOperationDecisionKind.RecordedTerminalResult, transition.Kind);
        Assert.NotNull(transition.TerminalResult);
        Assert.Equal(string.Empty, transition.TerminalResult!.Message);
        Assert.Equal(AdventureOperationDecisionKind.ReplayTerminalResult, replay.Kind);
        Assert.NotNull(replay.TerminalResult);
        Assert.Equal(string.Empty, replay.TerminalResult!.Message);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    [InlineData(1, -1)]
    [InlineData(2147483648, 1)]
    [InlineData(1, 2147483648)]
    public void InvalidEpochAndSequence_AreBoundedAndCannotAdvanceState(long epoch, long sequence)
    {
        AdventureOperationEvaluation result = AdventureOperationStateMachine.Evaluate(
            new(), Request(epoch, sequence, "valid-fingerprint"));

        Assert.Equal(AdventureOperationDecisionKind.InvalidRequest, result.Kind);
        Assert.Empty(result.State.PermitWatermarks);
    }

    [Fact]
    public void Normalize_BoundsPersistedCollectionsAndKeepsNewestWatermark()
    {
        AdventureProgressStateDto noisy = new()
        {
            TrailRecoveryVersion = int.MaxValue,
            PersonalCooldowns = Enumerable.Range(0, AdventureOperationStateMachine.MaxPersonalCooldowns + 5)
                .Select(index => new AdventureCooldownDto { CooldownId = $"node-{index:D3}", AvailableAtUnixMilliseconds = index })
                .ToArray(),
            PermitWatermarks = Enumerable.Range(1, AdventureOperationStateMachine.MaxPermitWatermarks + 5)
                .Select(epoch => new AdventurePermitWatermarkDto { PermitEpoch = epoch, LastTerminalSequence = 1 })
                .ToArray(),
        };

        AdventureProgressStateDto normalized = AdventureOperationStateMachine.Normalize(noisy);

        Assert.Equal(AdventureOperationStateMachine.MaxTrailRecoveryVersion, normalized.TrailRecoveryVersion);
        Assert.Equal(AdventureOperationStateMachine.MaxPersonalCooldowns, normalized.PersonalCooldowns.Count);
        Assert.Equal(AdventureOperationStateMachine.MaxPermitWatermarks, normalized.PermitWatermarks.Count);
        Assert.Equal(AdventureOperationStateMachine.MaxPermitWatermarks + 5, normalized.PermitWatermarks.Last().PermitEpoch);
    }

    private static AdventureOperationRequest Request(long epoch, long sequence, string fingerprint)
        => new(epoch, sequence, fingerprint);

    private static AdventureProgressStateDto Commit(AdventureProgressStateDto state, AdventureOperationRequest request)
    {
        AdventureOperationTransition transition = AdventureOperationStateMachine.RecordTerminal(
            state, request, new(true, "Committed"));
        Assert.Equal(AdventureOperationDecisionKind.RecordedTerminalResult, transition.Kind);
        return transition.State;
    }
}
