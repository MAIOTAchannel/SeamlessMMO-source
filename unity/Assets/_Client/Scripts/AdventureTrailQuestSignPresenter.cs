using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 専用 Adventure scene の依頼人標識を、Gateway 同期済み quest state だけで更新する。
/// 標識は操作点ではなく、次に向かう固定 NPC/目的を示す表示専用の案内である。
/// </summary>
[DisallowMultipleComponent]
public sealed class AdventureTrailQuestSignPresenter : MonoBehaviour
{
    [SerializeField] private string requesterNodeId = AdventureWorldLayout.RequesterNodeId;

    /// <summary>対象となる依頼人ノード ID。</summary>
    public string RequesterNodeId => requesterNodeId;

    private ClientQuestSystem _quests;
    private TextMesh _label;

#if UNITY_EDITOR
    public void ConfigureForEditor(string nodeId) => requesterNodeId = nodeId ?? string.Empty;
#endif

    private void Awake()
    {
        BuildLabel();
        ResolveQuestSystem();
        Redraw();
    }

    private void Update()
    {
        if (_quests == null)
            ResolveQuestSystem();
    }

    private void OnDestroy()
    {
        if (_quests != null)
            _quests.QuestsChanged -= Redraw;
    }

    private void ResolveQuestSystem()
    {
        ClientQuestSystem resolved = FindFirstObjectByType<ClientQuestSystem>();
        if (resolved == _quests)
            return;
        if (_quests != null)
            _quests.QuestsChanged -= Redraw;
        _quests = resolved;
        if (_quests != null)
            _quests.QuestsChanged += Redraw;
        Redraw();
    }

    private void BuildLabel()
    {
        Transform previous = transform.Find("QuestStateLabel");
        if (previous != null)
        {
            _label = previous.GetComponent<TextMesh>();
            if (_label != null)
                return;
        }

        var labelObject = new GameObject("QuestStateLabel");
        labelObject.transform.SetParent(transform, worldPositionStays: false);
        labelObject.transform.localPosition = new Vector3(0f, 2.1f, 0f);
        labelObject.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
        _label = labelObject.AddComponent<TextMesh>();
        _label.font = ResolveLabelFont();
        _label.anchor = TextAnchor.MiddleCenter;
        _label.alignment = TextAlignment.Center;
        _label.characterSize = 0.11f;
        _label.fontSize = 42;
        _label.color = new Color(1f, 0.89f, 0.42f, 1f);
    }

    private void Redraw()
    {
        if (_label == null)
            return;

        // Frost の World レイヤーで投影表示するため、3D TextMesh は非表示に保つ。
        if (_label.TryGetComponent(out Renderer meshRenderer))
            meshRenderer.enabled = false;
    }

    internal static string BuildLabelText(IReadOnlyList<ClientQuestView> quests, string nodeId)
    {
        ClientQuestView active = null;
        ClientQuestView available = null;
        ClientQuestView claimed = null;
        if (quests != null)
        {
            foreach (ClientQuestView quest in quests)
            {
                if (quest == null || !string.Equals(quest.RequesterNodeId, nodeId, System.StringComparison.Ordinal))
                    continue;
                if (quest.Status == ClientQuestStatus.Completed)
                    return Compose("依頼人", "報告できます", quest.NextObjective);
                if (quest.Status == ClientQuestStatus.Active && active == null)
                    active = quest;
                else if (quest.Status == ClientQuestStatus.Available && available == null)
                    available = quest;
                else if (quest.Status == ClientQuestStatus.Claimed && claimed == null)
                    claimed = quest;
            }
        }

        if (active != null)
            return Compose("依頼人", "進行中", active.NextObjective);
        if (available != null)
            return available.CanAccept
                ? Compose("依頼人", "話しかけて依頼を受ける", available.NextObjective)
                : Compose("依頼人", available.UnavailableReason, available.NextObjective);
        if (claimed != null)
            return Compose("依頼人", "次の依頼を確認", claimed.NextObjective);
        return "依頼人\nquest state を同期中";
    }

    internal static Font ResolveLabelFont() => HudFont.Resolve();

    private static string Compose(string heading, string state, string nextObjective)
    {
        string label = heading + "\n" + (string.IsNullOrWhiteSpace(state) ? "話しかける" : state);
        return string.IsNullOrWhiteSpace(nextObjective) ? label : label + "\n次: " + nextObjective;
    }
}
