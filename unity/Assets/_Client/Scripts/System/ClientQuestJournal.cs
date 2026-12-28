using System.Collections.Generic;
using UnityEngine;

/// <summary>クエスト管理画面の絞り込み。</summary>
public enum ClientQuestFilter
{
    /// <summary>全件（報酬受取済みを含む）。</summary>
    All = 0,
    /// <summary>受注中のみ。</summary>
    Active = 1,
    /// <summary>未受注のみ。</summary>
    Available = 2,
    /// <summary>達成（報酬未受取）のみ。</summary>
    Completed = 3,
}

/// <summary>
/// クエスト管理画面の絞り込みと選択位置のロジック。
///
/// あえて <see cref="MonoBehaviour"/> にせず、Unity のライフサイクルに依存しないプレーンな
/// クラスにしている（<see cref="ClientMenuSettings"/> と同じ理由）。表示と入力の受け取りは
/// <see cref="QuestJournalPresenter"/> の責務で、クエストの状態そのものは
/// <see cref="ClientQuestSystem"/> が保持する。仕様は docs/quest-journal-spec.md 第 2 章に対応する。
/// </summary>
public sealed class ClientQuestJournal
{
    private static readonly ClientQuestFilter[] FilterOrder =
    {
        ClientQuestFilter.All,
        ClientQuestFilter.Active,
        ClientQuestFilter.Available,
        ClientQuestFilter.Completed,
    };

    /// <summary>現在の絞り込み。</summary>
    public ClientQuestFilter Filter { get; private set; } = ClientQuestFilter.All;

    /// <summary>絞り込み後の一覧における選択位置。</summary>
    public int SelectedIndex { get; private set; }

    /// <summary>
    /// 絞り込みを <paramref name="delta"/> 段ずらします。端では反対側へ循環します。
    /// 絞り込みが変わると選択位置は先頭へ戻します（件数が変わるため）。
    /// </summary>
    /// <param name="delta">ずらす段数。負値で逆方向。</param>
    public void CycleFilter(int delta)
    {
        int index = System.Array.IndexOf(FilterOrder, Filter);
        int length = FilterOrder.Length;

        // C# の % は負値で負を返すため、必ず正へ寄せてから剰余を取る。
        int next = ((index + delta) % length + length) % length;
        if (FilterOrder[next] == Filter)
            return;

        Filter = FilterOrder[next];
        SelectedIndex = 0;
    }

    /// <summary>
    /// 選択位置を <paramref name="delta"/> だけ動かし、0〜<paramref name="visibleCount"/>-1 へクランプします。
    /// 循環はしません（端で止まる）。
    /// </summary>
    /// <param name="delta">移動量。</param>
    /// <param name="visibleCount">絞り込み後の件数。</param>
    /// <returns>クランプ後の選択位置。</returns>
    public int MoveSelection(int delta, int visibleCount)
    {
        SelectedIndex = ClampIndex(SelectedIndex + delta, visibleCount);
        return SelectedIndex;
    }

    /// <summary>
    /// 選択位置を指定の位置へ移し、0〜<paramref name="visibleCount"/>-1 へクランプします。
    /// マウスで行をクリックしたときのように、移動量ではなく行番号が直接分かる場合に使います。
    /// </summary>
    /// <param name="index">移動先の行番号。</param>
    /// <param name="visibleCount">絞り込み後の件数。</param>
    /// <returns>クランプ後の選択位置。</returns>
    public int SetSelection(int index, int visibleCount)
    {
        SelectedIndex = ClampIndex(index, visibleCount);
        return SelectedIndex;
    }

    /// <summary>
    /// 選択位置を現在の件数へクランプします。絞り込みの切替や、サーバー配信で件数が
    /// 変わったあとに呼び、範囲外へ取り残されないようにします。
    /// </summary>
    /// <param name="visibleCount">絞り込み後の件数。</param>
    /// <returns>クランプ後の選択位置。</returns>
    public int ClampSelection(int visibleCount)
    {
        SelectedIndex = ClampIndex(SelectedIndex, visibleCount);
        return SelectedIndex;
    }

    /// <summary>
    /// 現在の絞り込みに一致するクエストだけを、元の並び順のまま返します。
    /// </summary>
    /// <param name="quests">全クエスト（配信順）。</param>
    /// <returns>絞り込み後の一覧。</returns>
    public List<ClientQuestView> ApplyFilter(IReadOnlyList<ClientQuestView> quests)
    {
        var result = new List<ClientQuestView>();
        if (quests == null)
            return result;

        foreach (ClientQuestView quest in quests)
        {
            if (quest != null && Matches(Filter, quest.Status))
                result.Add(quest);
        }

        return result;
    }

    /// <summary>
    /// 絞り込み後の一覧から、現在選択されているクエストを返します。
    /// </summary>
    /// <param name="visibleQuests">絞り込み後の一覧。</param>
    /// <returns>選択中のクエスト。対象が無ければ null。</returns>
    public ClientQuestView GetSelected(IReadOnlyList<ClientQuestView> visibleQuests)
    {
        if (visibleQuests == null || visibleQuests.Count == 0)
            return null;

        int index = ClampSelection(visibleQuests.Count);
        return visibleQuests[index];
    }

    /// <summary>指定した状態が、指定した絞り込みの対象かどうかを返します。</summary>
    /// <param name="filter">絞り込み。</param>
    /// <param name="status">クエストの状態。</param>
    /// <returns>対象なら <c>true</c>。</returns>
    public static bool Matches(ClientQuestFilter filter, ClientQuestStatus status) => filter switch
    {
        ClientQuestFilter.All => true,
        ClientQuestFilter.Active => status == ClientQuestStatus.Active,
        ClientQuestFilter.Available => status == ClientQuestStatus.Available,
        ClientQuestFilter.Completed => status == ClientQuestStatus.Completed,
        _ => true,
    };

    /// <summary>絞り込みの表示名。</summary>
    /// <param name="filter">絞り込み。</param>
    /// <returns>画面に出す文言。</returns>
    public static string Describe(ClientQuestFilter filter) => filter switch
    {
        ClientQuestFilter.All => "すべて",
        ClientQuestFilter.Active => "進行中",
        ClientQuestFilter.Available => "未受注",
        ClientQuestFilter.Completed => "達成",
        _ => filter.ToString(),
    };

    private static int ClampIndex(int index, int count)
        => count <= 0 ? 0 : Mathf.Clamp(index, 0, count - 1);
}
