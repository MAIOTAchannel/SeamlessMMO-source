using System.IO;
using NUnit.Framework;
using UnityEngine;

public sealed class GameplayAudioOverhaulTests
{
    [Test]
    public void Catalog_ContainsAllWiredSfxAmbienceAndBgmClips()
    {
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        Assert.That(catalog, Is.Not.Null, "GameplayAudioCatalog resource must exist.");

        // Footsteps
        Assert.That(catalog.Footsteps, Is.Not.Null.And.Length.EqualTo(9));
        Assert.That(catalog.GrassFootsteps, Is.Not.Null.And.Length.EqualTo(5));
        Assert.That(catalog.StoneFootsteps, Is.Not.Null.And.Length.EqualTo(5));
        Assert.That(catalog.WoodFootsteps, Is.Not.Null.And.Length.EqualTo(5));
        Assert.That(catalog.WaterFootsteps, Is.Not.Null.And.Length.EqualTo(5));

        // Combat
        Assert.That(catalog.Attack, Is.Not.Null);
        Assert.That(catalog.ImpactFlesh, Is.Not.Null);
        Assert.That(catalog.ImpactMetal, Is.Not.Null);
        Assert.That(catalog.ImpactWood, Is.Not.Null);
        Assert.That(catalog.Hurt, Is.Not.Null);
        Assert.That(catalog.Dodge, Is.Not.Null);
        Assert.That(catalog.Guard, Is.Not.Null);
        Assert.That(catalog.Heal, Is.Not.Null);
        Assert.That(catalog.PlayerDeath, Is.Not.Null);
        Assert.That(catalog.GuardianTelegraph, Is.Not.Null);

        // Movement
        Assert.That(catalog.Jump, Is.Not.Null);
        Assert.That(catalog.Land, Is.Not.Null);

        // World & Progression
        Assert.That(catalog.Gather, Is.Not.Null);
        Assert.That(catalog.Loot, Is.Not.Null);
        Assert.That(catalog.QuestAccept, Is.Not.Null);
        Assert.That(catalog.QuestComplete, Is.Not.Null);
        Assert.That(catalog.LevelUp, Is.Not.Null);
        Assert.That(catalog.Equip, Is.Not.Null);

        // UI
        Assert.That(catalog.UiHover, Is.Not.Null);
        Assert.That(catalog.UiClick, Is.Not.Null);
        Assert.That(catalog.UiConfirm, Is.Not.Null);
        Assert.That(catalog.UiCancel, Is.Not.Null);
        Assert.That(catalog.UiMenuOpen, Is.Not.Null);
        Assert.That(catalog.UiMenuClose, Is.Not.Null);
        Assert.That(catalog.UiTabSwitch, Is.Not.Null);
        Assert.That(catalog.UiError, Is.Not.Null);
        Assert.That(catalog.ChatNotify, Is.Not.Null);

        // Ambience
        Assert.That(catalog.DayBed, Is.Not.Null);
        Assert.That(catalog.DayBirdAccents, Is.Not.Null.And.Length.GreaterThanOrEqualTo(3));
        Assert.That(catalog.NightBed, Is.Not.Null);
        Assert.That(catalog.NightAccents, Is.Not.Null.And.Length.GreaterThanOrEqualTo(1));
        Assert.That(catalog.HauntedBed, Is.Not.Null);
        Assert.That(catalog.WaterStreamBed, Is.Not.Null);
        Assert.That(catalog.WaterFountainBed, Is.Not.Null);

        // BGM
        Assert.That(catalog.BgmTitle, Is.Not.Null);
        Assert.That(catalog.BgmTownDay, Is.Not.Null);
        Assert.That(catalog.BgmTownNight, Is.Not.Null);
        Assert.That(catalog.BgmField, Is.Not.Null);
        Assert.That(catalog.BgmCombat, Is.Not.Null);
        Assert.That(catalog.BgmHaunted, Is.Not.Null);

        // Mixer groups
        Assert.That(catalog.CombatMixerGroup, Is.Not.Null);
        Assert.That(catalog.FoleyMixerGroup, Is.Not.Null);
        Assert.That(catalog.AmbienceMixerGroup, Is.Not.Null);
        Assert.That(catalog.MusicMixerGroup, Is.Not.Null);
        Assert.That(catalog.UiMixerGroup, Is.Not.Null);
    }

    [Test]
    public void SceneProfile_CoversStarterTownGrasslandTrailAndHauntedVillage()
    {
        GameplayAudioSceneProfile profile = GameplayAudioSceneProfile.Load();
        Assert.That(profile, Is.Not.Null);

        GameplayAudioSceneProfile.SceneProfile town = profile.FindScene("StarterTown");
        Assert.That(town, Is.Not.Null);
        Assert.That(town.Houses, Is.Not.Null.And.Length.EqualTo(12), "Existing StarterTown indoor regions must remain intact.");
        Assert.That(town.Ambience?.BedClip, Is.Not.Null);

        Assert.That(profile.FindScene("Grassland")?.Ambience?.BedClip, Is.Not.Null);
        Assert.That(profile.FindScene("AdventureTrailWorld")?.Ambience?.BedClip, Is.Not.Null);
        Assert.That(profile.FindScene("HauntedVillage")?.Ambience?.BedClip, Is.Not.Null);
    }

    [Test]
    public void BgmRuntime_ResolvesZoneCueBySceneDayNightAndTitleBlocking()
    {
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("StartScene", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.Title));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("LoginScene", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.Title));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("StarterTown", isDay: true, titleBlocking: true), Is.EqualTo(GameplayBgmCue.Title));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("StarterTown", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.TownDay));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("StarterTown", isDay: false, titleBlocking: false), Is.EqualTo(GameplayBgmCue.TownNight));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("Grassland", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.Field));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("AdventureTrailWorld", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.Field));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("HauntedVillage", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.Haunted));
        Assert.That(GameplayBgmRuntime.ResolveZoneCue("", isDay: true, titleBlocking: false), Is.EqualTo(GameplayBgmCue.None));
    }

    [Test]
    public void BgmRuntime_EqualPowerCrossfadePreservesConstantEnergy()
    {
        float[] samples = { 0f, 0.25f, 0.5f, 0.75f, 1f };
        foreach (float t in samples)
        {
            GameplayBgmRuntime.ComputeEqualPowerGains(t, out float fadeOut, out float fadeIn);
            Assert.That(fadeOut * fadeOut + fadeIn * fadeIn, Is.EqualTo(1f).Within(0.001f));
        }

        GameplayBgmRuntime.ComputeEqualPowerGains(0f, out float startOut, out float startIn);
        Assert.That(startOut, Is.EqualTo(1f).Within(0.001f));
        Assert.That(startIn, Is.EqualTo(0f).Within(0.001f));

        GameplayBgmRuntime.ComputeEqualPowerGains(1f, out float endOut, out float endIn);
        Assert.That(endOut, Is.EqualTo(0f).Within(0.001f));
        Assert.That(endIn, Is.EqualTo(1f).Within(0.001f));
    }

    [Test]
    public void BgmRuntime_DayNightHysteresisPreventsDawnDuskFlicker()
    {
        Assert.That(GameplayBgmRuntime.AdvanceDayNightHysteresis(currentlyNight: false, daylight: 0.5f), Is.False);
        Assert.That(GameplayBgmRuntime.AdvanceDayNightHysteresis(currentlyNight: false, daylight: 0.30f), Is.True);
        Assert.That(GameplayBgmRuntime.AdvanceDayNightHysteresis(currentlyNight: true, daylight: 0.50f), Is.True);
        Assert.That(GameplayBgmRuntime.AdvanceDayNightHysteresis(currentlyNight: true, daylight: 0.70f), Is.False);
    }

    [Test]
    public void BgmRuntime_CombatHoldAndCrossfadeTimingsAreBalanced()
    {
        Assert.That(GameplayBgmRuntime.ShouldHoldCombatBgm(10f, 18f), Is.True);
        Assert.That(GameplayBgmRuntime.ShouldHoldCombatBgm(18f, 18f), Is.False);
        Assert.That(GameplayBgmRuntime.ShouldHoldCombatBgm(20f, 18f), Is.False);

        float intoCombat = GameplayBgmRuntime.ResolveCrossfadeDuration(GameplayBgmCue.Field, GameplayBgmCue.Combat);
        float outOfCombat = GameplayBgmRuntime.ResolveCrossfadeDuration(GameplayBgmCue.Combat, GameplayBgmCue.Field);
        Assert.That(intoCombat, Is.LessThan(outOfCombat), "Entering combat should react briskly while exiting winds down gently.");
    }

    [Test]
    public void WorldRuntime_DayNightBedWeightsMaintainEqualPowerAndSceneHelpersWork()
    {
        GameplayAudioWorldRuntime.ComputeDayNightBedWeights(1f, hasNightBed: true, out float day1, out float night1);
        Assert.That(day1, Is.EqualTo(1f).Within(0.001f));
        Assert.That(night1, Is.EqualTo(0f).Within(0.001f));

        GameplayAudioWorldRuntime.ComputeDayNightBedWeights(0f, hasNightBed: true, out float day0, out float night0);
        Assert.That(day0, Is.EqualTo(0f).Within(0.001f));
        Assert.That(night0, Is.EqualTo(1f).Within(0.001f));

        GameplayAudioWorldRuntime.ComputeDayNightBedWeights(0.5f, hasNightBed: true, out float dayMid, out float nightMid);
        Assert.That(dayMid * dayMid + nightMid * nightMid, Is.EqualTo(1f).Within(0.001f));

        Assert.That(GameplayAudioWorldRuntime.IsFrontendScene("StartScene"), Is.True);
        Assert.That(GameplayAudioWorldRuntime.IsFrontendScene("LoginScene"), Is.True);
        Assert.That(GameplayAudioWorldRuntime.IsFrontendScene("StarterTown"), Is.False);
        Assert.That(GameplayAudioWorldRuntime.IsHauntedScene("HauntedVillage"), Is.True);
        Assert.That(GameplayAudioWorldRuntime.IsHauntedScene("Grassland"), Is.False);
    }

    [Test]
    public void UiAudio_ThrottleAndCategoryVolumeSeparationWorkCorrectly()
    {
        Assert.That(GameplayUiAudio.CanPlayThrottled(1.00f, float.NegativeInfinity, 0.05f), Is.True);
        Assert.That(GameplayUiAudio.CanPlayThrottled(1.02f, 1.00f, 0.05f), Is.False);
        Assert.That(GameplayUiAudio.CanPlayThrottled(1.06f, 1.00f, 0.05f), Is.True);

        Assert.That(GameplayUiAudio.IsUiCategory(GameplayUiAudio.Cue.Hover), Is.True);
        Assert.That(GameplayUiAudio.IsUiCategory(GameplayUiAudio.Cue.MenuOpen), Is.True);
        Assert.That(GameplayUiAudio.IsUiCategory(GameplayUiAudio.Cue.ChatNotify), Is.True);
        Assert.That(GameplayUiAudio.IsUiCategory(GameplayUiAudio.Cue.LevelUp), Is.False);
        Assert.That(GameplayUiAudio.IsUiCategory(GameplayUiAudio.Cue.Loot), Is.False);

        ClientMenuSettings settings = ClientMenuSettings.CreateDefaults(1920, 1080, 1);
        settings.SetValue(ClientSettingId.UserInterfaceVolume, 0.25f);
        settings.SetValue(ClientSettingId.SoundEffectVolume, 0.80f);
        Assert.That(GameplayUiAudio.ResolveCategoryVolume(isUiCategory: true, settings), Is.EqualTo(0.25f).Within(0.001f));
        Assert.That(GameplayUiAudio.ResolveCategoryVolume(isUiCategory: false, settings), Is.EqualTo(0.80f).Within(0.001f));

        Assert.That(GameplayUiAudio.ResolveBgmDuckSeconds(GameplayUiAudio.Cue.LevelUp), Is.GreaterThan(1.5f));
        Assert.That(GameplayUiAudio.ResolveBgmDuckSeconds(GameplayUiAudio.Cue.QuestComplete), Is.GreaterThan(1.0f));
        Assert.That(GameplayUiAudio.ResolveBgmDuckSeconds(GameplayUiAudio.Cue.Hover), Is.EqualTo(0f));
    }

    [Test]
    public void Emitter_LandingGainAndFootstepSpeedScaleAreWellBounded()
    {
        float softLand = GameplayAudioEmitter.ComputeLandingGain(3f, 0.56f);
        float hardLand = GameplayAudioEmitter.ComputeLandingGain(14f, 0.56f);
        Assert.That(softLand, Is.GreaterThan(0.25f));
        Assert.That(hardLand, Is.GreaterThan(softLand));

        float localWalk = GameplayAudioEmitter.ComputeFootstepSpeedScale(3f, isLocalPlayer: true);
        float localSprint = GameplayAudioEmitter.ComputeFootstepSpeedScale(9.5f, isLocalPlayer: true);
        float remoteSprint = GameplayAudioEmitter.ComputeFootstepSpeedScale(9.5f, isLocalPlayer: false);
        Assert.That(localSprint, Is.GreaterThan(localWalk));
        Assert.That(remoteSprint, Is.LessThan(localSprint), "Remote player footsteps must sit below local player footsteps.");
    }

    [Test]
    public void FootstepClips_AreSingleStepAndShorterThanMinimumIntervalToPreventOverlap()
    {
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        Assert.That(catalog, Is.Not.Null);
        Assert.That(GameplayAudioEmitter.FootstepMinInterval, Is.GreaterThanOrEqualTo(0.20f));

        AudioClip[][] sets =
        {
            catalog.Footsteps,
            catalog.GrassFootsteps,
            catalog.StoneFootsteps,
            catalog.DirtFootsteps,
            catalog.WoodFootsteps,
            catalog.WaterFootsteps,
        };
        foreach (AudioClip[] clips in sets)
        {
            Assert.That(clips, Is.Not.Null.And.Not.Empty);
            foreach (AudioClip clip in clips)
            {
                Assert.That(clip, Is.Not.Null);
                Assert.That(clip.length, Is.GreaterThan(0.08f).And.LessThanOrEqualTo(GameplayAudioEmitter.FootstepMinInterval),
                    $"Footstep clip {clip.name} ({clip.length:F3}s) must finish within FootstepMinInterval ({GameplayAudioEmitter.FootstepMinInterval:F2}s) so steps never overlap.");
            }
        }
    }

    [Test]
    public void SurfaceCatalog_SeparatesStarterTownRoadsForestAndBridgesCorrectly()
    {
        GameplayAudioSurfaceCatalog surfaceCatalog = GameplayAudioSurfaceCatalog.Load();
        GameplayAudioCatalog audioCatalog = GameplayAudioCatalog.Load();
        Assert.That(surfaceCatalog, Is.Not.Null);
        Assert.That(audioCatalog, Is.Not.Null);

        TerrainLayer pathDust = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Path_Dust.terrainlayer");
        TerrainLayer cobble = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Client/Scenes/StarterTown/Generated/QualityPass/TownCobble.terrainlayer");
        TerrainLayer grassSage = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Grass_Sage.terrainlayer");
        TerrainLayer forestLoam = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Forest_Loam.terrainlayer");
        TerrainLayer denseForestGrass = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Forest/TL_Grass_Base_01a_Starter_DenseForest.terrainlayer");
        TerrainLayer starterDirt = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Client/Scenes/StarterTown/SharedEnvironment/Terrain/TL_Dirt_Base_01a_Starter.terrainlayer");
        TerrainLayer grasslandRoad = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/_Shared/Environment/Road/Road.terrainlayer");
        TerrainLayer swampyWater = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(
            "Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Swampy_Water_01a.terrainlayer");
        Material plazaStone = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
            "Assets/_Client/Scenes/StarterTown/Generated/PlazaLayout20260929/Plaza_Stone_0.mat");
        Material gardenSoil = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
            "Assets/_Client/Scenes/StarterTown/Generated/OrganicTown/Garden_Cultivated_Soil.mat");
        Material bridgeOak = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
            "Assets/_Client/Scenes/StarterTown/Generated/Bridge_Oak.mat");
        Material creekWater = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
            "Assets/_Client/Scenes/StarterTown/Generated/QualityPass/Materials/Creek.mat");
        Material fountainWater = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
            "Assets/_Client/Scenes/StarterTown/Generated/Town/Detail/Materials/TownDetail_Fountain_Water.mat");

        // Dirt roads / soil must use Dirt, distinct from cobblestone & stone-tile paving (Stone)
        Assert.That(surfaceCatalog.ResolveTerrainLayer(pathDust), Is.EqualTo(GameplayAudioFootstepSurface.Dirt));
        Assert.That(surfaceCatalog.ResolveTerrainLayer(grasslandRoad), Is.EqualTo(GameplayAudioFootstepSurface.Dirt));
        Assert.That(surfaceCatalog.ResolveTerrainLayer(starterDirt), Is.EqualTo(GameplayAudioFootstepSurface.Dirt));
        Assert.That(surfaceCatalog.ResolveMaterial(gardenSoil), Is.EqualTo(GameplayAudioFootstepSurface.Dirt));
        Assert.That(surfaceCatalog.ResolveTerrainLayer(cobble), Is.EqualTo(GameplayAudioFootstepSurface.Stone));
        Assert.That(surfaceCatalog.ResolveMaterial(plazaStone), Is.EqualTo(GameplayAudioFootstepSurface.Stone));

        Assert.That(audioCatalog.ResolveFootsteps(GameplayAudioFootstepSurface.Dirt), Is.SameAs(audioCatalog.DirtFootsteps));
        Assert.That(audioCatalog.ResolveFootsteps(GameplayAudioFootstepSurface.Stone), Is.SameAs(audioCatalog.StoneFootsteps));
        Assert.That(audioCatalog.DirtFootsteps, Is.Not.SameAs(audioCatalog.StoneFootsteps));

        Assert.That(surfaceCatalog.ResolveTerrainLayer(grassSage), Is.EqualTo(GameplayAudioFootstepSurface.Grass));
        Assert.That(surfaceCatalog.ResolveTerrainLayer(denseForestGrass), Is.EqualTo(GameplayAudioFootstepSurface.Grass));
        Assert.That(surfaceCatalog.ResolveTerrainLayer(forestLoam), Is.EqualTo(GameplayAudioFootstepSurface.Leaves));
        Assert.That(surfaceCatalog.ResolveTerrainLayer(swampyWater), Is.EqualTo(GameplayAudioFootstepSurface.Water));
        Assert.That(surfaceCatalog.ResolveMaterial(bridgeOak), Is.EqualTo(GameplayAudioFootstepSurface.Wood));
        Assert.That(surfaceCatalog.ResolveMaterial(creekWater), Is.EqualTo(GameplayAudioFootstepSurface.Water));
        Assert.That(surfaceCatalog.ResolveMaterial(fountainWater), Is.EqualTo(GameplayAudioFootstepSurface.Water));
    }

    [Test]
    public void Emitter_FootMotionAndSlopeGuardsRejectStartStopDriftAndAllowSlopes()
    {
        // Local player deceleration / micro-drift must not trigger Walk->Idle ghost footsteps
        Assert.That(GameplayAudioEmitter.IsActiveFootMotion(0.002f, 0.016f, 0.12f, hasAuthoritativeSpeed: true), Is.False);
        Assert.That(GameplayAudioEmitter.IsActiveFootMotion(0.04f, 0.016f, 2.5f, hasAuthoritativeSpeed: true), Is.True);

        // Remote interpolated movement ignores sub-millimeter jitter but allows actual walking
        Assert.That(GameplayAudioEmitter.IsActiveFootMotion(0.0005f, 0.016f, 0f, hasAuthoritativeSpeed: false), Is.False);
        Assert.That(GameplayAudioEmitter.IsActiveFootMotion(0.03f, 0.016f, 0f, hasAuthoritativeSpeed: false), Is.True);

        // Gentle and steep uphill slopes stay grounded during walk/sprint; jump takeoff does not
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityForFootContacts(0.35f), Is.True);
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityForFootContacts(1.50f), Is.True);
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityForFootContacts(-0.5f), Is.True);
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityForFootContacts(2.5f), Is.False);

        // Adaptive local-minimum trigger catches gait floor shifts without emitting on upward swing or unarmed sway
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContactAtLocalMinimum(0.055f, 0.062f, 0f, isArmed: true, wasDescending: true, 0.25f, 0.20f), Is.True);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContactAtLocalMinimum(0.055f, 0.062f, 0f, isArmed: false, wasDescending: true, 0.25f, 0.20f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContactAtLocalMinimum(0.055f, 0.062f, 0f, isArmed: true, wasDescending: false, 0.25f, 0.20f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContactAtLocalMinimum(0.055f, 0.050f, 0f, isArmed: true, wasDescending: true, 0.25f, 0.20f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContactAtLocalMinimum(0.055f, 0.062f, 0f, isArmed: true, wasDescending: true, 0.10f, 0.20f), Is.False);
    }

    [Test]
    public void Emitter_RecognizesOfflineDebugPlayerControllerAsLocalPlayer()
    {
        GameObject player = new("OfflineDebugAudioTestPlayer");
        try
        {
            player.AddComponent<PlayerMovement>();
            player.AddComponent<OfflineDebugPlayerController>();
            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(player);

            System.Reflection.MethodInfo refresh = typeof(GameplayAudioEmitter).GetMethod(
                "RefreshLocalPlayerStatus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            System.Reflection.FieldInfo isLocalField = typeof(GameplayAudioEmitter).GetField(
                "_isLocalPlayer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.That(refresh, Is.Not.Null);
            Assert.That(isLocalField, Is.Not.Null);

            refresh.Invoke(emitter, null);
            Assert.That((bool)isLocalField.GetValue(emitter), Is.True,
                "OfflineDebugPlayerController must be treated as local player so footsteps are not attenuated or occluded as remote.");
        }
        finally
        {
            Object.DestroyImmediate(player);
        }
    }

    [Test]
    public void AudioCategory_EnsureSetsRequestedKindWithoutDuplicating()
    {
        GameObject host = new("AudioCategoryTest");
        try
        {
            ClientAudioCategory music = ClientAudioCategory.Ensure(host, ClientAudioCategory.Kind.Music);
            Assert.That(music.Category, Is.EqualTo(ClientAudioCategory.Kind.Music));

            ClientAudioCategory ui = ClientAudioCategory.Ensure(host, ClientAudioCategory.Kind.UserInterface);
            Assert.That(ui, Is.SameAs(music));
            Assert.That(ui.Category, Is.EqualTo(ClientAudioCategory.Kind.UserInterface));
            Assert.That(host.GetComponents<ClientAudioCategory>(), Has.Length.EqualTo(1));
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void AudioManager_HasSteamAudioSpatializerAndAmbisonicDecoderConfigured()
    {
        string audioManagerPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ProjectSettings", "AudioManager.asset"));
        Assert.That(File.Exists(audioManagerPath), Is.True, "ProjectSettings/AudioManager.asset must exist.");
        string yaml = File.ReadAllText(audioManagerPath);
        Assert.That(yaml, Does.Contain("m_SpatializerPlugin: Steam Audio Spatializer"));
        Assert.That(yaml, Does.Contain("m_AmbisonicDecoderPlugin: Steam Audio Ambisonic Decoder"));
    }

    [Test]
    public void SpatialSource_EnablesHrtfSpatializeFor3DAndKeeps2DNonSpatialized()
    {
        Assert.That(GameplayAudioSpatialSource.ShouldUseHrtfSpatialization(1f), Is.True);
        Assert.That(GameplayAudioSpatialSource.ShouldUseHrtfSpatialization(0.75f), Is.True);
        Assert.That(GameplayAudioSpatialSource.ShouldUseHrtfSpatialization(0.5f), Is.False);
        Assert.That(GameplayAudioSpatialSource.ShouldUseHrtfSpatialization(0f), Is.False);
        Assert.That(GameplayAudioSpatialSource.ShouldUseHrtfSpatialization(float.NaN), Is.False);

        GameObject host3D = new("Spatial3DTest");
        GameObject host2D = new("Spatial2DTest");
        try
        {
            AudioSource source3D = host3D.AddComponent<AudioSource>();
            source3D.spatialBlend = 1f;
            GameplayAudioSpatialSource.Configure(source3D);
            Assert.That(source3D.spatialize, Is.True, "3D gameplay SFX must enable HRTF spatialization.");
            Assert.That(source3D.spatializePostEffects, Is.False, "Post-effects must run after HRTF so stereo Room reverb stays spacious.");

            AudioSource source2D = host2D.AddComponent<AudioSource>();
            source2D.spatialBlend = 0f;
            source2D.spatialize = true;
            GameplayAudioSpatialSource.ConfigureSpatializer(source2D);
            Assert.That(source2D.spatialize, Is.False, "2D sources must remain non-spatialized.");
        }
        finally
        {
            Object.DestroyImmediate(host3D);
            Object.DestroyImmediate(host2D);
        }
    }

#if STEAMAUDIO_ENABLED
    [Test]
    public void SteamAudio_SettingsAndSourceDefaultsUseDirectBinauralBilinearAndAirAbsorption()
    {
        SteamAudio.SteamAudioSettings settings = SteamAudio.SteamAudioSettings.Singleton;
        Assert.That(settings, Is.Not.Null);
        Assert.That(settings.audioEngine, Is.EqualTo(SteamAudio.AudioEngineType.Unity));
        Assert.That(settings.hrtfDisabled, Is.False);
        Assert.That(settings.sceneType, Is.EqualTo(SteamAudio.SceneType.Default));

        GameObject inactiveHost = new("SteamAudioSourceConfigTest");
        try
        {
            // EditMode では SteamAudioManager 未起動のため非アクティブ状態でコンポーネント設定を検証する。
            inactiveHost.SetActive(false);
            inactiveHost.AddComponent<AudioSource>();
            SteamAudio.SteamAudioSource steamSource = inactiveHost.AddComponent<SteamAudio.SteamAudioSource>();
            GameplayAudioSpatialSource.ApplySteamAudioSourceSettings(steamSource);

            Assert.That(steamSource.directBinaural, Is.True);
            Assert.That(steamSource.interpolation, Is.EqualTo(SteamAudio.HRTFInterpolation.Bilinear));
            Assert.That(steamSource.distanceAttenuation, Is.False, "Unity's calibrated Logarithmic rolloff curve must remain authoritative.");
            Assert.That(steamSource.airAbsorption, Is.True);
            Assert.That(steamSource.airAbsorptionInput, Is.EqualTo(SteamAudio.AirAbsorptionInput.SimulationDefined));
            Assert.That(steamSource.occlusion, Is.False);
            Assert.That(steamSource.reflections, Is.False);
            Assert.That(steamSource.pathing, Is.False);
        }
        finally
        {
            Object.DestroyImmediate(inactiveHost);
        }
    }
#endif

    [Test]
    public void WaterField_DetectsWadingSubmersionAndIgnoresBridgeAboveWater()
    {
        Assert.That(GameplayAudioWaterField.IsCompactFountainBounds(new Bounds(Vector3.zero, new Vector3(3.5f, 0.2f, 3.5f))), Is.True);
        Assert.That(GameplayAudioWaterField.IsCompactFountainBounds(new Bounds(Vector3.zero, new Vector3(42f, 0.5f, 18f))), Is.False);

        Assert.That(GameplayAudioWaterField.ComputeWaterProximityGain(2f, 5f, 30f), Is.EqualTo(1f).Within(0.001f));
        Assert.That(GameplayAudioWaterField.ComputeWaterProximityGain(35f, 5f, 30f), Is.EqualTo(0f).Within(0.001f));
        float midGain = GameplayAudioWaterField.ComputeWaterProximityGain(17.5f, 5f, 30f);
        Assert.That(midGain, Is.GreaterThan(0.45f).And.LessThan(0.55f));

        // Triangle at y = 8.2m (creek surface)
        Vector3 a = new(0f, 8.2f, 0f);
        Vector3 b = new(10f, 8.2f, 0f);
        Vector3 c = new(0f, 8.2f, 10f);
        Assert.That(GameplayAudioWaterField.TrySampleTriangleSurfaceY(2f, 2f, a, b, c, out float surfaceY), Is.True);
        Assert.That(surfaceY, Is.EqualTo(8.2f).Within(0.001f));
        Assert.That(GameplayAudioWaterField.TrySampleTriangleSurfaceY(8f, 8f, a, b, c, out _), Is.False);

        // Wading on riverbed (y = 7.8) or water edge (y = 8.25) counts as submerged; bridge deck (y = 10.5) does not
        Assert.That(GameplayAudioWaterField.IsHeightSubmergedInWater(7.8f, surfaceY), Is.True);
        Assert.That(GameplayAudioWaterField.IsHeightSubmergedInWater(8.25f, surfaceY), Is.True);
        Assert.That(GameplayAudioWaterField.IsHeightSubmergedInWater(10.5f, surfaceY), Is.False);
        Assert.That(GameplayAudioWaterField.IsHeightSubmergedInWater(4.0f, surfaceY), Is.False);

        // Live scene registration test with a temporary water mesh bound via GameplayAudioSurfaceCatalog
        GameObject creekHost = new("WaterFieldTestCreek");
        Mesh creekMesh = new();
        Material creekMat = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(
            "Assets/_Client/Scenes/StarterTown/Generated/QualityPass/Materials/Creek.mat");
        try
        {
            creekMesh.vertices = new[]
            {
                new Vector3(0f, 8.2f, 0f),
                new Vector3(20f, 8.2f, 0f),
                new Vector3(20f, 8.2f, 20f),
                new Vector3(0f, 8.2f, 20f),
            };
            creekMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            creekMesh.RecalculateBounds();

            MeshFilter mf = creekHost.AddComponent<MeshFilter>();
            mf.sharedMesh = creekMesh;
            MeshRenderer mr = creekHost.AddComponent<MeshRenderer>();
            mr.sharedMaterial = creekMat;

            int registered = GameplayAudioWaterField.RegisterScene(creekHost.scene);
            Assert.That(registered, Is.GreaterThanOrEqualTo(1));

            Assert.That(GameplayAudioWaterField.IsPointSubmergedInWater(creekHost.scene, new Vector3(10f, 7.9f, 10f)), Is.True,
                "Wading inside the creek bounds below water surface must resolve as Water.");
            Assert.That(GameplayAudioWaterField.IsPointSubmergedInWater(creekHost.scene, new Vector3(10f, 10.5f, 10f)), Is.False,
                "Walking on a bridge deck 2.3m above the creek must NOT resolve as Water.");
            Assert.That(GameplayAudioWaterField.IsPointSubmergedInWater(creekHost.scene, new Vector3(30f, 7.9f, 10f)), Is.False,
                "Walking on dry land outside the creek mesh must NOT resolve as Water.");

            bool found = GameplayAudioWaterField.TryFindClosestPoint(
                creekHost.scene, new Vector3(24f, 9.2f, 10f), GameplayAudioWaterKind.Stream, 30f,
                out Vector3 closest, out float distance);
            Assert.That(found, Is.True);
            Assert.That(closest.x, Is.EqualTo(20f).Within(0.01f));
            Assert.That(closest.y, Is.EqualTo(8.2f).Within(0.01f));
            Assert.That(closest.z, Is.EqualTo(10f).Within(0.01f));
            Assert.That(distance, Is.EqualTo(Mathf.Sqrt(16f + 1f)).Within(0.02f));
        }
        finally
        {
            GameplayAudioWaterField.UnregisterScene(creekHost.scene);
            Object.DestroyImmediate(creekHost);
            Object.DestroyImmediate(creekMesh);
        }
    }

    [Test]
    public void Emitter_SlopeGroundedAndJumpTakeoff_StayGroundedOnUphillWalkAndSprint()
    {
        // Pure helper: uphill sprint along a +20 deg slope has vy=3.42 m/s, but normal separating speed is ~0 -> grounded.
        Vector3 slopeNormal20 = new Vector3(0f, Mathf.Cos(20f * Mathf.Deg2Rad), -Mathf.Sin(20f * Mathf.Deg2Rad)).normalized;
        Vector3 uphillSprintVelocity = new Vector3(0f, 10f * Mathf.Sin(20f * Mathf.Deg2Rad), 10f * Mathf.Cos(20f * Mathf.Deg2Rad));
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityOnSlope(uphillSprintVelocity, slopeNormal20), Is.True,
            "Sprinting up a 20-degree road must remain grounded when velocity follows the slope surface.");
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityOnSlope(new Vector3(0f, 8f, 6f), Vector3.up), Is.False,
            "Jump takeoff on flat ground must immediately register airborne.");
        Assert.That(GameplayAudioEmitter.IsGroundedVelocityOnSlope(new Vector3(0f, 8f, 9.4f), slopeNormal20), Is.False,
            "Jump takeoff on a 20-degree slope must immediately register airborne.");

        // Live physics ramp check: PlayerMovement.Move() uphill on +12 deg and +20 deg slopes.
        System.Reflection.MethodInfo isGroundedForContacts = typeof(GameplayAudioEmitter).GetMethod(
            "IsGroundedForFootContacts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.That(isGroundedForContacts, Is.Not.Null);

        foreach (float angle in new[] { 12f, 20f })
        {
            foreach (bool sprint in new[] { false, true })
            {
                GameObject ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
                GameObject player = new($"SlopeAudioTestPlayer_{angle}_{sprint}");
                try
                {
                    ramp.transform.position = new Vector3(0f, -0.5f, 0f);
                    ramp.transform.localScale = new Vector3(20f, 1f, 80f);
                    ramp.transform.rotation = Quaternion.Euler(-angle, 0f, 0f);

                    player.transform.position = new Vector3(0f, 1.2f, 0f);
                    PlayerMovement movement = player.AddComponent<PlayerMovement>();
                    GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(player);
                    Physics.SyncTransforms();

                    // Settle onto the ramp before moving uphill (+Z).
                    for (int i = 0; i < 40 && !movement.IsGrounded; i++)
                    {
                        movement.Move(0f, 0f, false, false, 1f / 60f);
                        Physics.SyncTransforms();
                    }
                    Assert.That(movement.IsGrounded, Is.True, $"Player must settle onto +{angle} deg ramp before uphill walk.");

                    int groundedFrames = 0;
                    for (int frame = 0; frame < 60; frame++)
                    {
                        movement.Move(0f, 1f, false, sprint, 1f / 60f);
                        Physics.SyncTransforms();
                        if ((bool)isGroundedForContacts.Invoke(emitter, null))
                            groundedFrames++;
                    }

                    Assert.That(groundedFrames, Is.GreaterThanOrEqualTo(58),
                        $"Emitter must stay grounded while {(sprint ? "sprinting" : "walking")} up a +{angle} deg slope (was {groundedFrames}/60).");

                    // Trigger a real jump (PlayerMovement accepts jump on frames where its own IsGrounded is true)
                    // and confirm GameplayAudioEmitter immediately registers airborne on takeoff.
                    bool jumped = false;
                    for (int attempt = 0; attempt < 15 && !jumped; attempt++)
                    {
                        movement.Move(0f, 1f, jump: true, sprint: sprint, deltaTime: 1f / 60f);
                        Physics.SyncTransforms();
                        if (movement.Velocity.y >= 4.0f)
                            jumped = true;
                    }

                    Assert.That(jumped, Is.True, $"PlayerMovement must accept jump takeoff on +{angle} deg slope.");
                    Assert.That((bool)isGroundedForContacts.Invoke(emitter, null), Is.False,
                        $"Jumping on a +{angle} deg slope must immediately become airborne.");
                }
                finally
                {
                    Object.DestroyImmediate(player);
                    Object.DestroyImmediate(ramp);
                }
            }
        }
    }

    [Test]
    public void Emitter_WalkAndRunFootstepCadenceOnCapsuleAvatar_IsRegularWithoutWatchdogHijack()
    {
        // Pure watchdog contract: never hijack startup or normal 6 m/s (0.50s / 3.0m) walk stride, only stalled motion.
        Assert.That(GameplayAudioEmitter.ShouldTriggerFootContactWatchdog(2.70f, 0.45f, 0.00f, 0.00f), Is.False,
            "Normal 6 m/s walk before the 0.50s footstrike must not be hijacked by the watchdog.");
        Assert.That(GameplayAudioEmitter.ShouldTriggerFootContactWatchdog(2.10f, 0.35f, float.NegativeInfinity, 0.00f), Is.False,
            "Startup from Idle must anchor watchdog elapsed time to motion start rather than -Infinity.");
        Assert.That(GameplayAudioEmitter.ShouldTriggerFootContactWatchdog(3.50f, 0.70f, 0.00f, 0.00f), Is.True,
            "Truly stalled foot animation over >=3.2m and >=0.65s must still trigger the safety fallback.");

        GameObject prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        Assert.That(prefab, Is.Not.Null, "Capsule.prefab must exist to verify real Humanoid locomotion footsteps.");

        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        GameObject player = Object.Instantiate(prefab);
        try
        {
            floor.transform.position = new Vector3(0f, -0.5f, 0f);
            floor.transform.localScale = new Vector3(40f, 1f, 300f);
            player.transform.position = new Vector3(0f, 1.0f, -100f);
            Physics.SyncTransforms();

            PlayerMovement movement = player.GetComponent<PlayerMovement>();
            Animator animator = player.GetComponentInChildren<Animator>(true);
            Assert.That(movement, Is.Not.Null);
            Assert.That(animator, Is.Not.Null);
            Assert.That(animator.isHuman, Is.True);

            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(player);
            System.Reflection.FieldInfo lastFootstepField = typeof(GameplayAudioEmitter).GetField(
                "_lastFootstepAt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.That(lastFootstepField, Is.Not.Null);

            const float dt = 1f / 60f;
            float now = 1.0f;

            // Settle in Idle.
            animator.SetBool("Grounded", true);
            animator.SetFloat("Speed", 0f);
            for (int i = 0; i < 30; i++)
            {
                movement.Move(0f, 0f, false, false, dt);
                Physics.SyncTransforms();
                animator.Update(dt);
                emitter.TrackFootContactsAt(now, dt);
                now += dt;
            }

            System.Collections.Generic.List<float> CollectPhaseSteps(bool sprint, float visualSpeed, float durationSeconds)
            {
                var stepTimes = new System.Collections.Generic.List<float>();
                float prevLast = (float)lastFootstepField.GetValue(emitter);
                int frames = Mathf.RoundToInt(durationSeconds / dt);
                for (int i = 0; i < frames; i++)
                {
                    movement.Move(0f, 1f, false, sprint, dt);
                    Physics.SyncTransforms();
                    animator.SetBool("Grounded", true);
                    animator.SetFloat("Speed", visualSpeed);
                    animator.Update(dt);
                    emitter.TrackFootContactsAt(now, dt);
                    float currentLast = (float)lastFootstepField.GetValue(emitter);
                    if (currentLast > prevLast)
                    {
                        stepTimes.Add(currentLast);
                        prevLast = currentLast;
                    }
                    now += dt;
                }
                return stepTimes;
            }

            // Phase 1: Walk (6.0 m/s, WalkForwards ~0.50s/step)
            var walkSteps = CollectPhaseSteps(sprint: false, visualSpeed: 6.0f, durationSeconds: 3.0f);
            Assert.That(walkSteps.Count, Is.GreaterThanOrEqualTo(5), $"Walk 3.0s should produce >=5 steps (got {walkSteps.Count}).");
            for (int i = 2; i < walkSteps.Count; i++)
            {
                float interval = walkSteps[i] - walkSteps[i - 1];
                Assert.That(interval, Is.InRange(0.42f, 0.58f),
                    $"Steady walk step interval must stay close to 0.50s without watchdog stutter (was {interval:F3}s).");
            }

            // Phase 2: Run (10.0 m/s, RunForwards ~0.30s/step)
            var runSteps = CollectPhaseSteps(sprint: true, visualSpeed: 10.0f, durationSeconds: 2.4f);
            Assert.That(runSteps.Count, Is.GreaterThanOrEqualTo(6), $"Run 2.4s should produce >=6 steps (got {runSteps.Count}).");
            for (int i = 2; i < runSteps.Count; i++)
            {
                float interval = runSteps[i] - runSteps[i - 1];
                Assert.That(interval, Is.InRange(0.24f, 0.36f),
                    $"Steady run step interval must stay close to 0.30s (was {interval:F3}s).");
            }

            // Phase 3: Run -> Walk transition (6.0 m/s) must settle cleanly back to ~0.50s without ghost double-steps.
            var backToWalkSteps = CollectPhaseSteps(sprint: false, visualSpeed: 6.0f, durationSeconds: 3.0f);
            Assert.That(backToWalkSteps.Count, Is.GreaterThanOrEqualTo(5),
                $"Run->Walk 3.0s should produce >=5 steps (got {backToWalkSteps.Count}).");
            for (int i = 1; i < backToWalkSteps.Count; i++)
            {
                float interval = backToWalkSteps[i] - backToWalkSteps[i - 1];
                Assert.That(interval, Is.GreaterThanOrEqualTo(GameplayAudioEmitter.FootstepMinInterval - 0.001f));
            }
            for (int i = 2; i < backToWalkSteps.Count; i++)
            {
                float interval = backToWalkSteps[i] - backToWalkSteps[i - 1];
                Assert.That(interval, Is.InRange(0.42f, 0.58f),
                    $"Post-transition walk step interval must settle cleanly to ~0.50s (was {interval:F3}s).");
            }
        }
        finally
        {
            Object.DestroyImmediate(player);
            Object.DestroyImmediate(floor);
        }
    }

    [Test]
    public void StoneFootstepClips_AreCohesiveNonClippingRoadSteps()
    {
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        Assert.That(catalog, Is.Not.Null);
        Assert.That(catalog.StoneFootsteps, Is.Not.Null.And.Length.EqualTo(5));

        float minRms = float.PositiveInfinity;
        float maxRms = 0f;
        foreach (AudioClip clip in catalog.StoneFootsteps)
        {
            Assert.That(clip, Is.Not.Null);
            Assert.That(clip.length, Is.InRange(0.13f, 0.18f),
                $"{clip.name} length ({clip.length:F3}s) should be a compact single road step within 0.13..0.18s.");

            MeasureFootstepClip(clip, out float peak, out float rms, out float earlyRatio, out float brightness);
            minRms = Mathf.Min(minRms, rms);
            maxRms = Mathf.Max(maxRms, rms);

            Assert.That(peak, Is.LessThan(0.99f), $"{clip.name} must not clip (peak={peak:F3}).");
            Assert.That(rms, Is.InRange(0.10f, 0.22f), $"{clip.name} must stay in balanced footstep loudness range (rms={rms:F3}).");
            Assert.That(earlyRatio, Is.GreaterThan(0.45f),
                $"{clip.name} must have an immediate crisp sole onset within the first 35ms (ratio={earlyRatio:F2}).");
            Assert.That(brightness, Is.GreaterThan(0.32f),
                $"{clip.name} must remain unmuffled with crisp upper-mid/high presence (brightness={brightness:F2}).");
        }

        Assert.That(maxRms / Mathf.Max(minRms, 1e-6f), Is.LessThan(1.25f),
            $"StoneFootstep01..05 loudness must stay cohesive across variations (minRms={minRms:F3}, maxRms={maxRms:F3}).");
    }

    [Test]
    public void DirtAndRoadFootsteps_AreUnmuffledBalancedAndAcousticallyDistinct()
    {
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        Assert.That(catalog, Is.Not.Null);
        Assert.That(catalog.DirtFootsteps, Is.Not.Null.And.Length.EqualTo(5));
        Assert.That(catalog.StoneFootsteps, Is.Not.Null.And.Length.EqualTo(5));

        float dirtMinRms = float.PositiveInfinity;
        float dirtMaxRms = 0f;
        float dirtAvgRms = 0f;
        float dirtAvgBrightness = 0f;
        float dirtAvgEarly = 0f;

        foreach (AudioClip clip in catalog.DirtFootsteps)
        {
            Assert.That(clip, Is.Not.Null);
            Assert.That(clip.length, Is.InRange(0.14f, 0.19f),
                $"{clip.name} length ({clip.length:F3}s) should be a clean single dirt-road step.");

            MeasureFootstepClip(clip, out float peak, out float rms, out float earlyRatio, out float brightness);
            dirtMinRms = Mathf.Min(dirtMinRms, rms);
            dirtMaxRms = Mathf.Max(dirtMaxRms, rms);
            dirtAvgRms += rms;
            dirtAvgBrightness += brightness;
            dirtAvgEarly += earlyRatio;

            Assert.That(peak, Is.LessThan(0.99f), $"{clip.name} must not clip (peak={peak:F3}).");
            Assert.That(rms, Is.InRange(0.10f, 0.22f), $"{clip.name} must stay in balanced footstep loudness range (rms={rms:F3}).");
            Assert.That(brightness, Is.GreaterThan(0.24f),
                $"{clip.name} must remain unmuffled with clear dry earth/dust texture (brightness={brightness:F2}).");
        }

        dirtAvgRms /= catalog.DirtFootsteps.Length;
        dirtAvgBrightness /= catalog.DirtFootsteps.Length;
        dirtAvgEarly /= catalog.DirtFootsteps.Length;

        float stoneAvgRms = 0f;
        float stoneAvgBrightness = 0f;
        float stoneAvgEarly = 0f;
        foreach (AudioClip clip in catalog.StoneFootsteps)
        {
            MeasureFootstepClip(clip, out _, out float rms, out float earlyRatio, out float brightness);
            stoneAvgRms += rms;
            stoneAvgBrightness += brightness;
            stoneAvgEarly += earlyRatio;
        }

        stoneAvgRms /= catalog.StoneFootsteps.Length;
        stoneAvgBrightness /= catalog.StoneFootsteps.Length;
        stoneAvgEarly /= catalog.StoneFootsteps.Length;

        Assert.That(dirtMaxRms / Mathf.Max(dirtMinRms, 1e-6f), Is.LessThan(1.25f),
            $"DirtFootstep01..05 loudness must stay cohesive across variations (minRms={dirtMinRms:F3}, maxRms={dirtMaxRms:F3}).");
        Assert.That(Mathf.Max(stoneAvgRms, dirtAvgRms) / Mathf.Max(Mathf.Min(stoneAvgRms, dirtAvgRms), 1e-6f), Is.LessThan(1.25f),
            $"Stone ({stoneAvgRms:F3}) and Dirt ({dirtAvgRms:F3}) footsteps must match closely in playback loudness.");
        Assert.That(stoneAvgBrightness, Is.GreaterThan(dirtAvgBrightness + 0.03f),
            $"Stone/tile ({stoneAvgBrightness:F2}) should sound crisper/harder than dirt roads ({dirtAvgBrightness:F2}).");
        Assert.That(stoneAvgEarly, Is.GreaterThan(dirtAvgEarly + 0.08f),
            $"Stone/tile ({stoneAvgEarly:F2}) should have a sharper transient attack than softer dirt roads ({dirtAvgEarly:F2}).");
    }

    private static void MeasureFootstepClip(
        AudioClip clip,
        out float peak,
        out float rms,
        out float earlyRatio,
        out float brightness)
    {
        float[] samples = new float[clip.samples * clip.channels];
        Assert.That(clip.GetData(samples, 0), Is.True, $"Must read PCM samples for {clip.name}.");

        peak = 0f;
        double sumSq = 0.0;
        double earlySq = 0.0;
        double diffSq = 0.0;
        int earlyCount = Mathf.Min(samples.Length, Mathf.RoundToInt(clip.frequency * 0.035f) * clip.channels);
        int step = Mathf.Max(1, clip.channels);
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = Mathf.Abs(samples[i]);
            if (abs > peak) peak = abs;
            double sq = samples[i] * (double)samples[i];
            sumSq += sq;
            if (i < earlyCount) earlySq += sq;
            if (i >= step)
            {
                double d = samples[i] - samples[i - step];
                diffSq += d * d;
            }
        }

        rms = Mathf.Sqrt((float)(sumSq / samples.Length));
        earlyRatio = sumSq > 1e-12 ? (float)(earlySq / sumSq) : 0f;
        brightness = sumSq > 1e-12 ? Mathf.Sqrt((float)(diffSq / sumSq)) : 0f;
    }
}
