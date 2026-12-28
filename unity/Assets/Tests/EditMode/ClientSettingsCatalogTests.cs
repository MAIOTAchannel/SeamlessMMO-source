using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;

/// <summary>設定カタログと汎用設定モデルの不変条件を固定する。</summary>
[TestFixture]
public class ClientSettingsCatalogTests
{
    [Test]
    public void Catalog_HasUniqueIdsAndEveryCategoryHasPracticalItems()
    {
        Assert.That(ClientSettingsCatalog.All.Count, Is.GreaterThanOrEqualTo(45));
        Assert.That(ClientSettingsCatalog.All.Select(value => value.Id).Distinct().Count(), Is.EqualTo(ClientSettingsCatalog.All.Count));
        Assert.That(ClientSettingsCatalog.All.Select(value => value.Id), Is.EquivalentTo(System.Enum.GetValues(typeof(ClientSettingId))));
        foreach (ClientSettingCategory category in System.Enum.GetValues(typeof(ClientSettingCategory)))
            Assert.That(ClientSettingsCatalog.GetCategory(category), Is.Not.Empty, category.ToString());
    }

    [Test]
    public void Catalog_DefinitionsHaveCoherentKindsAndRanges()
    {
        foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
        {
            if (definition.Kind == ClientSettingKind.Action)
                Assert.That(definition.PreferenceKey, Is.Null);
            else
                Assert.That(definition.PreferenceKey, Is.Not.Empty);
            if (definition.HasValue && definition.Kind != ClientSettingKind.Resolution)
                Assert.That(definition.DefaultValue, Is.InRange(definition.Minimum, definition.Maximum), definition.Id.ToString());
            if (definition.Kind == ClientSettingKind.Slider)
            {
                Assert.That(definition.Maximum, Is.GreaterThanOrEqualTo(definition.Minimum));
                Assert.That(definition.Step, Is.GreaterThan(0f));
            }
            if (definition.Kind == ClientSettingKind.Choice || definition.Kind == ClientSettingKind.Toggle || definition.Kind == ClientSettingKind.KeyBinding)
                Assert.That(definition.Choices, Is.Not.Empty);
        }
    }

    [Test]
    public void Catalog_UsesTwoQualityChoicesAndNamedDefaultKeys()
    {
        ClientSettingDefinition quality = ClientSettingsCatalog.Get(ClientSettingId.QualityLevel);
        Assert.That(quality.Choices.Count, Is.EqualTo(2));
        Assert.That(ClientSettingsCatalog.Get(ClientSettingId.TextureQuality).Choices.Count, Is.EqualTo(4));
        Assert.That(ClientSettingsCatalog.Get(ClientSettingId.MoveForwardKey).Choices, Does.Contain("W"));
        Assert.That(ClientSettingsCatalog.Get(ClientSettingId.JumpKey).Choices, Does.Contain("Space"));
        Assert.That(ClientSettingsCatalog.Get(ClientSettingId.CameraDistance).Maximum, Is.EqualTo(6f));
    }

    /// <summary>
    /// スキルスロット数は Backend の SkillService.LoadoutSlotCount(=6) が正。
    /// カタログにも列挙値にも 7 番以降を作らない（docs/system-gap-analysis.md 4.3）。
    /// </summary>
    [Test]
    public void Catalog_ExposesExactlySixSkillSlotKeys()
    {
        string[] slotKeys = System.Enum.GetNames(typeof(ClientSettingId))
            .Where(name => name.StartsWith("SkillSlot") && name.EndsWith("Key"))
            .ToArray();

        Assert.That(slotKeys, Has.Length.EqualTo(6));
        for (int slot = 1; slot <= 6; slot++)
            Assert.That(slotKeys, Does.Contain($"SkillSlot{slot}Key"));
    }

    /// <summary>HUD配置ロックは列挙値だけでなくカタログにも実体があること。</summary>
    [Test]
    public void Catalog_ImplementsHudLayoutLockAsAToggle()
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(ClientSettingId.LockHudLayout);

        Assert.That(definition.Category, Is.EqualTo(ClientSettingCategory.Interface));
        Assert.That(definition.Kind, Is.EqualTo(ClientSettingKind.Toggle));
        Assert.That(definition.PreferenceKey, Is.Not.Empty);
        // 既定はロック解除。ロック既定にすると配置編集画面で何も動かせなくなる。
        Assert.That(definition.DefaultValue, Is.Zero);

        var settings = ClientMenuSettings.CreateDefaults(1920, 1080, 1);
        Assert.That(ClientSettingsRuntimeApplicators.ResolveHudLayoutLocked(settings), Is.False);
        settings.SetValue(ClientSettingId.LockHudLayout, 1f);
        Assert.That(ClientSettingsRuntimeApplicators.ResolveHudLayoutLocked(settings), Is.True);
    }

    [Test]
    public void Catalog_PersistsTheThreeWayChatLogFilter()
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(ClientSettingId.ChatLogFilter);
        Assert.That(definition.Category, Is.EqualTo(ClientSettingCategory.Interface));
        Assert.That(definition.Choices, Is.EqualTo(new[] { "すべて", "チャット", "ログ" }));

        var settings = ClientMenuSettings.CreateDefaults(1920, 1080, 1);
        settings.SetValue(ClientSettingId.ChatLogFilter, 99f);
        Assert.That(settings.GetValue(ClientSettingId.ChatLogFilter), Is.EqualTo(2f));
        Assert.That(settings.DeepCopy().GetValue(ClientSettingId.ChatLogFilter), Is.EqualTo(2f));
    }

    [Test]
    public void GenericValues_ClampCycleAndKeepLegacyPropertiesCompatible()
    {
        var settings = ClientMenuSettings.CreateDefaults(1920, 1080, 2);
        settings.SetValue(ClientSettingId.Brightness, 99f);
        Assert.That(settings.GetValue(ClientSettingId.Brightness), Is.EqualTo(1.5f));
        settings.Adjust(ClientSettingId.MenuKey, -1);
        Assert.That(settings.GetValue(ClientSettingId.MenuKey), Is.EqualTo(ClientSettingsCatalog.SafeKeyChoices.Length - 1));
        settings.SetValue(ClientSettingId.MasterVolume, -1f);
        Assert.That(settings.MasterVolume, Is.EqualTo(0f));
        settings.SetValue(ClientSettingId.CameraRotateMode, 1f);
        Assert.That(settings.RotateMode, Is.EqualTo(ClientMenuSettings.CameraRotateMode.HoldRightMouse));
    }

    [Test]
    public void AntiAliasingDefault_IsSmaa()
    {
        // ApplyCameras がシーンのカメラ設定を毎回上書きするため、既定値がそのまま実効AAになる。
        var settings = ClientMenuSettings.CreateDefaults(1920, 1080, 2);
        Assert.That((AntialiasingMode)settings.GetValue(ClientSettingId.AntiAliasing), Is.EqualTo(AntialiasingMode.SubpixelMorphologicalAntiAliasing));
    }

    [Test]
    public void RuntimeGraphicsMappings_ClampToSupportedUnityValues()
    {
        Assert.That(ClientSettingsRuntimeApplicators.ResolveTextureMipmapLimit(0f), Is.EqualTo(3));
        Assert.That(ClientSettingsRuntimeApplicators.ResolveTextureMipmapLimit(3f), Is.Zero);
        Assert.That(ClientSettingsRuntimeApplicators.ResolveAntialiasingIndex(-1f), Is.Zero);
        Assert.That(ClientSettingsRuntimeApplicators.ResolveAntialiasingIndex(99f), Is.EqualTo(3));
        Assert.That(ClientSettingsRuntimeApplicators.ResolveShadowCascadeCount(0f), Is.EqualTo(1));
        Assert.That(ClientSettingsRuntimeApplicators.ResolveShadowCascadeCount(3f), Is.EqualTo(4));

        ClientSettingsRuntimeApplicators.ShadowRuntimeSettings disabled =
            ClientSettingsRuntimeApplicators.ResolveShadowSettings(0f);
        ClientSettingsRuntimeApplicators.ShadowRuntimeSettings high =
            ClientSettingsRuntimeApplicators.ResolveShadowSettings(3f);
        Assert.That(disabled.Enabled, Is.False);
        Assert.That(high.Enabled, Is.True);
        Assert.That(high.AdditionalLights, Is.True);
        Assert.That(high.Soft, Is.True);
        Assert.That(high.Resolution, Is.EqualTo(4096));
    }

    [Test]
    public void AudioAndBindingMappings_DoNotApplyMasterTwice()
    {
        ClientMenuSettings settings = ClientMenuSettings.CreateDefaults(1920, 1080, 1);
        settings.SetValue(ClientSettingId.MasterVolume, 0.2f);
        settings.SetValue(ClientSettingId.MusicVolume, 0.4f);

        Assert.That(
            ClientSettingsRuntimeApplicators.CategoryVolume(settings, ClientAudioCategory.Kind.Music),
            Is.EqualTo(0.4f).Within(0.0001f));
        Assert.That(ClientSettingsService.KeyToControlPath(Key.Space), Is.EqualTo("<Keyboard>/Space"));
        Assert.That(ClientSettingsService.KeyToControlPath(Key.None), Is.Empty);
    }

    [Test]
    public void AutoRunAndVisibilityMappings_ClearUnsafeHeldState()
    {
        Vector2 move = PlayerController.ResolveAutoRunInput(Vector2.zero, true, true, false, out bool active);
        Assert.That(active, Is.True);
        Assert.That(move, Is.EqualTo(Vector2.up));

        move = PlayerController.ResolveAutoRunInput(Vector2.down, true, true, false, out active);
        Assert.That(active, Is.False);
        Assert.That(move, Is.EqualTo(Vector2.down));

        move = PlayerController.ResolveAutoRunInput(Vector2.up, true, true, true, out active);
        Assert.That(active, Is.False);
        Assert.That(move, Is.EqualTo(Vector2.zero));
        Assert.That(FrostDiagnosticsHudPresenter.BuildDiagnosticsText(null), Does.Contain("未初期化"));
    }

    [Test]
    public void HudLayoutClamp_KeepsMovablePanelInsideReferenceBounds()
    {
        FrostHudLayoutManager.ResetForTests();
        try
        {
            FrostHudLayoutManager.BeginEdit(locked: false);
            Assert.That(FrostHudLayoutManager.TrySetOffset("StatusOverlay", new Vector2(-5000f, 5000f)), Is.True);
            Assert.That(FrostHudLayoutManager.GetOffset("StatusOverlay"), Is.EqualTo(new Vector2(-960f, 540f)));
        }
        finally
        {
            FrostHudLayoutManager.ResetForTests();
        }
    }
}
