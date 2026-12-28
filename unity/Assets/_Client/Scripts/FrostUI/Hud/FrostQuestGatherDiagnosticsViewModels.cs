using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>クエスト追跡1目的分の表示値。</summary>
public readonly struct FrostQuestObjectiveState
{
    /// <summary>表示テキスト（「薬草を集める  2/3」）。</summary>
    public readonly string Text;

    /// <summary>達成済みか（打消し線対象）。</summary>
    public readonly bool Satisfied;

    internal FrostQuestObjectiveState(string text, bool satisfied)
    {
        Text = text;
        Satisfied = satisfied;
    }
}

/// <summary>クエスト追跡1件分の表示値。</summary>
public sealed class FrostQuestEntryState
{
    /// <summary>題名。</summary>
    public string Title { get; }

    /// <summary>状態ラベル（「進行中」「達成」など）。</summary>
    public string StatusLabel { get; }

    /// <summary>完了状態か。</summary>
    public bool IsCompleted { get; }

    /// <summary>目的ごとの進捗。</summary>
    public IReadOnlyList<FrostQuestObjectiveState> Objectives { get; }

    /// <summary>補足行（次・目的地・依頼人案内）。</summary>
    public IReadOnlyList<string> MetaLines { get; }

    internal FrostQuestEntryState(
        string title,
        string statusLabel,
        bool isCompleted,
        IReadOnlyList<FrostQuestObjectiveState> objectives,
        IReadOnlyList<string> metaLines)
    {
        Title = title;
        StatusLabel = statusLabel;
        IsCompleted = isCompleted;
        Objectives = objectives;
        MetaLines = metaLines;
    }
}

/// <summary>クエスト追跡 HUD の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostQuestHudViewModel
{
    /// <summary>進行中と達成済みのクエストだけを追跡対象として返す。</summary>
    public static List<FrostQuestEntryState> BuildTracked(IReadOnlyList<ClientQuestView> quests)
    {
        var result = new List<FrostQuestEntryState>();
        if (quests == null)
            return result;

        for (int i = 0; i < quests.Count; i++)
        {
            ClientQuestView quest = quests[i];
            if (quest == null || (quest.Status != ClientQuestStatus.Active && quest.Status != ClientQuestStatus.Completed))
                continue;

            var objectives = new List<FrostQuestObjectiveState>();
            if (quest.Objectives != null)
            {
                for (int j = 0; j < quest.Objectives.Count; j++)
                {
                    ClientQuestView.Objective obj = quest.Objectives[j];
                    string text = $"{obj.Description}  {obj.Progress}/{obj.Required}";
                    objectives.Add(new FrostQuestObjectiveState(text, obj.IsSatisfied));
                }
            }

            var meta = new List<string>();
            if (!string.IsNullOrEmpty(quest.NextObjective))
                meta.Add(FrostText.QuestNextPrefix + quest.NextObjective);

            string destination = DescribeDestination(quest);
            if (!string.IsNullOrEmpty(destination))
                meta.Add(FrostText.QuestDestinationPrefix + destination);

            if (quest.RequiresRequesterInteraction && quest.Status == ClientQuestStatus.Completed)
                meta.Add("依頼人 NPC で E: 報告");

            result.Add(new FrostQuestEntryState(
                quest.Title ?? string.Empty,
                DescribeStatus(quest.Status),
                quest.Status == ClientQuestStatus.Completed,
                objectives,
                meta));
        }

        return result;
    }

    /// <summary>クエスト状態の日本語表示。</summary>
    public static string DescribeStatus(ClientQuestStatus status) => status switch
    {
        ClientQuestStatus.Available => FrostText.QuestStatusAvailable,
        ClientQuestStatus.Active => FrostText.QuestStatusActive,
        ClientQuestStatus.Completed => FrostText.QuestStatusCompleted,
        ClientQuestStatus.Claimed => FrostText.QuestStatusClaimed,
        _ => status.ToString(),
    };

    /// <summary>目的地の案内名。該当しなければ空文字。</summary>
    public static string DescribeDestination(ClientQuestView view)
    {
        if (view == null)
            return string.Empty;

        if (view.RequiresRequesterInteraction &&
            (view.Status == ClientQuestStatus.Available || view.Status == ClientQuestStatus.Completed))
            return "村の依頼人";

        string objective = view.NextObjective ?? string.Empty;
        if (objective.Contains("鉄鉱石", StringComparison.Ordinal) ||
            objective.Contains("繊維", StringComparison.Ordinal) ||
            objective.Contains("スライム", StringComparison.Ordinal) ||
            objective.Contains("守護者", StringComparison.Ordinal))
            return "草原";

        if (objective.Contains("仕立て", StringComparison.Ordinal) ||
            objective.Contains("胴当てを装備", StringComparison.Ordinal))
            return "村の仕立て台";

        return string.Empty;
    }

    /// <summary>追跡パネルを表示するか。</summary>
    public static bool ShouldShow(bool userVisible, int trackedCount) => userVisible && trackedCount > 0;
}

/// <summary>採取・近接操作プロンプトの表示値。</summary>
public readonly struct FrostGatherPromptState : IEquatable<FrostGatherPromptState>
{
    /// <summary>表示するか。</summary>
    public readonly bool Visible;

    /// <summary>キー表示を出すか（フィードバック文言のときは false）。</summary>
    public readonly bool ShowKey;

    /// <summary>キー表示の文字（「E」など）。</summary>
    public readonly string KeyLabel;

    /// <summary>操作名またはフィードバック文言。</summary>
    public readonly string Text;

    /// <summary>非表示状態。</summary>
    public static FrostGatherPromptState Hidden => new(false, false, string.Empty, string.Empty);

    internal FrostGatherPromptState(bool visible, bool showKey, string keyLabel, string text)
    {
        Visible = visible;
        ShowKey = showKey;
        KeyLabel = keyLabel ?? string.Empty;
        Text = text ?? string.Empty;
    }

    /// <inheritdoc />
    public bool Equals(FrostGatherPromptState other)
        => Visible == other.Visible && ShowKey == other.ShowKey && KeyLabel == other.KeyLabel && Text == other.Text;

    /// <inheritdoc />
    public override bool Equals(object obj) => obj is FrostGatherPromptState other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Visible, ShowKey, KeyLabel, Text);
}

/// <summary>採取・近接操作プロンプトの表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostGatherPromptViewModel
{
    /// <summary>近接操作のプロンプト（「[E] 薬草を採取」）を作る。</summary>
    public static FrostGatherPromptState BuildAction(string keyName, string actionText)
    {
        if (string.IsNullOrEmpty(actionText))
            return FrostGatherPromptState.Hidden;

        string key = FrostSkillBarViewModel.FormatKeyLabel(keyName);
        if (string.IsNullOrEmpty(key))
            key = "E";

        return new FrostGatherPromptState(true, true, key, actionText);
    }

    /// <summary>採取完了や失敗などのフィードバック文言を作る。</summary>
    public static FrostGatherPromptState BuildFeedback(string message)
    {
        if (string.IsNullOrEmpty(message))
            return FrostGatherPromptState.Hidden;

        return new FrostGatherPromptState(true, false, string.Empty, message);
    }
}

/// <summary>通信診断 HUD の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostDiagnosticsViewModel
{
    /// <summary>接続情報から表示文字列を組み立てる。</summary>
    public static string Build(
        bool initialized,
        bool isConnected,
        int pingMilliseconds,
        int zoneId,
        int localEntityId,
        float visibilityDistance,
        int maxVisibleOtherPlayers)
    {
        if (!initialized)
            return FrostText.DiagnosticsUninitialized;

        string ping = pingMilliseconds >= 0 ? $"{pingMilliseconds} ms" : "--";
        string distance = visibilityDistance.ToString("0", CultureInfo.InvariantCulture);
        return $"接続: {(isConnected ? "接続中" : "未接続")}  Ping: {ping}\n"
            + $"Zone: {zoneId}  Entity: {localEntityId}\n"
            + $"受信範囲: {distance} m / {maxVisibleOtherPlayers} 人";
    }
}
