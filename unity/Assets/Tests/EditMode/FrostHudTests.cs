using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

[TestFixture]
public sealed class FrostHudTests
{
    // ---- ステータス ----

    [Test]
    public void StatusBuild_FormatsTextAndRatios()
    {
        FrostStatusHudState state = FrostStatusHudViewModel.Build(24, 1440, 2000, 270, 600, 63, 100);

        Assert.That(state.LevelText, Is.EqualTo("Lv 24"));
        Assert.That(state.HpText, Is.EqualTo("1,440 / 2,000"));
        Assert.That(state.MpText, Is.EqualTo("270 / 600"));
        Assert.That(state.ExpText, Is.EqualTo("次のLvまで 63%"));
        Assert.That(state.HpRatio, Is.EqualTo(0.72f).Within(0.0001f));
        Assert.That(state.MpRatio, Is.EqualTo(0.45f).Within(0.0001f));
        Assert.That(state.HpLow, Is.False);
    }

    [TestCase(1000, 2000, false)]
    [TestCase(700, 2000, false)]
    [TestCase(699, 2000, true)]
    [TestCase(0, 100, true)]
    [TestCase(35, 100, false)]
    [TestCase(34, 100, true)]
    public void StatusBuild_HpLowBelowThirtyFivePercent(int hp, int max, bool low)
        => Assert.That(FrostStatusHudViewModel.Build(1, hp, max, 0, 0, 0, 1).HpLow, Is.EqualTo(low));

    [Test]
    public void StatusBuild_ClampsAndHandlesZeroMax()
    {
        Assert.That(FrostStatusHudViewModel.Ratio(5, 0), Is.EqualTo(0f));
        Assert.That(FrostStatusHudViewModel.Ratio(500, 100), Is.EqualTo(1f));
        Assert.That(FrostStatusHudViewModel.Ratio(-5, 100), Is.EqualTo(0f));
        Assert.That(FrostStatusHudViewModel.Build(1, 10, 0, 0, 0, 0, 0).HpRatio, Is.EqualTo(0f));
    }

    [Test]
    public void StatusState_EqualityDetectsChange()
    {
        FrostStatusHudState a = FrostStatusHudViewModel.Build(1, 10, 20, 5, 5, 1, 10);
        FrostStatusHudState same = FrostStatusHudViewModel.Build(1, 10, 20, 5, 5, 1, 10);
        FrostStatusHudState changed = FrostStatusHudViewModel.Build(1, 9, 20, 5, 5, 1, 10);

        Assert.That(a.Equals(same), Is.True);
        Assert.That(a.Equals(changed), Is.False);
    }

    // ---- スキルバー ----

    [TestCase("Digit1", "1")]
    [TestCase("Digit6", "6")]
    [TestCase("Q", "Q")]
    [TestCase("None", "")]
    [TestCase(null, "")]
    public void FormatKeyLabel_StripsDigitPrefix(string key, string expected)
        => Assert.That(FrostSkillBarViewModel.FormatKeyLabel(key), Is.EqualTo(expected));

    [TestCase(3.2f, "3.2秒")]
    [TestCase(0.04f, "0.0秒")]
    [TestCase(0f, "")]
    [TestCase(-1f, "")]
    public void FormatCooldown_ShowsSecondsOnlyWhileRunning(float remaining, string expected)
        => Assert.That(FrostSkillBarViewModel.FormatCooldown(remaining), Is.EqualTo(expected));

    [Test]
    public void BuildSlot_EmptyAndFilled()
    {
        FrostSkillSlotState empty = FrostSkillBarViewModel.BuildSlot(null, null, 0f, "3");
        Assert.That(empty.IsEmpty, Is.True);
        Assert.That(empty.Glyph, Is.EqualTo(FrostText.SkillSlotEmpty));
        Assert.That(empty.KeyLabel, Is.EqualTo("3"));

        FrostSkillSlotState filled = FrostSkillBarViewModel.BuildSlot("skill.strike", "強撃", 4f, "1");
        Assert.That(filled.IsEmpty, Is.False);
        Assert.That(filled.Glyph, Is.EqualTo("強"));
        Assert.That(filled.Name, Is.EqualTo("強撃"));
        Assert.That(filled.CooldownTotal, Is.EqualTo(4f));

        FrostSkillSlotState noName = FrostSkillBarViewModel.BuildSlot("slash", "", 0f, "2");
        Assert.That(noName.Name, Is.EqualTo("slash"));
        Assert.That(noName.Glyph, Is.EqualTo("s"));
    }

    [Test]
    public void SkillSlotCount_MatchesLoadout()
        => Assert.That(FrostSkillBarViewModel.SlotCount, Is.EqualTo(ClientSkillSystem.LoadoutSlotCount));

    [Test]
    public void SkillOrb_CooldownIntegration()
    {
        var orb = new FrostSkillOrb();
        orb.SetSkill("強", "1", "強撃");
        orb.SetCooldown(3.2f, 8f);

        Assert.That(orb.CooldownText, Is.EqualTo("3.2秒"));
        Assert.That(orb.CooldownRatio, Is.EqualTo(0.4f).Within(0.0001f));
        orb.SetCooldown(0f, 8f);
        Assert.That(orb.CooldownText, Is.Empty);
    }

    // ---- パーティ ----

    [Test]
    public void PartyMember_ShowsClassLeaderAndGauges()
    {
        FrostPartyMemberState leader = FrostPartyHudViewModel.BuildMember("miota_24", ClientCharacterClass.Warrior, true, true, 1440, 2000, 270, 600);
        Assert.That(leader.Name, Is.EqualTo("miota_24"));
        Assert.That(leader.Detail, Is.EqualTo("戦士　リーダー"));
        Assert.That(leader.HpText, Is.EqualTo("HP 1440/2000"));
        Assert.That(leader.MpText, Is.EqualTo("MP 270/600"));
        Assert.That(leader.HpLow, Is.False);

        FrostPartyMemberState low = FrostPartyHudViewModel.BuildMember("sora", ClientCharacterClass.Ranger, false, true, 420, 1500, 0, 0);
        Assert.That(low.Detail, Is.EqualTo("狩人"));
        Assert.That(low.HpLow, Is.True);
        Assert.That(low.MpText, Is.EqualTo("MP --"));
    }

    [Test]
    public void PartyMember_UnknownHealthIsNotLow()
    {
        FrostPartyMemberState unknown = FrostPartyHudViewModel.BuildMember("x", ClientCharacterClass.Adventurer, false, false, 0, 0, 0, 0);

        Assert.That(unknown.HpLow, Is.False);
        Assert.That(unknown.HpText, Is.EqualTo("HP --"));
        Assert.That(unknown.Online, Is.False);
    }

    [TestCase(true, 0, false, false)]
    [TestCase(true, 2, false, true)]
    [TestCase(true, 0, true, true)]
    [TestCase(false, 3, true, false)]
    public void PartyShouldShow(bool visible, int members, bool invite, bool expected)
        => Assert.That(FrostPartyHudViewModel.ShouldShow(visible, members, invite), Is.EqualTo(expected));

    [Test]
    public void PartyInviteText()
        => Assert.That(FrostPartyHudViewModel.InviteText("kaede_7"), Is.EqualTo("kaede_7 からパーティ招待"));

    // ---- レイアウトとインストーラー ----

    [Test]
    public void HudLayouts_LoadWithNamedElements()
    {
        Assert.That(FrostHudView.Load("FrostUI/Hud/FrostStatusHud", "status").Q<Label>("hp-text"), Is.Not.Null);
        Assert.That(FrostHudView.Load("FrostUI/Hud/FrostSkillBar", "skill-bar"), Is.Not.Null);
        VisualElement party = FrostHudView.Load("FrostUI/Hud/FrostParty", "party");
        Assert.That(party.Q("members"), Is.Not.Null);
        Assert.That(party.Q("invite"), Is.Not.Null);
    }

    [Test]
    public void Installer_InstallsFrostHudPresenters()
    {
        var host = new GameObject("Frost HUD installer test");
        try
        {
            Client client = host.AddComponent<Client>();
            ClientRuntimeFeatureInstaller.Install(client);

            Assert.That(host.GetComponent<FrostStatusHudPresenter>(), Is.Not.Null);
            Assert.That(host.GetComponent<FrostSkillBarHudPresenter>(), Is.Not.Null);
            Assert.That(host.GetComponent<FrostPartyHudPresenter>(), Is.Not.Null);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }
}
