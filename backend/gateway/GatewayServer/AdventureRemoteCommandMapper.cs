using Seamless.Progression;

namespace GatewayServer
{
    /// <summary>
    /// remote progress での冒険操作を canonical command と操作結果に写像する純粋規則。I/O や session 状態は扱わず、
    /// Gateway (<c>GatewayAdventureRemoteOperations</c>) と単体テストが同じ規則を共有する。
    /// </summary>
    internal static class AdventureRemoteCommandMapper
    {
        /// <summary>Client が宣言できる canonical operation。</summary>
        public static bool IsRemoteAdventureOperation(string? operation)
            => operation is "Gather" or "Craft" or "AcceptQuest" or "ClaimQuestReward" or "Equip" or "Unequip";

        /// <summary>
        /// (InteractionKind, NodeId) と現在のクエスト状態から canonical command を決める。Legacy の
        /// ExecuteVerifiedAdventureInteraction と同じ Node 規則・依頼人の優先順位を使う。
        /// </summary>
        public static bool TryMap(
            int interactionKind, string? nodeId, IReadOnlyList<ProgressQuestSnapshot>? quests,
            out NormalProgressCommand command, out string successCode, out string failureCode)
        {
            command = new NormalProgressCommand();
            successCode = string.Empty;
            failureCode = "InvalidNode";
            switch (interactionKind, nodeId ?? string.Empty)
            {
                case (3, "trail_grassland_iron_ore_01"):
                case (3, "trail_grassland_fiber_01"):
                    command = new NormalProgressCommand { Operation = "Gather", GatherNodeId = nodeId! };
                    successCode = "Gathered";
                    return true;
                case (2, "trail_village_crafting_station"):
                    command = new NormalProgressCommand { Operation = "Craft", RecipeId = "recipe_trail_armor" };
                    successCode = "Crafted";
                    return true;
                case (1, "trail_village_requester"):
                    if (!TryResolveRequesterQuestCommand(quests ?? [], out command))
                    {
                        failureCode = "InvalidState";
                        return false;
                    }
                    successCode = "QuestUpdated";
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>依頼人 Node での次の一手（受注 → 報告 → 次クエスト受注）。未受注のクエストは Available とみなす。</summary>
        public static bool TryResolveRequesterQuestCommand(IReadOnlyList<ProgressQuestSnapshot> quests, out NormalProgressCommand command)
        {
            command = new NormalProgressCommand();
            int Status(string questId) => quests.FirstOrDefault(quest => quest.QuestId == questId)?.Status ?? (int)QuestStatus.Available;
            int preparation = Status("q_trail_preparation");
            int guardian = Status("q_trail_guardian");
            if (preparation == (int)QuestStatus.Available)
                command = new NormalProgressCommand { Operation = "AcceptQuest", QuestId = "q_trail_preparation" };
            else if (preparation == (int)QuestStatus.Completed)
                command = new NormalProgressCommand { Operation = "ClaimQuestReward", QuestId = "q_trail_preparation" };
            else if (guardian == (int)QuestStatus.Available && preparation == (int)QuestStatus.Claimed)
                command = new NormalProgressCommand { Operation = "AcceptQuest", QuestId = "q_trail_guardian" };
            else if (guardian == (int)QuestStatus.Completed)
                command = new NormalProgressCommand { Operation = "ClaimQuestReward", QuestId = "q_trail_guardian" };
            else
                return false;
            return true;
        }

        /// <summary>canonical command の完了を Client 向け操作結果へ写像する。</summary>
        public readonly record struct OperationOutcome(bool Succeeded, string ResultCode, string Message, bool SequenceConsumed, bool Retryable);

        public static OperationOutcome MapCompletion(NormalProgressResponse response, string successCode)
        {
            string message = response.Message ?? string.Empty;
            if (response.Outcome is "Busy" or "OutboxBackpressure" or "Unavailable" or "Canceled" or "Unknown")
                // 通信不明・一時的な pending 結果。同じ execution/sequence を再送できる。
                return new(false, "NotReady", message, SequenceConsumed: false, Retryable: true);
            if (response.Outcome == "Ok" && response.Recorded)
                return new(true, successCode, "Interaction completed.", SequenceConsumed: true, Retryable: false);
            // 記録済みの業務拒否（StaleRevision / Cooldown / NotEnoughItems 等）は sequence を消費した終端結果。
            // 未記録の protocol 拒否（InvalidInput / SequenceOutOfOrder 等）は消費せず、再送も許さない。
            return new(false, response.Outcome, message, SequenceConsumed: response.Recorded, Retryable: false);
        }
    }

    /// <summary>remote snapshot をクエスト表示 packet へ写像する規則。Legacy の QuestService.GetSnapshot と同じ意味を持つ。</summary>
    internal static class RemoteQuestProjection
    {
        public static bool CanAccept(QuestDefinition definition, IReadOnlyDictionary<string, ProgressQuestSnapshot> accepted)
            => definition.PrerequisiteQuestId is not string prerequisite ||
               (accepted.TryGetValue(prerequisite, out ProgressQuestSnapshot? required) && required.Status == (int)QuestStatus.Claimed);

        public static string NextObjective(QuestDefinition definition, long[] counts)
        {
            for (int index = 0; index < definition.Objectives.Count && index < counts.Length; index++)
                if (counts[index] < definition.Objectives[index].RequiredCount)
                    return definition.Objectives[index].Description;
            return string.Empty;
        }
    }
}
