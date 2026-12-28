using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>F8: クエスト・パーティ・フレンド・ギルド・スキルツリー・スキル入替・図鑑ページの EditMode テスト。</summary>
public class FrostSocialAndProgressMenuTests
{
    private readonly List<GameObject> _created = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject go in _created)
        {
            if (go != null)
                UnityEngine.Object.DestroyImmediate(go);
        }

        _created.Clear();
        if (FrostUiRoot.Instance != null)
            UnityEngine.Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
        HudInputGate.IsModalOpen = false;
        HudInputGate.IsComposingText = false;
    }

    private FrostMenuShellPresenter CreateShellWithAllF8Pages(out GameObject host)
    {
        host = new GameObject("F8Host");
        _created.Add(host);
        host.AddComponent<ClientStatusSystem>();
        host.AddComponent<ClientSkillSystem>();
        host.AddComponent<ClientInventorySystem>();
        host.AddComponent<ClientQuestSystem>();
        host.AddComponent<ClientPartySystem>();
        host.AddComponent<ClientFriendSystem>();
        host.AddComponent<ClientGuildSystem>();
        host.AddComponent<FrostCharacterPage>();
        host.AddComponent<FrostBagPage>();
        host.AddComponent<FrostQuestPage>();
        host.AddComponent<FrostPartyPage>();
        host.AddComponent<FrostFriendPage>();
        host.AddComponent<FrostGuildPage>();
        host.AddComponent<FrostSkillTreePage>();
        host.AddComponent<FrostSkillLoadoutPage>();
        host.AddComponent<FrostCompendiumPage>();
        return host.AddComponent<FrostMenuShellPresenter>();
    }

    [Test]
    public void AllF8Pages_RegisterAndOpenByPageIdWithPullBackCamera()
    {
        FrostMenuShellPresenter shell = CreateShellWithAllF8Pages(out _);
        string[] pageIds = { "quest", "party", "friend", "guild", "skill-tree", "skill-loadout", "compendium" };

        for (int i = 0; i < pageIds.Length; i++)
        {
            Assert.IsTrue(shell.TryOpenPage(pageIds[i]), $"Failed to open page {pageIds[i]}");
            Assert.AreEqual(i + 2, shell.SelectedTabIndex);
            Assert.AreEqual(FrostAvatarCameraMode.PullBack, shell.AvatarView.Rig.CameraMode);
        }
    }

    [Test]
    public void QuestPage_StatusLabelsMatchFrostText()
    {
        Assert.AreEqual(FrostText.QuestStatusAvailable, FrostQuestPage.DescribeStatus(ClientQuestStatus.Available));
        Assert.AreEqual(FrostText.QuestStatusActive, FrostQuestPage.DescribeStatus(ClientQuestStatus.Active));
        Assert.AreEqual(FrostText.QuestStatusCompleted, FrostQuestPage.DescribeStatus(ClientQuestStatus.Completed));
        Assert.AreEqual(FrostText.QuestStatusClaimed, FrostQuestPage.DescribeStatus(ClientQuestStatus.Claimed));
    }

    [Test]
    public void SkillTreePage_DescribesLearnedUnlockableAndLockedSkills()
    {
        Assert.AreEqual("取得済み", FrostSkillTreePage.DescribeState(new ClientSkillView { IsLearned = true }));
        Assert.AreEqual("開放 (2pt)", FrostSkillTreePage.DescribeState(new ClientSkillView { CanUnlock = true, PointCost = 2 }));
        Assert.AreEqual("必要 3pt", FrostSkillTreePage.DescribeState(new ClientSkillView { PointCost = 3 }));
        Assert.AreEqual("前提: skill_root", FrostSkillTreePage.DescribeState(new ClientSkillView { ParentSkillId = "skill_root", PointCost = 1 }));
    }

    [Test]
    public void FriendPage_DisablesRichTextAndTogglesSystemVisibility()
    {
        FrostMenuShellPresenter shell = CreateShellWithAllF8Pages(out GameObject host);
        Assert.IsTrue(shell.TryOpenPage("friend"));
        Assert.AreEqual(FrostText.FriendKeyHint, shell.RootElement.Q<Label>("key-hint").text);

        // フレンドページのラベルはリッチテキスト無効
        FrostFriendPage friendPage = host.GetComponent<FrostFriendPage>();
        VisualElement friendRoot = friendPage.BuildView();
        Label sub = friendRoot.Q<Label>("page-sub");
        Assert.IsFalse(sub.enableRichText);

        shell.Close();
        Assert.IsFalse(shell.IsOpen);
    }

    [Test]
    public void PartyAndGuildPages_ShowModeChipsAndActionBar()
    {
        FrostMenuShellPresenter shell = CreateShellWithAllF8Pages(out GameObject host);

        Assert.IsTrue(shell.TryOpenPage("party"));
        VisualElement partyRoot = host.GetComponent<FrostPartyPage>().BuildView();
        Assert.AreEqual(2, partyRoot.Q<VisualElement>("page-chips").childCount);
        Assert.AreEqual(2, partyRoot.Q<VisualElement>("page-actions").childCount);

        Assert.IsTrue(shell.TryOpenPage("guild"));
        VisualElement guildRoot = host.GetComponent<FrostGuildPage>().BuildView();
        Assert.AreEqual(2, guildRoot.Q<VisualElement>("page-chips").childCount);
        Assert.AreEqual(3, guildRoot.Q<VisualElement>("page-actions").childCount);
    }

    [Test]
    public void SkillLoadoutPage_BuildsSixOrbsAndCompendiumShowsSubtitle()
    {
        FrostMenuShellPresenter shell = CreateShellWithAllF8Pages(out GameObject host);

        Assert.IsTrue(shell.TryOpenPage("skill-loadout"));
        VisualElement loadoutRoot = host.GetComponent<FrostSkillLoadoutPage>().BuildView();
        Assert.AreEqual(6, loadoutRoot.Q<VisualElement>("loadout-page-orbs").childCount);

        Assert.IsTrue(shell.TryOpenPage("compendium"));
        VisualElement compRoot = host.GetComponent<FrostCompendiumPage>().BuildView();
        StringAssert.Contains("発見済み", compRoot.Q<Label>("page-sub").text);
    }
}
