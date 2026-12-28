using System.Collections.Generic;
using NUnit.Framework;

/// <summary>
/// クエスト管理画面の絞り込み・選択ロジック（docs/quest-journal-spec.md 2・5 章）を固定するテスト。
///
/// ClientQuestJournal は MonoBehaviour ではないプレーンなクラスなので、
/// 表示や入力（QuestJournalPresenter の責務）には触れない。
/// </summary>
[TestFixture]
public class ClientQuestJournalTests
{
    private static ClientQuestView Quest(string id, ClientQuestStatus status)
        => new() { QuestId = id, Title = id, Status = status };

    /// <summary>4 状態を 1 件ずつ含む、配信順の一覧。</summary>
    private static List<ClientQuestView> SampleQuests() => new()
    {
        Quest("q_available", ClientQuestStatus.Available),
        Quest("q_active", ClientQuestStatus.Active),
        Quest("q_completed", ClientQuestStatus.Completed),
        Quest("q_claimed", ClientQuestStatus.Claimed),
    };

    // -------------------------------------------------------------------------
    // 絞り込み
    // -------------------------------------------------------------------------

    [Test]
    public void Matches_MapsEachFilterToItsStatus()
    {
        Assert.IsTrue(ClientQuestJournal.Matches(ClientQuestFilter.All, ClientQuestStatus.Claimed));

        Assert.IsTrue(ClientQuestJournal.Matches(ClientQuestFilter.Active, ClientQuestStatus.Active));
        Assert.IsFalse(ClientQuestJournal.Matches(ClientQuestFilter.Active, ClientQuestStatus.Available));

        Assert.IsTrue(ClientQuestJournal.Matches(ClientQuestFilter.Available, ClientQuestStatus.Available));
        Assert.IsFalse(ClientQuestJournal.Matches(ClientQuestFilter.Available, ClientQuestStatus.Completed));

        Assert.IsTrue(ClientQuestJournal.Matches(ClientQuestFilter.Completed, ClientQuestStatus.Completed));
        Assert.IsFalse(ClientQuestJournal.Matches(ClientQuestFilter.Completed, ClientQuestStatus.Claimed));
    }

    [Test]
    public void ApplyFilter_KeepsOnlyMatchingQuestsInDeliveryOrder()
    {
        var journal = new ClientQuestJournal();
        List<ClientQuestView> quests = SampleQuests();

        Assert.AreEqual(4, journal.ApplyFilter(quests).Count);

        journal.CycleFilter(1); // All → Active
        List<ClientQuestView> active = journal.ApplyFilter(quests);
        Assert.AreEqual(1, active.Count);
        Assert.AreEqual("q_active", active[0].QuestId);
    }

    [Test]
    public void ApplyFilter_PreservesTheOriginalOrder()
    {
        var journal = new ClientQuestJournal();
        var quests = new List<ClientQuestView>
        {
            Quest("q_b", ClientQuestStatus.Available),
            Quest("q_a", ClientQuestStatus.Active),
            Quest("q_c", ClientQuestStatus.Available),
        };

        journal.CycleFilter(2); // All → Active → Available
        List<ClientQuestView> filtered = journal.ApplyFilter(quests);

        Assert.AreEqual(new[] { "q_b", "q_c" }, new[] { filtered[0].QuestId, filtered[1].QuestId });
    }

    [Test]
    public void CycleFilter_WrapsAroundInBothDirections()
    {
        var journal = new ClientQuestJournal();
        Assert.AreEqual(ClientQuestFilter.All, journal.Filter);

        journal.CycleFilter(-1);
        Assert.AreEqual(ClientQuestFilter.Completed, journal.Filter);

        journal.CycleFilter(1);
        Assert.AreEqual(ClientQuestFilter.All, journal.Filter);

        for (int i = 0; i < 4; i++)
            journal.CycleFilter(1);
        Assert.AreEqual(ClientQuestFilter.All, journal.Filter);
    }

    [Test]
    public void CycleFilter_ResetsSelectionBecauseTheCountChanges()
    {
        var journal = new ClientQuestJournal();
        journal.MoveSelection(3, 4);
        Assert.AreEqual(3, journal.SelectedIndex);

        journal.CycleFilter(1);

        Assert.AreEqual(0, journal.SelectedIndex);
    }

    // -------------------------------------------------------------------------
    // 選択
    // -------------------------------------------------------------------------

    [Test]
    public void MoveSelection_ClampsWithoutWrapping()
    {
        var journal = new ClientQuestJournal();

        Assert.AreEqual(0, journal.MoveSelection(-1, 3), "先頭より上へは行かない。");
        Assert.AreEqual(2, journal.MoveSelection(5, 3), "末尾より下へは行かない。");
        Assert.AreEqual(2, journal.MoveSelection(1, 3));
    }

    [Test]
    public void ClampSelection_PullsTheCursorBackWhenTheFilteredCountShrinks()
    {
        var journal = new ClientQuestJournal();
        journal.MoveSelection(3, 4);
        Assert.AreEqual(3, journal.SelectedIndex);

        // 絞り込みではなくサーバー配信で件数が減った場合でも、範囲外に取り残されない。
        Assert.AreEqual(1, journal.ClampSelection(2));
    }

    [Test]
    public void Selection_StaysAtZeroWhenNothingMatches()
    {
        var journal = new ClientQuestJournal();

        Assert.AreEqual(0, journal.MoveSelection(1, 0));
        Assert.AreEqual(0, journal.ClampSelection(0));
        Assert.IsNull(journal.GetSelected(new List<ClientQuestView>()));
        Assert.IsNull(journal.GetSelected(null));
    }

    [Test]
    public void GetSelected_ReturnsTheQuestUnderTheCursor()
    {
        var journal = new ClientQuestJournal();
        List<ClientQuestView> quests = SampleQuests();

        journal.MoveSelection(2, quests.Count);

        Assert.AreEqual("q_completed", journal.GetSelected(quests).QuestId);
    }

    [Test]
    public void ApplyFilter_ToleratesNullEntriesAndNullList()
    {
        var journal = new ClientQuestJournal();

        Assert.IsEmpty(journal.ApplyFilter(null));
        Assert.AreEqual(1, journal.ApplyFilter(new List<ClientQuestView> { null, Quest("q", ClientQuestStatus.Active) }).Count);
    }
}
