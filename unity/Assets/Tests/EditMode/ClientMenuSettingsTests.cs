using NUnit.Framework;

/// <summary>
/// メニュー設定のクランプ・加減算ロジック（docs/menu-system-spec.md 3・5 章）を固定するテスト。
///
/// ClientMenuSettings は MonoBehaviour ではないプレーンなクラスなので、
/// PlayerPrefs / AudioListener / Client への反映（MenuHudPresenter の責務）には触れない。
/// </summary>
[TestFixture]
public class ClientMenuSettingsTests
{
    [Test]
    public void DeepCopy_ValueEqualsTracksIndependentTransactionalValues()
    {
        var original = ClientMenuSettings.CreateDefaults(1920, 1080, 0);
        ClientMenuSettings copy = original.DeepCopy();

        Assert.That(copy.ValueEquals(original), Is.True);
        copy.SetValue(ClientSettingId.MasterVolume, 0.4f);

        Assert.That(copy.ValueEquals(original), Is.False);
        Assert.That(original.MasterVolume, Is.EqualTo(1f));
    }

    [Test]
    public void Constructor_ClampsInitialValuesIntoRange()
    {
        var settings = new ClientMenuSettings(masterVolume: 2f, visibilityDistance: 1000f, maxOtherPlayers: -5);

        Assert.AreEqual(1f, settings.MasterVolume);
        Assert.AreEqual(ClientMenuSettings.MaxVisibilityDistance, settings.VisibilityDistance);
        Assert.AreEqual(ClientMenuSettings.MinMaxOtherPlayers, settings.MaxOtherPlayers);
    }

    [Test]
    public void AdjustVolume_ClampsToZeroAndOne()
    {
        var settings = new ClientMenuSettings(0.5f, 100f, 32);

        Assert.AreEqual(0.6f, settings.AdjustVolume(0.1f), 0.0001f);

        for (int i = 0; i < 20; i++)
            settings.AdjustVolume(0.5f);
        Assert.AreEqual(1f, settings.MasterVolume);

        for (int i = 0; i < 20; i++)
            settings.AdjustVolume(-0.5f);
        Assert.AreEqual(0f, settings.MasterVolume);
    }

    [Test]
    public void AdjustVisibilityDistance_ClampsToConfiguredRange()
    {
        var settings = new ClientMenuSettings(1f, 100f, 32);

        for (int i = 0; i < 50; i++)
            settings.AdjustVisibilityDistance(-ClientMenuSettings.VisibilityDistanceStep);
        Assert.AreEqual(ClientMenuSettings.MinVisibilityDistance, settings.VisibilityDistance);

        for (int i = 0; i < 50; i++)
            settings.AdjustVisibilityDistance(ClientMenuSettings.VisibilityDistanceStep);
        Assert.AreEqual(ClientMenuSettings.MaxVisibilityDistance, settings.VisibilityDistance);
    }

    [Test]
    public void AdjustMaxOtherPlayers_ClampsToConfiguredRange()
    {
        var settings = new ClientMenuSettings(1f, 100f, 32);

        for (int i = 0; i < 50; i++)
            settings.AdjustMaxOtherPlayers(-ClientMenuSettings.MaxOtherPlayersStep);
        Assert.AreEqual(ClientMenuSettings.MinMaxOtherPlayers, settings.MaxOtherPlayers);

        for (int i = 0; i < 50; i++)
            settings.AdjustMaxOtherPlayers(ClientMenuSettings.MaxOtherPlayersStep);
        Assert.AreEqual(ClientMenuSettings.MaxMaxOtherPlayers, settings.MaxOtherPlayers);
    }

    [Test]
    public void AdjustMethods_ReturnTheNewClampedValue()
    {
        var settings = new ClientMenuSettings(1f, 100f, 32);

        float returnedVolume = settings.AdjustVolume(-0.3f);
        Assert.AreEqual(settings.MasterVolume, returnedVolume);

        float returnedDistance = settings.AdjustVisibilityDistance(10f);
        Assert.AreEqual(settings.VisibilityDistance, returnedDistance);

        int returnedMax = settings.AdjustMaxOtherPlayers(4);
        Assert.AreEqual(settings.MaxOtherPlayers, returnedMax);
    }

    [Test]
    public void Constructor_ClampsEveryNewSettingAndNormalizesInvalidEnums()
    {
        var settings = new ClientMenuSettings(
            (ClientMenuSettings.DisplayMode)99,
            0, -20, -1, false, 999, -1f,
            99f, true, (ClientMenuSettings.CameraRotateMode)99, 999f, -1f, 999);

        Assert.That(settings.ScreenMode, Is.EqualTo(ClientMenuSettings.DisplayMode.FullScreenWindow));
        Assert.That(settings.ResolutionWidth, Is.EqualTo(1));
        Assert.That(settings.ResolutionHeight, Is.EqualTo(1));
        Assert.That(settings.FrameRateLimit, Is.EqualTo(60));
        Assert.That(settings.MasterVolume, Is.EqualTo(0f));
        Assert.That(settings.CameraSensitivity, Is.EqualTo(ClientMenuSettings.MaxCameraSensitivity));
        Assert.That(settings.RotateMode, Is.EqualTo(ClientMenuSettings.CameraRotateMode.AlwaysRotate));
        Assert.That(settings.FieldOfView, Is.EqualTo(ClientMenuSettings.MaxFieldOfView));
        Assert.That(settings.VisibilityDistance, Is.EqualTo(ClientMenuSettings.MinVisibilityDistance));
        Assert.That(settings.MaxOtherPlayers, Is.EqualTo(ClientMenuSettings.MaxMaxOtherPlayers));
    }

    [Test]
    public void SelectionMethods_CycleAndClampExpectedChoices()
    {
        var settings = ClientMenuSettings.CreateDefaults(1920, 1080, 0);

        settings.CycleScreenMode(-1);
        Assert.That(settings.ScreenMode, Is.EqualTo(ClientMenuSettings.DisplayMode.Windowed));

        settings.CycleFrameRateLimit(-1);
        Assert.That(settings.FrameRateLimit, Is.EqualTo(30));

        settings.CycleRotateMode(1);
        Assert.That(settings.RotateMode, Is.EqualTo(ClientMenuSettings.CameraRotateMode.HoldRightMouse));

        settings.SetQualityLevel(99, 3);
        Assert.That(settings.QualityLevel, Is.EqualTo(2));

        for (int i = 0; i < 100; i++)
            settings.AdjustCameraSensitivity(-1f);
        Assert.That(settings.CameraSensitivity, Is.EqualTo(ClientMenuSettings.MinCameraSensitivity));
    }
}
