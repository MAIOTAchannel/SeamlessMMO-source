namespace StarterTown.RemoteLoad;

/// <summary>
/// terminal の検査を、製品クライアントの規則（unity/Assets/_Client/Scripts/Client.cs の OnProgressTerminal）と突き合わせる。
/// 場面 1〜3 と 6 は、実物の ClientProgressCommandState と BatchState を RemoteBot と同じ順で呼ぶ。
/// 場面 4、5、7 は、BatchState では作れない状態を含むので、規則を直接呼ぶ。
/// </summary>
internal static class CommandTerminalRuleSelfTests
{
    private const int TargetClass = 2;
    private static readonly ClientProgressIdentity Identity = new("fixture", "11111111-1111-1111-1111-111111111111");

    internal static void Run(Action<bool> check)
    {
        // 受理されるはずの場面で拒否されたら、その失敗コードのまま落とす（自己検査の出力に出る）。
        void Accepts(string? failure) { if (failure != null) throw new ToolFailure(failure); check(true); }
        // 1. 定期更新（kind 3）が先に revision R に達し、その後に batch なしで revision R の成功 terminal が届く。
        //    製品クライアントは replay として受け入れる（Client.cs:1870、1874、1879）。
        {
            var s = new Scene(5); s.Invalidation(6, TargetClass);
            check(s.Commands.ProgressRevision == 6 && s.Batch.Completed == null && !s.Batch.Open);
            Accepts(s.Terminal(6));
            check(!s.Commands.HasPendingCommand && s.Commands.ProgressRevision == 6);
        }
        //    定期更新が R より先まで進んでいても同じ（比較は <=。Client.cs:1870）。
        {
            var s = new Scene(5); s.Invalidation(6, TargetClass); s.Invalidation(7, TargetClass);
            Accepts(s.Terminal(6)); check(s.Commands.ProgressRevision == 7);
        }
        // 2. 通常の順（kind 2 の batch、terminal）。
        {
            var s = new Scene(5); s.CommandBatch(6, TargetClass);
            Accepts(s.Terminal(6)); check(s.Commands.ProgressRevision == 6);
        }
        // 3. 観測済みより新しい revision の成功 terminal には batch が要る（Client.cs:1874）。
        {
            var s = new Scene(5);
            check(s.Terminal(6) == "CommandBatchTerminalMismatch" && s.Commands.HasPendingCommand);
            var late = new Scene(5); late.Invalidation(6, TargetClass);
            check(late.Terminal(7) == "CommandBatchTerminalMismatch");
        }
        // 4. batch の同一性が terminal と違えば拒否する（Client.cs:1871〜1873）。
        foreach (var mutate in new Action<ProgressStateBatchEndPacket>[] { b => b.ProgressRevision++, b => b.CommandEpoch++, b => b.RequestedSequence++, b => b.Kind = 3, b => b.Operation = "Gather" })
        {
            var s = new Scene(5); s.CommandBatch(6, TargetClass);
            var changed = BatchState.Copy(s.Batch.Completed!); mutate(changed);
            check(CommandTerminalRule.Evaluate(s.Packet(6), "SetCharacterClass", 5, s.Commands.ProgressRevision, changed, false, s.Batch.Class, TargetClass) == "CommandBatchTerminalMismatch");
        }
        // 5. replay なのに batch が残っている、または開いている（Client.cs:1879）。
        {
            var s = new Scene(5); s.Invalidation(6, TargetClass);
            var stale = new ProgressStateBatchEndPacket { ProtocolVersion = 2, Kind = 2, Operation = "SetCharacterClass", CommandEpoch = 1, RequestedSequence = 1, ProgressRevision = 6 };
            check(CommandTerminalRule.Evaluate(s.Packet(6), "SetCharacterClass", 5, 6, stale, false, TargetClass, TargetClass) == "CommandBatchTerminalMismatch");
            check(CommandTerminalRule.Evaluate(s.Packet(6), "SetCharacterClass", 5, 6, null, true, TargetClass, TargetClass) == "CommandBatchTerminalMismatch");
        }
        // 6. bot だけの条件（クライアントより厳しい）: 成功なら、観測した class が指定の class と一致する。replay でも同じ。
        {
            var s = new Scene(5); s.Invalidation(6, TargetClass + 1);
            check(s.Terminal(6) == "CommandBatchTerminalMismatch");
            var direct = new Scene(5); direct.CommandBatch(6, TargetClass + 1);
            check(direct.Terminal(6) == "CommandBatchTerminalMismatch");
        }
        // 7. revision が進んでいない Recorded/Ok は成功として扱わない（従来どおり。RemoteBot が CanonicalCommandRejected にする）。
        {
            var s = new Scene(5);
            check(!CommandTerminalRule.IsSuccessful(s.Packet(5), 5) && CommandTerminalRule.Evaluate(s.Packet(5), "SetCharacterClass", 5, 5, null, false, -1, TargetClass) == null);
        }
    }

    private sealed class Scene
    {
        internal readonly ClientProgressCommandState Commands = new();
        internal readonly BatchState Batch = new();
        private long _batchSequence = 1;

        internal Scene(long revision)
        {
            if (!Commands.ApplyAccepted(Identity, 2, 1, 1, revision) || !Commands.TryGetNextMetadata(Identity, out var metadata) ||
                !Commands.TryFreezePending(Identity, "SetCharacterClass", metadata, [1], out _))
                throw new ToolFailure("SelfTestAssertion");
        }

        internal ProgressTerminalPacket Packet(long revision) => new()
        {
            ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Ok", Recorded = true, CommandEpoch = 1, RequestedSequence = 1, NextSequence = 2, ProgressRevision = revision
        };

        /// <summary>RemoteBot.Handle の kind 3 と同じ順（Begin、本体、End、ObserveCommittedRevision、ConsumeCompleted）。</summary>
        internal void Invalidation(long revision, int @class)
        {
            var begin = new ProgressStateBatchBeginPacket
            {
                ProtocolVersion = 2, Kind = 3, Operation = "", BatchSequence = _batchSequence++, ProgressRevision = revision, ChangedDomainMask = 127,
                InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, SkillCount = 10, SkillLoadoutCount = 6, QuestCount = 6, QuestObjectiveCount = 13, CompendiumCount = 18
            };
            if (begin.ProgressRevision <= Commands.ProgressRevision) throw new ToolFailure("InvalidInvalidationRevision");
            Batch.Begin(begin);
            for (int i = 0; i < 24; i++) Batch.Observe(new InventorySlotStatePacket { SlotIndex = i, ItemId = "", Count = 0 });
            for (int i = 0; i < 3; i++) Batch.Observe(new EquipmentSlotStatePacket { EquipSlot = i, ItemId = "" });
            Batch.Observe(new CurrencyStatePacket { Gold = 0 });
            Batch.Observe(new StatusStatePacket { Class = @class, Level = 1, CurrentHealth = 1, MaxHealth = 1 });
            for (int i = 0; i < 10; i++) Batch.Observe(new SkillStatePacket { SkillId = "skill-" + i });
            for (int i = 0; i < 6; i++) Batch.Observe(new SkillLoadoutStatePacket { Slot = i, SkillId = "" });
            for (int i = 0; i < 6; i++) Batch.Observe(new QuestStatePacket { QuestId = "quest-" + i, Status = 0, ObjectiveCount = 0 });
            for (int i = 0; i < 13; i++) Batch.Observe(new QuestObjectiveStatePacket { QuestId = "quest-0", ObjectiveIndex = i, Progress = 0, Required = 1 });
            for (int i = 0; i < 18; i++) Batch.Observe(new CompendiumEntryStatePacket { EntryId = "entry-" + i, KillCount = 0 });
            var end = BatchState.Copy(begin);
            Batch.End(System.Text.Json.JsonSerializer.Deserialize<ProgressStateBatchEndPacket>(System.Text.Json.JsonSerializer.Serialize(end))!);
            Commands.ObserveCommittedRevision(revision); Batch.ConsumeCompleted();
        }

        /// <summary>RemoteBot.Handle の kind 2 と同じ順（begin の検査、Begin、本体、End）。</summary>
        internal void CommandBatch(long revision, int @class)
        {
            var begin = new ProgressStateBatchBeginPacket
            {
                ProtocolVersion = 2, Kind = 2, Operation = "SetCharacterClass", BatchSequence = _batchSequence++, CommandEpoch = 1, RequestedSequence = 1,
                ProgressRevision = revision, ChangedDomainMask = 8, StatusCount = 1
            };
            if (begin.ProgressRevision <= Commands.ProgressRevision) throw new ToolFailure("BatchDoesNotMatchPending");
            Batch.Begin(begin);
            Batch.Observe(new StatusStatePacket { Class = @class, Level = 1, CurrentHealth = 1, MaxHealth = 1 });
            Batch.End(System.Text.Json.JsonSerializer.Deserialize<ProgressStateBatchEndPacket>(System.Text.Json.JsonSerializer.Serialize(begin))!);
        }

        /// <summary>RemoteBot.Terminal と同じ順。失敗コードを返し、受理なら pending を確定する。</summary>
        internal string? Terminal(long revision)
        {
            var terminal = Packet(revision);
            if (!Commands.TryMatchTerminal(Identity, terminal, out var matched)) return "UnexpectedTerminal";
            string? failure = CommandTerminalRule.Evaluate(terminal, matched.Operation, matched.Metadata.ExpectedProgressRevision, Commands.ProgressRevision,
                Batch.Completed, Batch.Open, Batch.Class, TargetClass);
            if (failure != null) return failure;
            if (!Commands.CompleteMatchedTerminal(matched, terminal)) return "PendingTerminalMismatch";
            Batch.ConsumeCompleted();
            return null;
        }
    }
}
