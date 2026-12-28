using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

[TestFixture]
public sealed class FrostUiFoundationTests
{
    private Focusable _focused;

    [SetUp]
    public void SetUp()
    {
        HudInputGate.ResetForTests();
        _focused = null;
    }

    [TearDown]
    public void TearDown()
    {
        HudInputGate.ResetForTests();
    }

    private ScreenStack NewStack() => new ScreenStack(() => _focused, element => _focused = element);

    // ---- インストーラー ----

    [Test]
    public void Installer_InstallsFrostRootAndPresenters()
    {
        var host = new GameObject("Frost installer test");
        try
        {
            Client client = host.AddComponent<Client>();
            ClientRuntimeFeatureInstaller.Install(client);

            Assert.That(host.GetComponent<FrostUiRoot>(), Is.Not.Null);
            Assert.That(host.GetComponent<FrostMenuShellPresenter>(), Is.Not.Null);
            Assert.That(host.GetComponent<FrostChatHudPresenter>(), Is.Not.Null);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(host);
        }
    }

    // ---- ScreenStack ----

    [Test]
    public void ScreenStack_OnlyTopReceivesInput()
    {
        ScreenStack stack = NewStack();
        var a = new VisualElement();
        var b = new VisualElement();

        stack.Push(a, "a");
        Assert.That(a.pickingMode, Is.EqualTo(PickingMode.Position));
        Assert.That(a.focusable, Is.True);

        stack.Push(b, "b");
        Assert.That(stack.Top, Is.SameAs(b));
        Assert.That(a.pickingMode, Is.EqualTo(PickingMode.Ignore));
        Assert.That(a.focusable, Is.False);
        Assert.That(a.enabledSelf, Is.False);
        Assert.That(b.pickingMode, Is.EqualTo(PickingMode.Position));
        Assert.That(b.focusable, Is.True);

        stack.Pop();
        Assert.That(stack.Top, Is.SameAs(a));
        Assert.That(a.pickingMode, Is.EqualTo(PickingMode.Position));
        Assert.That(a.focusable, Is.True);
        Assert.That(a.enabledSelf, Is.True);
    }

    [Test]
    public void ScreenStack_PopRestoresPreviouslyFocusedElement()
    {
        ScreenStack stack = NewStack();
        var a = new VisualElement();
        var aButton = new Button { focusable = true };
        a.Add(aButton);
        var b = new VisualElement();

        stack.Push(a, "a", true, aButton);
        Assert.That(_focused, Is.SameAs(aButton));
        stack.Push(b, "b");
        Assert.That(_focused, Is.SameAs(b));

        stack.Pop();

        Assert.That(_focused, Is.SameAs(aButton));
        Assert.That(stack.Count, Is.EqualTo(1));
    }

    [Test]
    public void ScreenStack_PopOnEmptyReturnsNullAndTracksModal()
    {
        ScreenStack stack = NewStack();
        Assert.That(stack.Pop(), Is.Null);

        stack.Push(new VisualElement(), "hud-panel", false);
        Assert.That(stack.AnyModal, Is.False);
        stack.Push(new VisualElement(), "menu", true);
        Assert.That(stack.AnyModal, Is.True);
        Assert.That(stack.Names, Is.EqualTo(new[] { "hud-panel", "menu" }));
    }

    // ---- セーフエリア ----

    [Test]
    public void SafeArea_PaddingScalesNormalizedInsetToPanelSize()
    {
        var screen = new Rect(0f, 0f, 2000f, 1000f);
        // 左 100px、右 200px、下 50px、上 150px 欠ける。
        var safe = new Rect(100f, 50f, 1700f, 800f);

        SafeAreaPadding p = SafeAreaInsetter.ComputePadding(screen, safe, new Vector2(1920f, 1080f));

        Assert.That(p.Left, Is.EqualTo(96f).Within(0.01f));
        Assert.That(p.Right, Is.EqualTo(192f).Within(0.01f));
        Assert.That(p.Bottom, Is.EqualTo(54f).Within(0.01f));
        Assert.That(p.Top, Is.EqualTo(162f).Within(0.01f));
    }

    [Test]
    public void SafeArea_FullScreenAndZeroSizeGiveZero()
    {
        var screen = new Rect(0f, 0f, 1920f, 1080f);
        Assert.That(SafeAreaInsetter.ComputePadding(screen, screen, new Vector2(1920f, 1080f)), Is.EqualTo(new SafeAreaPadding(0f, 0f, 0f, 0f)));
        Assert.That(SafeAreaInsetter.ComputePadding(Rect.zero, Rect.zero, new Vector2(1920f, 1080f)), Is.EqualTo(new SafeAreaPadding(0f, 0f, 0f, 0f)));
    }

    [Test]
    public void SafeAreaInsetter_ReappliesOnlyOnChange()
    {
        var target = new VisualElement();
        var screen = new Rect(0f, 0f, 1000f, 500f);
        Rect safe = new Rect(0f, 0f, 1000f, 500f);
        var insetter = new SafeAreaInsetter(target, () => (screen, safe));

        Assert.That(insetter.Tick(), Is.True);
        Assert.That(insetter.Tick(), Is.False);

        safe = new Rect(50f, 0f, 900f, 500f);
        Assert.That(insetter.Tick(), Is.True);
        Assert.That(insetter.Tick(), Is.False);
    }

    // ---- FrostBar ----

    [Test]
    public void FrostBar_RatioClampAndLowClass()
    {
        var bar = new FrostBar();

        bar.SetValue(50f, 100f);
        Assert.That(bar.Ratio, Is.EqualTo(0.5f));
        Assert.That(bar.ClassListContains(FrostBar.LowClass), Is.False);

        bar.SetValue(34f, 100f);
        Assert.That(bar.ClassListContains(FrostBar.LowClass), Is.True);

        bar.SetValue(35f, 100f);
        Assert.That(bar.ClassListContains(FrostBar.LowClass), Is.False);

        bar.SetValue(500f, 100f);
        Assert.That(bar.Ratio, Is.EqualTo(1f));

        bar.SetValue(-5f, 100f);
        Assert.That(bar.Ratio, Is.EqualTo(0f));
        Assert.That(bar.ClassListContains(FrostBar.LowClass), Is.True);

        bar.SetValue(10f, 0f);
        Assert.That(bar.Ratio, Is.EqualTo(0f));
    }

    [Test]
    public void FrostBar_FillWidthIsPercentOfRatio()
    {
        var bar = new FrostBar();
        bar.SetValue(25f, 100f);

        VisualElement fill = bar.Q("fill");
        Assert.That(fill.style.width.value.unit, Is.EqualTo(LengthUnit.Percent));
        Assert.That(fill.style.width.value.value, Is.EqualTo(25f).Within(0.001f));
    }

    // ---- 要素の純粋関数 ----

    [Test]
    public void SkillOrb_CooldownFormatAndRatio()
    {
        Assert.That(FrostSkillOrb.FormatCooldown(3.2f), Is.EqualTo("3.2秒"));
        Assert.That(FrostSkillOrb.FormatCooldown(0f), Is.Empty);
        Assert.That(FrostSkillOrb.ComputeCooldownRatio(1f, 4f), Is.EqualTo(0.25f));
        Assert.That(FrostSkillOrb.ComputeCooldownRatio(9f, 4f), Is.EqualTo(1f));

        var orb = new FrostSkillOrb();
        Assert.That(orb.IsEmpty, Is.True);
        orb.SetSkill("斬", "1", "斬撃");
        Assert.That(orb.IsEmpty, Is.False);
        orb.SetCooldown(2f, 4f);
        Assert.That(orb.CooldownText, Is.EqualTo("2.0秒"));
        Assert.That(orb.CooldownRatio, Is.EqualTo(0.5f));
    }

    [Test]
    public void ItemTile_FallbackGlyphAndCategoryClass()
    {
        Assert.That(FrostItemTile.FirstGlyph("薬草"), Is.EqualTo("薬"));
        Assert.That(FrostItemTile.FirstGlyph(""), Is.Empty);

        var tile = new FrostItemTile();
        tile.SetItem("鉄鉱石", "no-such-icon", 3, true, FrostItemCategory.Material);
        Assert.That(tile.ClassListContains("frost-tile--material"), Is.True);
        Assert.That(tile.ClassListContains("frost-tile--empty"), Is.False);
        tile.SetItem("薬草", null, 1, false, FrostItemCategory.Consumable);
        Assert.That(tile.ClassListContains("frost-tile--material"), Is.False);
        Assert.That(tile.ClassListContains("frost-tile--consumable"), Is.True);
    }

    [Test]
    public void Tabs_CycleWrapsAndNotifies()
    {
        var tabs = new FrostTabs();
        tabs.SetTabs(new[] { "a", "b", "c" });
        int last = -1;
        tabs.SelectedChanged += i => last = i;

        tabs.Cycle(-1);
        Assert.That(tabs.SelectedIndex, Is.EqualTo(2));
        Assert.That(last, Is.EqualTo(2));
        tabs.Cycle(1);
        Assert.That(tabs.SelectedIndex, Is.EqualTo(0));
        Assert.That(FrostTabs.Wrap(0, -1, 3), Is.EqualTo(2));
    }

    [Test]
    public void ItemIcons_KnownKeyResolvesAndUnknownFallsBack()
    {
        Assert.That(FrostItemIcons.GetResourcePath("herb"), Is.EqualTo("FrostUI/Icons/herb"));
        Assert.That(FrostItemIcons.TryGetIcon("herb", out Texture2D tex), Is.True);
        Assert.That(tex, Is.Not.Null);
        Assert.That(FrostItemIcons.TryGetIcon("unknown", out _), Is.False);
        Assert.That(FrostItemIcons.TryGetIcon(null, out _), Is.False);
    }

    [Test]
    public void ItemIcons_SlimeJellyLoadsDedicatedTexture()
    {
        string iconKey = FrostItemIcons.ResolveIconKey("slime_jelly", ClientItemCategory.Material);
        Assert.That(FrostItemIcons.GetResourcePath(iconKey), Is.EqualTo("FrostUI/Icons/slime_jelly"));
        Assert.That(FrostItemIcons.TryGetIcon(iconKey, out Texture2D texture), Is.True);
        Assert.That(texture.name, Is.EqualTo("slime_jelly"));
    }

    // ---- FrostInputGate ----

    [Test]
    public void InputGate_ModalAndPointerFollowStackAndRestoreOnPop()
    {
        ScreenStack stack = NewStack();
        using var gate = new FrostInputGate(stack);

        stack.Push(new VisualElement(), "menu");
        Assert.That(HudInputGate.IsModalOpen, Is.True);
        Assert.That(HudInputGate.WantsPointer, Is.True);

        stack.Pop();
        Assert.That(HudInputGate.IsModalOpen, Is.False);
        Assert.That(HudInputGate.WantsPointer, Is.False);
    }

    [Test]
    public void InputGate_ComposingTextAndPreExistingModalAreRestored()
    {
        HudInputGate.IsModalOpen = true;
        ScreenStack stack = NewStack();
        var gate = new FrostInputGate(stack);
        stack.Push(new VisualElement(), "dialog");
        gate.SetComposingText(true);
        Assert.That(HudInputGate.IsComposingText, Is.True);

        stack.Pop();
        gate.Dispose();

        Assert.That(HudInputGate.IsModalOpen, Is.True, "Frost 以前から立っていた値は戻す");
        Assert.That(HudInputGate.IsComposingText, Is.False);
    }

    [Test]
    public void InputGate_DisposeWithOpenScreensReleasesEverything()
    {
        ScreenStack stack = NewStack();
        var gate = new FrostInputGate(stack);
        stack.Push(new VisualElement(), "a");
        stack.Push(new VisualElement(), "b");
        gate.SetComposingText(true);

        gate.Dispose();

        Assert.That(HudInputGate.IsModalOpen, Is.False);
        Assert.That(HudInputGate.IsComposingText, Is.False);
        Assert.That(HudInputGate.WantsPointer, Is.False);

        // Dispose 後のスタック操作は影響しない。
        stack.Pop();
        Assert.That(HudInputGate.WantsPointer, Is.False);
    }
}
