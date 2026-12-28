using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// F9（設定・UI配置編集・確認ダイアログ）の振る舞いを固定する EditMode テスト。
/// </summary>
[TestFixture]
public class FrostSettingsAndLayoutTests
{
    private readonly List<Object> _created = new();

    [TearDown]
    public void TearDown()
    {
        FrostHudLayoutManager.ResetForTests();
        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i] != null)
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        if (FrostUiRoot.Instance != null)
            Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
    }

    private GameObject MakeHost(string name)
    {
        var go = new GameObject(name);
        _created.Add(go);
        return go;
    }

    [Test]
    public void HudLayoutManager_LockLifecycleMatchesSpec()
    {
        Assert.That(FrostHudLayoutManager.IsEditing, Is.False);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);

        var el = new VisualElement { name = "status" };
        FrostHudLayoutManager.Register(el, "StatusOverlay", "ステータス");

        FrostHudLayoutManager.BeginEdit(locked: true);
        Assert.That(FrostHudLayoutManager.IsEditing, Is.True);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);
        Assert.That(FrostHudLayoutManager.TryNudge("StatusOverlay", new Vector2(32f, 0f)), Is.False);
        Assert.That(FrostHudLayoutManager.IsDirty, Is.False);
        FrostHudLayoutManager.CancelEdit();
        Assert.That(FrostHudLayoutManager.IsEditing, Is.False);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);

        FrostHudLayoutManager.BeginEdit(locked: false);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.False);
        Assert.That(FrostHudLayoutManager.TryNudge("StatusOverlay", new Vector2(40f, -20f)), Is.True);
        Assert.That(FrostHudLayoutManager.IsDirty, Is.True);
        Assert.That(FrostHudLayoutManager.GetOffset("StatusOverlay"), Is.EqualTo(new Vector2(40f, -20f)));

        FrostHudLayoutManager.CancelEdit();
        Assert.That(FrostHudLayoutManager.IsEditing, Is.False);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);
        Assert.That(FrostHudLayoutManager.IsDirty, Is.False);
        Assert.That(FrostHudLayoutManager.GetOffset("StatusOverlay"), Is.EqualTo(Vector2.zero));
    }

    [Test]
    public void ConfirmDialog_PushesOverlayAndInvokesCallbacks()
    {
        GameObject host = MakeHost("ConfirmHost");
        FrostConfirmDialog dialog = host.AddComponent<FrostConfirmDialog>();

        bool confirmed = false;
        bool cancelled = false;
        dialog.Show("確認", "続行しますか？", "はい", "いいえ", () => confirmed = true, () => cancelled = true);

        Assert.That(dialog.IsOpen, Is.True);
        Assert.That(FrostUiRoot.Instance.Stack.Top, Is.EqualTo(dialog.RootElement));

        dialog.ConfirmPrimary();
        Assert.That(dialog.IsOpen, Is.False);
        Assert.That(confirmed, Is.True);
        Assert.That(cancelled, Is.False);

        dialog.Show("確認", "続行しますか？", "はい", "いいえ", () => confirmed = false, () => cancelled = true);
        dialog.Cancel();
        Assert.That(dialog.IsOpen, Is.False);
        Assert.That(cancelled, Is.True);
        Assert.That(confirmed, Is.True);
    }

    [Test]
    public void SettingsPage_PreviewsChangesAndRollsBackOrCommits()
    {
        GameObject host = MakeHost("SettingsHost");
        ClientSettingsService service = host.AddComponent<ClientSettingsService>();
        service.EnsureLoaded();
        FrostSettingsPage page = host.AddComponent<FrostSettingsPage>();
        FrostMenuShellPresenter shell = host.AddComponent<FrostMenuShellPresenter>();

        Assert.That(shell.TryOpenPage("settings"), Is.True);
        Assert.That(page.HasUnsavedChanges, Is.False);

        float originalVolume = service.GetSettingValue(ClientSettingId.MasterVolume);
        page.SelectCategory(ClientSettingCategory.Audio);
        Assert.That(page.ChangeSelected(-1), Is.True);
        Assert.That(page.HasUnsavedChanges, Is.True);

        page.DiscardUnsavedChanges();
        Assert.That(page.HasUnsavedChanges, Is.False);
        Assert.That(service.GetSettingValue(ClientSettingId.MasterVolume), Is.EqualTo(originalVolume).Within(0.001f));
    }

    [Test]
    public void MenuShell_PromptsConfirmDialogOnUnsavedSettingsAndHandlesSaveOrDiscard()
    {
        GameObject host = MakeHost("MenuConfirmHost");
        ClientSettingsService service = host.AddComponent<ClientSettingsService>();
        service.EnsureLoaded();
        FrostSettingsPage settingsPage = host.AddComponent<FrostSettingsPage>();
        FrostConfirmDialog dialog = host.AddComponent<FrostConfirmDialog>();
        FrostMenuShellPresenter shell = host.AddComponent<FrostMenuShellPresenter>();

        Assert.That(shell.TryOpenPage("settings"), Is.True);
        int settingsIndex = shell.SelectedTabIndex;

        float originalVolume = service.GetSettingValue(ClientSettingId.MasterVolume);
        settingsPage.SelectCategory(ClientSettingCategory.Audio);
        settingsPage.ChangeSelected(-1);
        Assert.That(settingsPage.HasUnsavedChanges, Is.True);

        // タブ切替を要求すると確認ダイアログが開き、即座には切り替わらない。
        shell.RequestSelectTab(0);
        Assert.That(dialog.IsOpen, Is.True);
        Assert.That(shell.SelectedTabIndex, Is.EqualTo(settingsIndex));

        // キャンセルすると設定タブに留まる。
        dialog.Cancel();
        Assert.That(dialog.IsOpen, Is.False);
        Assert.That(shell.SelectedTabIndex, Is.EqualTo(settingsIndex));
        Assert.That(settingsPage.HasUnsavedChanges, Is.True);

        // もう一度タブ切替を要求し、「破棄して続行」を選ぶと戻されて切り替わる。
        shell.RequestSelectTab(0);
        Assert.That(dialog.IsOpen, Is.True);
        dialog.ConfirmSecondary();
        Assert.That(dialog.IsOpen, Is.False);
        Assert.That(shell.SelectedTabIndex, Is.EqualTo(0));
        Assert.That(service.GetSettingValue(ClientSettingId.MasterVolume), Is.EqualTo(originalVolume).Within(0.001f));
    }

    [Test]
    public void HudLayoutEditorPage_TogglesLayoutEditingPresentationAndDirtyGuard()
    {
        GameObject host = MakeHost("LayoutPageHost");
        ClientSettingsService service = host.AddComponent<ClientSettingsService>();
        service.EnsureLoaded();
        service.Settings.SetValue(ClientSettingId.LockHudLayout, 0f);

        FrostHudLayoutEditorPage layoutPage = host.AddComponent<FrostHudLayoutEditorPage>();
        FrostConfirmDialog dialog = host.AddComponent<FrostConfirmDialog>();
        FrostMenuShellPresenter shell = host.AddComponent<FrostMenuShellPresenter>();

        var statusEl = new VisualElement { name = "status" };
        FrostHudLayoutManager.Register(statusEl, "StatusOverlay", "ステータス");

        Assert.That(shell.TryOpenPage("hud-layout"), Is.True);
        Assert.That(shell.RootElement.ClassListContains("frost-menu--layout-edit"), Is.True);
        Assert.That(FrostHudLayoutManager.IsEditing, Is.True);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.False);

        Assert.That(FrostHudLayoutManager.TryNudge("StatusOverlay", new Vector2(16f, 0f)), Is.True);
        Assert.That(layoutPage.HasUnsavedChanges, Is.True);

        shell.Close();
        Assert.That(dialog.IsOpen, Is.True);
        Assert.That(shell.IsOpen, Is.True);

        dialog.ConfirmSecondary();
        Assert.That(shell.IsOpen, Is.False);
        Assert.That(FrostHudLayoutManager.IsEditing, Is.False);
        Assert.That(FrostHudLayoutManager.GetOffset("StatusOverlay"), Is.EqualTo(Vector2.zero));
    }

    [Test]
    public void UiRoot_ApplyDisplaySettingsTogglesAccessibilityClassesAndHudOpacity()
    {
        FrostUiRoot root = FrostUiRoot.EnsureInstance();
        ClientMenuSettings settings = ClientMenuSettings.CreateDefaults(1920, 1080, 0);
        settings.SetValue(ClientSettingId.LargeText, 1f);
        settings.SetValue(ClientSettingId.HighContrast, 1f);
        settings.SetValue(ClientSettingId.ReduceMotion, 1f);
        settings.SetValue(ClientSettingId.HudOpacity, 0.7f);

        root.ApplyDisplaySettings(settings);

        VisualElement rootEl = root.Document.rootVisualElement;
        Assert.That(rootEl.ClassListContains("frost-large-text"), Is.True);
        Assert.That(rootEl.ClassListContains("frost-high-contrast"), Is.True);
        Assert.That(rootEl.ClassListContains("frost-reduce-motion"), Is.True);
        Assert.That(root.GetLayer(FrostUiRoot.Layer.Hud).style.opacity.value, Is.EqualTo(0.7f).Within(0.001f));
    }
}
