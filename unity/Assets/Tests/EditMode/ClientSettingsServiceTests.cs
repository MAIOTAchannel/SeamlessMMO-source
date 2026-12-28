using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>設定サービスのうち Unity 実機に依存しない解像度選択ロジックを検証する。</summary>
[TestFixture]
public class ClientSettingsServiceTests
{
    [Test]
    public void GetAvailableResolutions_RemovesRefreshRateDuplicatesAndSortsByPixels()
    {
        Resolution[] source =
        {
            new Resolution { width = 1920, height = 1080 },
            new Resolution { width = 1280, height = 720 },
            // Unity はリフレッシュレートごとに同じ縦横サイズを返すことがある。
            new Resolution { width = 1920, height = 1080 },
        };

        var options = ClientSettingsService.GetAvailableResolutions(source, new ClientSettingsService.ResolutionOption(1280, 720));

        Assert.That(options, Has.Count.EqualTo(2));
        Assert.That(options[0], Is.EqualTo(new ClientSettingsService.ResolutionOption(1280, 720)));
        Assert.That(options[1], Is.EqualTo(new ClientSettingsService.ResolutionOption(1920, 1080)));
    }

    [Test]
    public void FindNearestResolutionIndex_UsesClosestAvailableResolutionForStaleValue()
    {
        var options = new[]
        {
            new ClientSettingsService.ResolutionOption(1280, 720),
            new ClientSettingsService.ResolutionOption(1920, 1080),
            new ClientSettingsService.ResolutionOption(2560, 1440),
        };

        Assert.That(ClientSettingsService.FindNearestResolutionIndex(options, 1900, 1000), Is.EqualTo(1));
        Assert.That(ClientSettingsService.FindNearestResolutionIndex(options, -1, 0), Is.EqualTo(0));
    }

    [Test]
    public void HeavyApplyPredicates_OnlyRequireTheMatchingChangedSetting()
    {
        var unchanged = new ClientMenuSettings(
            ClientMenuSettings.DisplayMode.Windowed, 1920, 1080, 1, false, 60, 1f,
            1f, false, ClientMenuSettings.CameraRotateMode.AlwaysRotate, 70f, 100f, 32);
        var differentQuality = new ClientMenuSettings(
            ClientMenuSettings.DisplayMode.Windowed, 1920, 1080, 2, false, 60, 1f,
            1f, false, ClientMenuSettings.CameraRotateMode.AlwaysRotate, 70f, 100f, 32);
        var differentResolution = new ClientMenuSettings(
            ClientMenuSettings.DisplayMode.Windowed, 2560, 1440, 1, false, 60, 1f,
            1f, false, ClientMenuSettings.CameraRotateMode.AlwaysRotate, 70f, 100f, 32);

        var previous = new ClientSettingsService.RenderSettingsSnapshot(unchanged);

        Assert.That(ClientSettingsService.RequiresDisplayApply(true, previous,
            new ClientSettingsService.RenderSettingsSnapshot(unchanged), false), Is.False);
        Assert.That(ClientSettingsService.RequiresQualityApply(true, previous,
            new ClientSettingsService.RenderSettingsSnapshot(unchanged), false), Is.False);
        Assert.That(ClientSettingsService.RequiresDisplayApply(true, previous,
            new ClientSettingsService.RenderSettingsSnapshot(differentQuality), false), Is.False);
        Assert.That(ClientSettingsService.RequiresQualityApply(true, previous,
            new ClientSettingsService.RenderSettingsSnapshot(differentQuality), false), Is.True);
        Assert.That(ClientSettingsService.RequiresDisplayApply(true, previous,
            new ClientSettingsService.RenderSettingsSnapshot(differentResolution), false), Is.True);
        Assert.That(ClientSettingsService.RequiresDisplayApply(true, previous,
            new ClientSettingsService.RenderSettingsSnapshot(unchanged), true), Is.True);
    }

    [Test]
    public void SettingsMenuPage_BuildPageInitializesServiceAndRowsBeforeStart()
    {
        var pageOwner = new GameObject("SettingsPageOwner");

        try
        {
            FrostSettingsPage page = pageOwner.AddComponent<FrostSettingsPage>();
            UnityEngine.UIElements.VisualElement root = page.BuildView();
            UnityEngine.UIElements.VisualElement list = root.Q<UnityEngine.UIElements.VisualElement>("settings-list");

            Assert.That(pageOwner.GetComponent<ClientSettingsService>(), Is.Not.Null);
            Assert.That(list.childCount, Is.EqualTo(ClientSettingsCatalog.GetCategory(ClientSettingCategory.Display).Count));
            Assert.That(list[0].Q<UnityEngine.UIElements.Label>().text, Does.Contain("画面モード"));

            page.SelectCategory(ClientSettingCategory.Graphics);
            Assert.That(list.childCount, Is.EqualTo(ClientSettingsCatalog.GetCategory(ClientSettingCategory.Graphics).Count));
            Assert.That(list[0].Q<UnityEngine.UIElements.Label>().text, Does.Contain("画質"));
        }
        finally
        {
            Object.DestroyImmediate(pageOwner);
        }
    }
}
