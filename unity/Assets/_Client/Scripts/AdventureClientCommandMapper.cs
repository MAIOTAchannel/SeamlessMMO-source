using System;

/// <summary>
/// remote progress では冒険操作を canonical command として送るため、Client 側で (Node, kind) と
/// 現在のクエスト表示状態から operation を宣言する。Gateway は同じ規則（AdventureRemoteCommandMapper）で
/// 写像し直し、食い違えば InvalidInput で確定させる。状態の権威は Gateway packet にある。
/// </summary>
public static class AdventureClientCommandMapper
{
    public const string PreparationQuestId = "q_trail_preparation";
    public const string GuardianQuestId = "q_trail_guardian";

    public static bool TryResolveOperation(string nodeId, int interactionKind, ClientQuestSystem quests, out string operation)
    {
        operation = string.Empty;
        switch (interactionKind, nodeId ?? string.Empty)
        {
            case (3, "trail_grassland_iron_ore_01"):
            case (3, "trail_grassland_fiber_01"):
                operation = "Gather";
                return true;
            case (2, "trail_village_crafting_station"):
                operation = "Craft";
                return true;
            case (1, "trail_village_requester"):
                return TryResolveRequesterOperation(quests, out operation);
            default:
                return false;
        }
    }

    /// <summary>依頼人 Node の次の一手: 旅支度の受注 → 報告 → 守護者の受注 → 報告。</summary>
    public static bool TryResolveRequesterOperation(ClientQuestSystem quests, out string operation)
    {
        operation = string.Empty;
        ClientQuestStatus preparation = StatusOf(quests, PreparationQuestId);
        ClientQuestStatus guardian = StatusOf(quests, GuardianQuestId);
        if (preparation == ClientQuestStatus.Available)
            operation = "AcceptQuest";
        else if (preparation == ClientQuestStatus.Completed)
            operation = "ClaimQuestReward";
        else if (guardian == ClientQuestStatus.Available && preparation == ClientQuestStatus.Claimed)
            operation = "AcceptQuest";
        else if (guardian == ClientQuestStatus.Completed)
            operation = "ClaimQuestReward";
        else
            return false;
        return true;
    }

    private static ClientQuestStatus StatusOf(ClientQuestSystem quests, string questId)
    {
        if (quests == null)
            return ClientQuestStatus.Available;
        foreach (ClientQuestView view in quests.GetOrderedQuests())
            if (string.Equals(view.QuestId, questId, StringComparison.Ordinal))
                return view.Status;
        return ClientQuestStatus.Available;
    }
}
