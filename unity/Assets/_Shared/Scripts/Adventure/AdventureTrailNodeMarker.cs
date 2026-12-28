using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// VS-00 の専用ワールドに置く、固定地点の Client / Server 共通マーカーです。
/// 実際の操作要求・UI は後続 VS でこの正本を参照して実装します。
/// </summary>
[DisallowMultipleComponent]
public sealed class AdventureTrailNodeMarker : MonoBehaviour
{
    [SerializeField] private AdventureWorldLayout layout;
    [SerializeField] private string nodeId;
    [SerializeField] private List<string> questContentIds = new();

    public AdventureWorldLayout Layout => layout;
    public string NodeId => nodeId;
    public IReadOnlyList<string> QuestContentIds => questContentIds;

#if UNITY_EDITOR
    /// <summary>VS-00 の決定的 scene 生成時だけ使用する設定入口です。</summary>
    public void ConfigureForEditor(AdventureWorldLayout value, string id, IEnumerable<string> quests)
    {
        layout = value;
        nodeId = id ?? string.Empty;
        questContentIds = quests != null ? new List<string>(quests) : new List<string>();
    }
#endif
}
