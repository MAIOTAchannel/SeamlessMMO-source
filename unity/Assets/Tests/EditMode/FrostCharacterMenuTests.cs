using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>F6: Frost メニュー枠・アバター・キャラクターページの EditMode テスト。</summary>
public class FrostCharacterMenuTests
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

    [Test]
    public void CharacterViewModel_FormatsStatusAndGold()
    {
        FrostCharacterStatusState state = FrostCharacterViewModel.BuildStatus(
            ClientCharacterClass.Warrior, 12, 450, 1000, 1400, 320, 88, 25);

        Assert.AreEqual("戦士", state.ClassLabel);
        Assert.AreEqual("Lv 12", state.LevelText);
        Assert.AreEqual("450 / 1,000", state.ExpText);
        Assert.AreEqual(0.45f, state.ExpRatio, 0.001f);
        Assert.AreEqual("1,400", state.MaxHealthText);
        Assert.AreEqual("320", state.MaxManaText);
        Assert.AreEqual("88", state.AttackText);
        Assert.AreEqual("25", state.DefenseText);
        Assert.AreEqual("1,250 G", FrostCharacterViewModel.FormatGold(1250));
    }

    [Test]
    public void CharacterViewModel_BuildsEquipmentAndDefenseDiff()
    {
        var catalog = new List<ClientItemDisplayView>
        {
            new() { ItemId = "armor_old", Name = "古い外套", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Body, FlatDefense = 12 },
            new() { ItemId = "armor_new", Name = "開拓外套", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Body, FlatDefense = 20 },
            new() { ItemId = "sword_iron", Name = "鉄の剣", Category = ClientItemCategory.Equipment, EquipSlot = ClientEquipmentSlot.Weapon, FlatDefense = 0 },
        };
        var inv = new List<ClientInventorySlotView>
        {
            new() { SlotIndex = 0, ItemId = "armor_new", Count = 1 },
            new() { SlotIndex = 1, ItemId = "sword_iron", Count = 1 },
        };

        List<FrostEquipSlotState> slots = FrostCharacterViewModel.BuildEquipment(
            inv,
            catalog,
            slot => slot == ClientEquipmentSlot.Body ? "armor_old" : string.Empty,
            slot => slot == ClientEquipmentSlot.Body ? 12 : 0);

        Assert.AreEqual(3, slots.Count);
        Assert.IsFalse(slots[0].HasEquipped);
        Assert.AreEqual(FrostText.EquipNone, slots[0].EquippedDisplayName);
        Assert.AreEqual(1, slots[0].Candidates.Count);
        Assert.AreEqual(string.Empty, slots[0].Candidates[0].DefenseDiffText);

        Assert.IsTrue(slots[2].HasEquipped);
        Assert.AreEqual("古い外套", slots[2].EquippedDisplayName);
        Assert.AreEqual(1, slots[2].Candidates.Count);
        Assert.AreEqual("防御 12 → 20", slots[2].Candidates[0].DefenseDiffText);
    }

    [Test]
    public void CharacterViewModel_FormatsSkillStatesAndAssignedSlot()
    {
        var skills = new List<ClientSkillView>
        {
            new() { SkillId = "s_ready", Name = "強撃", IsLearned = true, CooldownSeconds = 5f },
            new() { SkillId = "s_cd", Name = "防護", IsLearned = true, CooldownSeconds = 8f },
            new() { SkillId = "s_unlock", Name = "癒やし", IsLearned = false, CanUnlock = true, PointCost = 2, RequiredLevel = 2 },
            new() { SkillId = "s_lock", Name = "連撃", IsLearned = false, CanUnlock = false, PointCost = 1, RequiredLevel = 5 },
        };
        var loadout = new[] { "s_ready", "", "s_cd", "", "", "" };

        List<FrostCharacterSkillRowState> rows = FrostCharacterViewModel.BuildSkills(
            skills,
            loadout,
            s => s.SkillId == "s_cd" ? 2.5f : 0f,
            slot => (slot + 1).ToString());

        Assert.AreEqual(4, rows.Count);
        Assert.AreEqual("使用可", rows[0].StateText);
        Assert.AreEqual(FrostSkillRowKind.Ready, rows[0].Kind);
        Assert.AreEqual("[1]", rows[0].AssignedSlotLabel);

        Assert.AreEqual("CD 2.5秒", rows[1].StateText);
        Assert.AreEqual(FrostSkillRowKind.Cooldown, rows[1].Kind);
        Assert.AreEqual("[3]", rows[1].AssignedSlotLabel);

        Assert.AreEqual("2pt で取得", rows[2].StateText);
        Assert.AreEqual(FrostSkillRowKind.Unlockable, rows[2].Kind);

        Assert.AreEqual("Lv5 で解放", rows[3].StateText);
        Assert.AreEqual(FrostSkillRowKind.Locked, rows[3].Kind);
    }

    [Test]
    public void ItemIcons_ResolvesKnownKeysAndFallbacks()
    {
        Assert.AreEqual("sword", FrostItemIcons.ResolveIconKey("iron_sword"));
        Assert.AreEqual("potionRed", FrostItemIcons.ResolveIconKey("heal_potion"));
        Assert.AreEqual("potionBlue", FrostItemIcons.ResolveIconKey("mana_ether"));
        Assert.AreEqual("helm", FrostItemIcons.ResolveIconKey("unknown_hat_item", ClientItemCategory.Equipment, ClientEquipmentSlot.Head));
        Assert.AreEqual("cloakNew", FrostItemIcons.ResolveIconKey("unknown_body_item", ClientItemCategory.Equipment, ClientEquipmentSlot.Body));
    }

    [Test]
    public void AvatarRig_SwitchesCameraModesAndUpdatesYaw()
    {
        var rig = new FrostAvatarRig();
        try
        {
            Assert.Less(FrostAvatarRig.BaseFieldOfViewForMode(FrostAvatarCameraMode.CloseUp),
                FrostAvatarRig.BaseFieldOfViewForMode(FrostAvatarCameraMode.FullBody));
            Assert.Less(FrostAvatarRig.BaseFieldOfViewForMode(FrostAvatarCameraMode.FullBody),
                FrostAvatarRig.BaseFieldOfViewForMode(FrostAvatarCameraMode.PullBack));

            rig.SetCameraMode(FrostAvatarCameraMode.CloseUp);
            Assert.AreEqual(FrostAvatarCameraMode.CloseUp, rig.CameraMode);

            rig.Rotate(100f);
            Assert.Greater(rig.YawDegrees, 0f);

            rig.SetCameraMode(FrostAvatarCameraMode.Hidden);
            rig.Refresh(force: true);
            Assert.IsNull(rig.Texture);
        }
        finally
        {
            rig.Release();
        }
    }

    [Test]
    public void MenuShell_OpensClosesSwitchesTabsAndPushesToStack()
    {
        var host = new GameObject("MenuHost");
        _created.Add(host);
        host.AddComponent<ClientStatusSystem>();
        host.AddComponent<ClientSkillSystem>();
        host.AddComponent<ClientInventorySystem>();
        host.AddComponent<FrostCharacterPage>();
        FrostMenuShellPresenter shell = host.AddComponent<FrostMenuShellPresenter>();

        shell.EnsureBuilt();
        Assert.AreEqual(FrostText.MenuTabTitles.Length, shell.Pages.Count);
        Assert.IsFalse(shell.IsOpen);

        shell.Open();
        Assert.IsTrue(shell.IsOpen);
        Assert.AreEqual(0, shell.SelectedTabIndex);
        Assert.IsTrue(HudInputGate.IsModalOpen);
        Assert.AreEqual(FrostMenuShellPresenter.ScreenName, FrostUiRoot.Instance.Stack.TopName);

        Assert.IsTrue(shell.TryOpenPage("クエスト"));
        Assert.AreEqual(2, shell.SelectedTabIndex);
        Assert.AreEqual(FrostAvatarCameraMode.PullBack, shell.AvatarView.Rig.CameraMode);

        Assert.IsTrue(shell.TryOpenPage("character"));
        Assert.AreEqual(0, shell.SelectedTabIndex);
        Assert.AreEqual(FrostAvatarCameraMode.FullBody, shell.AvatarView.Rig.CameraMode);

        shell.Close();
        Assert.IsFalse(shell.IsOpen);
        Assert.IsFalse(HudInputGate.IsModalOpen);
        Assert.AreEqual(0, FrostUiRoot.Instance.Stack.Count);
    }

    [Test]
    public void CharacterPage_BuildsStatsEquipTilesLoadoutOrbsAndClassButtons()
    {
        var host = new GameObject("CharPageHost");
        _created.Add(host);
        host.AddComponent<ClientStatusSystem>();
        host.AddComponent<ClientSkillSystem>();
        host.AddComponent<ClientInventorySystem>();
        FrostCharacterPage page = host.AddComponent<FrostCharacterPage>();
        FrostMenuShellPresenter shell = host.AddComponent<FrostMenuShellPresenter>();

        shell.Open(0);

        VisualElement root = shell.RootElement;
        Assert.IsNotNull(root.Q<Label>("class-title"));
        Assert.AreEqual("冒険者", root.Q<Label>("class-title").text);
        Assert.AreEqual("Lv 1", root.Q<Label>("level").text);
        Assert.AreEqual("100", root.Q<Label>("stat-hp").text);
        Assert.AreEqual("50", root.Q<Label>("stat-mp").text);
        Assert.AreEqual("10", root.Q<Label>("stat-atk").text);
        Assert.AreEqual("0", root.Q<Label>("stat-def").text);

        // 左オーバーレイの 3 装備タイル
        Assert.IsNotNull(root.Q<FrostItemTile>("equip-tile-Weapon"));
        Assert.IsNotNull(root.Q<FrostItemTile>("equip-tile-Head"));
        Assert.IsNotNull(root.Q<FrostItemTile>("equip-tile-Body"));

        // 職切替 3 ボタンとスキル枠 6 個
        Assert.AreEqual(3, root.Q<VisualElement>("class-selector").childCount);
        Assert.AreEqual(6, root.Q<VisualElement>("loadout-row").childCount);
        Assert.AreEqual(FrostText.CharacterKeyHint, root.Q<Label>("key-hint").text);
    }
}
