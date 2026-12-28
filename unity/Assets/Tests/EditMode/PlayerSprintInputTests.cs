using NUnit.Framework;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

/// <summary>
/// Sprint アクションは Press(behavior=2) により押下・解放の両方が OnSprint へ届く。
/// 押し続け方式の再押下と切替方式の反転が、その前提で正しく動くことを検証する。
/// </summary>
public sealed class PlayerSprintInputTests
{
    private Keyboard _keyboard;
    private InputAction _action;

    [TearDown]
    public void TearDown()
    {
        if (_action != null)
        {
            _action.Disable();
            _action.Dispose();
            _action = null;
        }

        if (_keyboard != null)
        {
            InputSystem.RemoveDevice(_keyboard);
            _keyboard = null;
        }
    }

    [Test]
    public void ResolveSprintState_Hold_FollowsPressAndRelease()
    {
        bool toggled = false;
        Assert.That(PlayerController.ResolveSprintState(false, true, toggled, out toggled), Is.True);
        Assert.That(PlayerController.ResolveSprintState(false, false, toggled, out toggled), Is.False);
        Assert.That(PlayerController.ResolveSprintState(false, true, toggled, out toggled), Is.True);
        Assert.That(PlayerController.ResolveSprintState(false, false, toggled, out toggled), Is.False);
        Assert.That(toggled, Is.False);
    }

    [Test]
    public void ResolveSprintState_Toggle_FlipsOnPressOnly()
    {
        bool toggled = false;
        Assert.That(PlayerController.ResolveSprintState(true, true, toggled, out toggled), Is.True);
        Assert.That(PlayerController.ResolveSprintState(true, false, toggled, out toggled), Is.True, "解放では状態を変えない");
        Assert.That(PlayerController.ResolveSprintState(true, true, toggled, out toggled), Is.False);
        Assert.That(PlayerController.ResolveSprintState(true, false, toggled, out toggled), Is.False);
        Assert.That(PlayerController.ResolveSprintState(true, true, toggled, out toggled), Is.True);
    }

    [Test]
    public void ResolveSprintAfterSettingsApply_Hold_KeepsHeldSprint()
    {
        // ClientSettingsService は毎秒 ApplyControlSettings を呼ぶ。押し続け方式で押下中のダッシュを解除してはならない。
        bool toggled = false;
        bool sprinting = true;
        for (int i = 0; i < 5; i++)
            sprinting = PlayerController.ResolveSprintAfterSettingsApply(false, sprinting, toggled, out toggled);
        Assert.That(sprinting, Is.True);
        Assert.That(toggled, Is.False);
    }

    [Test]
    public void ResolveSprintAfterSettingsApply_ClearsToggleLatchOnlyWhenToggleDisabled()
    {
        bool sprinting = PlayerController.ResolveSprintAfterSettingsApply(true, true, true, out bool toggled);
        Assert.That(sprinting, Is.True, "切替方式が有効なら保持を続ける");
        Assert.That(toggled, Is.True);

        sprinting = PlayerController.ResolveSprintAfterSettingsApply(false, true, true, out toggled);
        Assert.That(sprinting, Is.False, "切替方式を無効にしたら保持中のダッシュを解除する");
        Assert.That(toggled, Is.False);
    }

    [Test]
    public void ResolvePolledSprintState_HoldFollowsAction_ToggleKeepsState()
    {
        Assert.That(PlayerController.ResolvePolledSprintState(false, true, false), Is.True);
        Assert.That(PlayerController.ResolvePolledSprintState(false, false, true), Is.False);
        Assert.That(PlayerController.ResolvePolledSprintState(true, false, true), Is.True);
        Assert.That(PlayerController.ResolvePolledSprintState(true, true, false), Is.False);
    }

    [Test]
    public void NeedsKeyboardBindingOverride_SkipsWhenEffectivePathAlreadyMatches()
    {
        Assert.That(ClientSettingsService.NeedsKeyboardBindingOverride("<Keyboard>/leftShift", null, "<Keyboard>/LeftShift"), Is.False, "既定パスと大文字小文字だけ違う場合は再解決しない");
        Assert.That(ClientSettingsService.NeedsKeyboardBindingOverride("<Keyboard>/leftShift", "<Keyboard>/LeftShift", "<Keyboard>/LeftShift"), Is.False, "毎秒の再適用で同じ上書きを繰り返さない");
        Assert.That(ClientSettingsService.NeedsKeyboardBindingOverride("<Keyboard>/leftShift", "<Keyboard>/LeftShift", "<Keyboard>/LeftCtrl"), Is.True);
        Assert.That(ClientSettingsService.NeedsKeyboardBindingOverride("<Keyboard>/leftShift", null, "<Keyboard>/LeftCtrl"), Is.True);
    }

    [Test]
    public void IsAnyBoundControlPressed_SurvivesBindingReResolveWhileHeld()
    {
        _keyboard = InputSystem.AddDevice<Keyboard>();
        _action = new InputAction("Sprint", InputActionType.Button, "<Keyboard>/leftShift", "Press(behavior=2)");
        _action.Enable();

        InputSystem.QueueStateEvent(_keyboard, new KeyboardState(Key.LeftShift));
        InputSystem.Update();
        Assert.That(PlayerController.IsAnyBoundControlPressed(_action), Is.True);

        // 設定サービスの毎秒の上書きと同じ完全再解決。押したままでもアクションの押下状態は失われうる。
        _action.ApplyBindingOverride(0, "<Keyboard>/LeftShift");
        InputSystem.Update();
        Assert.That(_action.IsPressed(), Is.False, "前提: 完全再解決でアクションの押下状態は押したまま失われる（Input System 1.20）");
        Assert.That(PlayerController.IsAnyBoundControlPressed(_action), Is.True, "押下中は再解決後もダッシュを維持する");

        InputSystem.QueueStateEvent(_keyboard, new KeyboardState());
        InputSystem.Update();
        Assert.That(PlayerController.IsAnyBoundControlPressed(_action), Is.False);
    }

    [Test]
    public void IsAnyBoundControlPressed_IgnoresOtherDevicesAndNull()
    {
        Assert.That(PlayerController.IsAnyBoundControlPressed(null), Is.False);
        _keyboard = InputSystem.AddDevice<Keyboard>();
        _action = new InputAction("Sprint", InputActionType.Button, "<Keyboard>/leftShift");
        _action.Enable();
        InputSystem.QueueStateEvent(_keyboard, new KeyboardState(Key.Space));
        InputSystem.Update();
        Assert.That(PlayerController.IsAnyBoundControlPressed(_action), Is.False);
    }
}
