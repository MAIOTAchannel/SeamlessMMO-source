using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

/// <summary>
/// F10（モバイル操作オーバーレイ・セーフエリア・デバッグ表示の Frost 移行）の EditMode テスト。
/// </summary>
[TestFixture]
public class FrostMobileAndDebugTests
{
    [TearDown]
    public void TearDown()
    {
        FrostInputScope.ResetForTests();
        HudInputGate.ResetForTests();

        if (FrostMobileInputOverlay.Instance != null)
            Object.DestroyImmediate(FrostMobileInputOverlay.Instance.gameObject);
        if (FrostUiRoot.Instance != null)
            Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
    }

    [Test]
    public void MobileStickMath_ClampsRadiusAndInvertsYForGamepad()
    {
        var (stickUp, knobUp) = FrostMobileStickMath.ComputeStick(new Vector2(0f, -70f), 70f);
        Assert.That(stickUp.x, Is.EqualTo(0f).Within(0.001f));
        Assert.That(stickUp.y, Is.EqualTo(1f).Within(0.001f));
        Assert.That(knobUp, Is.EqualTo(new Vector2(0f, -70f)));

        var (stickClamped, knobClamped) = FrostMobileStickMath.ComputeStick(new Vector2(200f, 0f), 70f);
        Assert.That(stickClamped.x, Is.EqualTo(1f).Within(0.001f));
        Assert.That(stickClamped.y, Is.EqualTo(0f).Within(0.001f));
        Assert.That(knobClamped.magnitude, Is.EqualTo(70f).Within(0.001f));

        var (zeroStick, zeroKnob) = FrostMobileStickMath.ComputeStick(new Vector2(10f, 10f), 0f);
        Assert.That(zeroStick, Is.EqualTo(Vector2.zero));
        Assert.That(zeroKnob, Is.EqualTo(Vector2.zero));
    }

    [Test]
    public void MobileOverlay_AttachesToHudLayerAndRespondsToVisibilityAndInputs()
    {
        FrostMobileInputOverlay overlay = FrostMobileInputOverlay.EnsureInstance();
        Assert.That(overlay.RootElement, Is.Not.Null);
        Assert.That(overlay.RootElement.parent, Is.EqualTo(FrostUiRoot.Instance.GetLayer(FrostUiRoot.Layer.Hud)));
        Assert.That(overlay.RootElement.Q<VisualElement>("left-stick"), Is.Not.Null);
        Assert.That(overlay.RootElement.Q<VisualElement>("right-stick"), Is.Not.Null);
        Assert.That(overlay.RootElement.Q<VisualElement>("btn-jump"), Is.Not.Null);
        Assert.That(overlay.RootElement.Q<VisualElement>("btn-sprint"), Is.Not.Null);
        Assert.That(overlay.RootElement.Q<VisualElement>("btn-attack"), Is.Not.Null);
        Assert.That(overlay.RootElement.Q<VisualElement>("btn-dodge"), Is.Not.Null);

        overlay.SetStickInput(isLeft: true, new Vector2(35f, -70f));
        overlay.SetButtonPressed(GamepadButton.West, true);
        Assert.That(overlay.CurrentState.leftStick.x, Is.GreaterThan(0f));
        Assert.That(overlay.CurrentState.leftStick.y, Is.GreaterThan(0f));
        Assert.That((overlay.CurrentState.buttons & (1u << (int)GamepadButton.West)) != 0, Is.True);

        MobileInputOverlay.SetVisible(false);
        Assert.That(overlay.IsVisible, Is.False);
        Assert.That(overlay.CurrentState.leftStick, Is.EqualTo(Vector2.zero));
        Assert.That(overlay.CurrentState.buttons, Is.EqualTo(0u));

        MobileInputOverlay.SetVisible(true);
        Assert.That(overlay.IsVisible, Is.True);
    }

    [Test]
    public void SafeAreaInsetter_ComputesNotchPaddingForMobileResolutions()
    {
        // 横向きモバイル (2340x1080, 左右ノッチ 117px, 下インジケータ 54px)
        var landscapeScreen = new Rect(0f, 0f, 2340f, 1080f);
        var landscapeSafe = new Rect(117f, 54f, 2106f, 1026f);
        SafeAreaPadding landscapePad = SafeAreaInsetter.ComputePadding(landscapeScreen, landscapeSafe, new Vector2(1920f, 1080f));
        Assert.That(landscapePad.Left, Is.EqualTo(96f).Within(0.5f));
        Assert.That(landscapePad.Right, Is.EqualTo(96f).Within(0.5f));
        Assert.That(landscapePad.Bottom, Is.EqualTo(54f).Within(0.5f));
        Assert.That(landscapePad.Top, Is.EqualTo(0f).Within(0.5f));

        // 縦向きモバイル (1080x2340, 上ノッチ 117px, 下インジケータ 78px)
        var portraitScreen = new Rect(0f, 0f, 1080f, 2340f);
        var portraitSafe = new Rect(0f, 78f, 1080f, 2145f);
        SafeAreaPadding portraitPad = SafeAreaInsetter.ComputePadding(portraitScreen, portraitSafe, new Vector2(1080f, 2340f));
        Assert.That(portraitPad.Top, Is.EqualTo(117f).Within(0.5f));
        Assert.That(portraitPad.Bottom, Is.EqualTo(78f).Within(0.5f));
        Assert.That(portraitPad.Left, Is.EqualTo(0f).Within(0.5f));
        Assert.That(portraitPad.Right, Is.EqualTo(0f).Within(0.5f));
    }

    [Test]
    public void FrostInputScope_PreservesPriorComposingOwnerAndReleasesOnDispose()
    {
        HudInputGate.IsComposingText = true;
        HudInputGate.IsModalOpen = false;

        using (var scope = new FrostInputScope("debug-client"))
        {
            scope.SetModalOpen(true);
            scope.SetComposingText(true);
            scope.SetPointerRequired(true);

            Assert.That(HudInputGate.IsModalOpen, Is.True);
            Assert.That(HudInputGate.IsComposingText, Is.True);
            Assert.That(HudInputGate.WantsPointer, Is.True);

            scope.SetModalOpen(false);
            scope.SetComposingText(false);
            scope.SetPointerRequired(false);

            Assert.That(HudInputGate.IsModalOpen, Is.False);
            Assert.That(HudInputGate.IsComposingText, Is.True, "外部所有者の入力中フラグを潰してはならない。");
            Assert.That(HudInputGate.WantsPointer, Is.False);
        }
    }

    [Test]
    public void ClientDebugResources_LoadAndDiagnosticsTextWorksWithoutLegacyHud()
    {
        StyleSheet sheet = Resources.Load<StyleSheet>("FrostUI/Debug/FrostClientDebug");
        Assert.That(sheet, Is.Not.Null);
        Assert.That(FrostDiagnosticsHudPresenter.BuildDiagnosticsText(null), Is.EqualTo(FrostText.DiagnosticsUninitialized));
    }
}
