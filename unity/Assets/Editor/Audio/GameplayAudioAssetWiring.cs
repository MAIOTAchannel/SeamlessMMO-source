using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Audio;

/// <summary>
/// GameplayAudioCatalog / GameplayAudioSceneProfile / EnemyCreatureAudioProfile と
/// 各 AudioClip のインポート設定（圧縮・ロード方式・Mono/Stereo）を一括整備する Editor ユーティリティ。
/// </summary>
public static class GameplayAudioAssetWiring
{
    private const string SfxDir = "Assets/_Client/Audio/GameplaySfx";
    private const string BgmDir = "Assets/_Client/Audio/Bgm";
    private const string EnemyClipDir = "Assets/_Client/Art/EnemyCreatures/Audio/Clips";
    private const string EnemyProfileDir = "Assets/_Client/Art/EnemyCreatures/Audio";
    private const string CatalogPath = "Assets/_Client/Resources/GameplayAudioCatalog.asset";
    private const string SurfaceCatalogPath = "Assets/_Client/Resources/GameplayAudioSurfaceCatalog.asset";
    private const string SceneProfilePath = "Assets/_Client/Resources/GameplayAudioSceneProfile.asset";
    private const string MixerPath = "Assets/_Client/Audio/GameplayAudio.mixer";

    [MenuItem("SeamlessMMO/Audio/Sync Audio Catalog & Import Settings")]
    public static void SyncAllInteractive()
    {
        SyncAll();
    }

    public static void SyncAllBatch()
    {
        try
        {
            SyncAll();
            Debug.Log("[GameplayAudioAssetWiring] Batch sync completed cleanly.");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[GameplayAudioAssetWiring] Batch sync failed: {ex}");
            EditorApplication.Exit(1);
        }
    }

    public static void SyncAll()
    {
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        ConfigureImportSettings();
        WireCatalog();
        WireSurfaceCatalog();
        WireSceneProfiles();
        TuneEnemyAudioProfiles();
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
    }

    private static void ConfigureImportSettings()
    {
        int updated = 0;

        // 1. BGM tracks: Stereo + Streaming Vorbis (low memory, seamless loop)
        foreach (string path in FindAudioFiles(BgmDir))
        {
            AudioImporter importer = AssetImporter.GetAtPath(path) as AudioImporter;
            if (importer == null) continue;
            bool changed = ApplyImporterSettings(
                importer,
                forceToMono: false,
                loadInBackground: true,
                loadType: AudioClipLoadType.Streaming,
                format: AudioCompressionFormat.Vorbis,
                quality: 0.72f);
            if (changed)
            {
                importer.SaveAndReimport();
                updated++;
            }
        }

        // 2. GameplaySfx clips
        foreach (string path in FindAudioFiles(SfxDir))
        {
            AudioImporter importer = AssetImporter.GetAtPath(path) as AudioImporter;
            if (importer == null) continue;
            string name = Path.GetFileNameWithoutExtension(path);

            bool changed;
            if (name.EndsWith("Bed", StringComparison.OrdinalIgnoreCase))
            {
                bool spatialMonoBed = string.Equals(name, "FireBed", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(name, "WaterStreamBed", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(name, "WaterFountainBed", StringComparison.OrdinalIgnoreCase);
                changed = ApplyImporterSettings(
                    importer,
                    forceToMono: spatialMonoBed,
                    loadInBackground: true,
                    loadType: AudioClipLoadType.Streaming,
                    format: AudioCompressionFormat.Vorbis,
                    quality: 0.70f);
            }
            else if (name.IndexOf("Accent", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                changed = ApplyImporterSettings(
                    importer,
                    forceToMono: true,
                    loadInBackground: false,
                    loadType: AudioClipLoadType.CompressedInMemory,
                    format: AudioCompressionFormat.Vorbis,
                    quality: 0.75f);
            }
            else
            {
                bool longStinger = string.Equals(name, "LevelUp", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(name, "QuestComplete", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(name, "Heal", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(name, "PlayerDeath", StringComparison.OrdinalIgnoreCase);
                changed = ApplyImporterSettings(
                    importer,
                    forceToMono: true,
                    loadInBackground: false,
                    loadType: AudioClipLoadType.DecompressOnLoad,
                    format: longStinger ? AudioCompressionFormat.Vorbis : AudioCompressionFormat.PCM,
                    quality: longStinger ? 0.85f : 1.0f);
            }

            if (changed)
            {
                importer.SaveAndReimport();
                updated++;
            }
        }

        // 3. Enemy creature SFX clips: Mono + DecompressOnLoad PCM for zero-latency combat hits
        foreach (string path in FindAudioFiles(EnemyClipDir))
        {
            AudioImporter importer = AssetImporter.GetAtPath(path) as AudioImporter;
            if (importer == null) continue;
            bool changed = ApplyImporterSettings(
                importer,
                forceToMono: true,
                loadInBackground: false,
                loadType: AudioClipLoadType.DecompressOnLoad,
                format: AudioCompressionFormat.PCM,
                quality: 1.0f);
            if (changed)
            {
                importer.SaveAndReimport();
                updated++;
            }
        }

        Debug.Log($"[GameplayAudioAssetWiring] Updated AudioImporter settings on {updated} clip(s).");
    }

    private static bool ApplyImporterSettings(
        AudioImporter importer,
        bool forceToMono,
        bool loadInBackground,
        AudioClipLoadType loadType,
        AudioCompressionFormat format,
        float quality)
    {
        bool changed = false;
        if (importer.forceToMono != forceToMono)
        {
            importer.forceToMono = forceToMono;
            changed = true;
        }
        if (importer.loadInBackground != loadInBackground)
        {
            importer.loadInBackground = loadInBackground;
            changed = true;
        }

        AudioImporterSampleSettings sample = importer.defaultSampleSettings;
        if (sample.loadType != loadType ||
            sample.compressionFormat != format ||
            Mathf.Abs(sample.quality - quality) > 0.01f ||
            sample.sampleRateSetting != AudioSampleRateSetting.PreserveSampleRate)
        {
            sample.loadType = loadType;
            sample.compressionFormat = format;
            sample.quality = quality;
            sample.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
            importer.defaultSampleSettings = sample;
            changed = true;
        }

        return changed;
    }

    private static void WireCatalog()
    {
        GameplayAudioCatalog catalog = AssetDatabase.LoadAssetAtPath<GameplayAudioCatalog>(CatalogPath);
        if (catalog == null)
            throw new InvalidOperationException($"Catalog not found at {CatalogPath}");

        // Mixer groups
        AudioMixer mixer = AssetDatabase.LoadAssetAtPath<AudioMixer>(MixerPath);
        if (mixer != null)
        {
            catalog.CombatMixerGroup = FindMixerGroup(mixer, "Combat") ?? catalog.CombatMixerGroup;
            catalog.FoleyMixerGroup = FindMixerGroup(mixer, "Foley") ?? catalog.FoleyMixerGroup;
            catalog.AmbienceMixerGroup = FindMixerGroup(mixer, "Ambience") ?? catalog.AmbienceMixerGroup;
            AudioMixerGroup master = FindMixerGroup(mixer, "Master");
            catalog.MusicMixerGroup = FindMixerGroup(mixer, "Music") ?? master;
            catalog.UiMixerGroup = FindMixerGroup(mixer, "UI") ?? master;
        }

        // Footsteps
        catalog.Footsteps = LoadClipSeries(SfxDir, "Footstep", 1, 9);
        catalog.GrassFootsteps = LoadClipSeries(SfxDir, "GrassFootstep", 1, 5);
        catalog.StoneFootsteps = LoadClipSeries(SfxDir, "StoneFootstep", 1, 5);
        catalog.DirtFootsteps = LoadClipSeries(SfxDir, "DirtFootstep", 1, 5);
        catalog.WoodFootsteps = LoadClipSeries(SfxDir, "WoodFootstep", 1, 5);
        catalog.WaterFootsteps = LoadClipSeries(SfxDir, "WaterFootstep", 1, 5);

        // Combat
        catalog.Attack = LoadClip(SfxDir, "BladeSwing.wav");
        catalog.ImpactFlesh = LoadClip(SfxDir, "ImpactFlesh.wav");
        catalog.ImpactMetal = LoadClip(SfxDir, "ImpactMetal.wav");
        catalog.ImpactWood = LoadClip(SfxDir, "ImpactWood.wav");
        catalog.Hurt = LoadClip(SfxDir, "Hurt.wav");
        catalog.Dodge = LoadClip(SfxDir, "Dodge.wav");
        catalog.Guard = LoadClip(SfxDir, "Guard.wav");
        catalog.Heal = LoadClip(SfxDir, "Heal.wav");
        catalog.PlayerDeath = LoadClip(SfxDir, "PlayerDeath.wav");
        catalog.GuardianTelegraph = LoadClip(SfxDir, "GuardianTelegraph.wav");

        // Movement Foley
        catalog.Jump = LoadClip(SfxDir, "Jump.wav");
        catalog.Land = LoadClip(SfxDir, "Land.wav");

        // World & Progression
        catalog.Gather = LoadClip(SfxDir, "Gather.wav");
        catalog.Loot = LoadClip(SfxDir, "Loot.wav");
        catalog.QuestAccept = LoadClip(SfxDir, "QuestAccept.wav");
        catalog.QuestComplete = LoadClip(SfxDir, "QuestComplete.wav");
        catalog.LevelUp = LoadClip(SfxDir, "LevelUp.wav");
        catalog.Equip = LoadClip(SfxDir, "Equip.wav");

        // User Interface
        catalog.UiHover = LoadClip(SfxDir, "UiHover.wav");
        catalog.UiClick = LoadClip(SfxDir, "UiClick.wav");
        catalog.UiConfirm = LoadClip(SfxDir, "UiConfirm.wav");
        catalog.UiCancel = LoadClip(SfxDir, "UiCancel.wav");
        catalog.UiMenuOpen = LoadClip(SfxDir, "UiMenuOpen.wav");
        catalog.UiMenuClose = LoadClip(SfxDir, "UiMenuClose.wav");
        catalog.UiTabSwitch = LoadClip(SfxDir, "UiTabSwitch.wav");
        catalog.UiError = LoadClip(SfxDir, "UiError.wav");
        catalog.ChatNotify = LoadClip(SfxDir, "ChatNotify.wav");

        // Ambience
        catalog.DayBed = LoadClip(SfxDir, "MeadowBed.wav");
        catalog.DayBirdAccents = LoadClipSeries(SfxDir, "BirdAccent", 1, 3);
        catalog.NightBed = LoadClip(SfxDir, "NightBed.wav");
        catalog.NightAccents = new[] { LoadClip(SfxDir, "NightAccent01.wav") };
        catalog.HauntedBed = LoadClip(SfxDir, "HauntedBed.wav");
        catalog.WaterStreamBed = LoadClip(SfxDir, "WaterStreamBed.wav");
        catalog.WaterFountainBed = LoadClip(SfxDir, "WaterFountainBed.wav");

        // BGM
        catalog.BgmTitle = LoadClip(BgmDir, "BgmTitle.ogg");
        catalog.BgmTownDay = LoadClip(BgmDir, "BgmTownDay.ogg");
        catalog.BgmTownNight = LoadClip(BgmDir, "BgmTownNight.ogg");
        catalog.BgmField = LoadClip(BgmDir, "BgmField.ogg");
        catalog.BgmCombat = LoadClip(BgmDir, "BgmCombat.ogg");
        catalog.BgmHaunted = LoadClip(BgmDir, "BgmHaunted.ogg");

        EditorUtility.SetDirty(catalog);
        Debug.Log("[GameplayAudioAssetWiring] Wired GameplayAudioCatalog with all SFX, Ambience, and BGM clips.");
    }

    private static void WireSurfaceCatalog()
    {
        GameplayAudioSurfaceCatalog surfaceCatalog = AssetDatabase.LoadAssetAtPath<GameplayAudioSurfaceCatalog>(SurfaceCatalogPath);
        if (surfaceCatalog == null)
            throw new InvalidOperationException($"SurfaceCatalog not found at {SurfaceCatalogPath}");

        (string path, GameplayAudioFootstepSurface surface)[] terrainSpecs =
        {
            // StarterTown main terrain (InfillTerrain) & art pass layers
            ("Assets/_Client/Scenes/StarterTown/Generated/QualityPass/TownCobble.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/TownCobble.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/OrganicTown/ExposedBedrock.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Path_Dust.terrainlayer", GameplayAudioFootstepSurface.Dirt),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Cliff_Stone.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/River_Pebbles.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Grass_Sage.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Grass_Dry.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Terrain/Forest_Loam.terrainlayer", GameplayAudioFootstepSurface.Leaves),

            // StarterTown DenseForest & SharedEnvironment terrain layers
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Forest/TL_Grass_Base_01a_Starter_DenseForest.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Forest/TL_Dirt_Base_01a_Starter_DenseForest.terrainlayer", GameplayAudioFootstepSurface.Dirt),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Forest/TL_Rock_Ground_01a_Starter_DenseForest.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Terrain/TL_Grass_Base_01a_Starter.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Terrain/TL_Dirt_Base_01a_Starter.terrainlayer", GameplayAudioFootstepSurface.Dirt),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Terrain/TL_Rock_Ground_01a_Starter.terrainlayer", GameplayAudioFootstepSurface.Stone),

            // Grassland & shared environment terrain layers
            ("Assets/_Shared/Environment/Road/Road.terrainlayer", GameplayAudioFootstepSurface.Dirt),
            ("Assets/_Shared/Environment/Rock/Rock.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Shared/Environment/Grass/Grass.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Shared/Environment/Dirt/Dirt.terrainlayer", GameplayAudioFootstepSurface.Leaves),
            ("Assets/_Shared/Terrain/Generated/Layer_Grass.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Shared/Terrain/Generated/Layer_Rock.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Shared/Terrain/Generated/Layer_Sand.terrainlayer", GameplayAudioFootstepSurface.Dirt),

            // AdventureTrailWorld & HauntedVillage terrain layers
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Grass_Base_01a.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Dirt_Base_01a.terrainlayer", GameplayAudioFootstepSurface.Dirt),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Mud_01a.terrainlayer", GameplayAudioFootstepSurface.Grass),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Swampy_Water_01a.terrainlayer", GameplayAudioFootstepSurface.Water),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Rock_Ground_01a.terrainlayer", GameplayAudioFootstepSurface.Stone),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/TL_Rocky_01a.terrainlayer", GameplayAudioFootstepSurface.Stone),
        };

        var terrainBindings = new List<GameplayAudioSurfaceCatalog.TerrainLayerBinding>(terrainSpecs.Length);
        foreach ((string path, GameplayAudioFootstepSurface surface) in terrainSpecs)
        {
            TerrainLayer layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(path);
            if (layer == null)
            {
                Debug.LogWarning($"[GameplayAudioAssetWiring] Skipped missing TerrainLayer: {path}");
                continue;
            }

            terrainBindings.Add(new GameplayAudioSurfaceCatalog.TerrainLayerBinding
            {
                TerrainLayer = layer,
                Surface = surface,
            });
        }

        (string path, GameplayAudioFootstepSurface surface)[] materialSpecs =
        {
            // Wooden bridges, timber floors, stairs & decks
            ("Assets/_Client/Art/EnterableTownhouse20260928/Materials/TH_TimberWarm.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Art/EnterableTownhouse20260928/Materials/TH_TimberDark.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/Bridge_Oak.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Materials/Bridge_WeatheredWood.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Materials/Town_Dark_Timber.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Detail/Materials/TownDetail_Prop_Wood.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Detail/Materials/TownDetail_Timber.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/ImportedPlacement/HT_wood_dark_Placement.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Materials/M_Wood_Stairs_VillageWarm.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Materials/M_Stairs_Below_VillageWarm.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Materials/M_Woodcut_VillageWarm.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/HumanScale/Materials/HT_wood_HumanScale.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/HumanScale/Materials/HT_wood_dark_HumanScale.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Scenes/StarterTown/Generated/HumanScale/Materials/HT_wood_light_HumanScale.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Art/HillsideTown/Materials/HT_wood.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Art/HillsideTown/Materials/HT_wood_dark.mat", GameplayAudioFootstepSurface.Wood),
            ("Assets/_Client/Art/HillsideTown/Materials/HT_wood_light.mat", GameplayAudioFootstepSurface.Wood),

            // Stone plazas, cobblestone tiles, foundations & rocks
            ("Assets/_Client/Art/EnterableTownhouse20260928/Materials/TH_Stone.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/PlazaLayout20260929/Plaza_Stone_0.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/PlazaLayout20260929/Plaza_Stone_1.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/PlazaLayout20260929/Plaza_Stone_2.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Materials/Town_Plaza_Stone.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/Trail_Limestone.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/QualityPass/Materials/Cliff_Fine_Granite.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/OrganicTown/WeatheredGraniteCliff.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/Buildings/StarterStoneFoundation.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Detail/Materials/TownDetail_Prop_Stone.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/HumanScale/Materials/HT_stone_HumanScale.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/HumanScale/Materials/HT_stone_dark_HumanScale.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/TownV2/Materials/V2_Limestone_Foundation.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/OrganicTown/Walls/Materials/Organic_Limestone_Masonry.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Detail/Materials/TownDetail_Limestone.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Materials/M_Rock_03.mat", GameplayAudioFootstepSurface.Stone),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Materials/M_Rock_06.mat", GameplayAudioFootstepSurface.Stone),

            // Grass, dirt paths & soil surfaces
            ("Assets/_Client/Scenes/StarterTown/SharedEnvironment/ArtPass/Materials/Distant_Mountain_Grass.mat", GameplayAudioFootstepSurface.Grass),
            ("Assets/_Client/Scenes/StarterTown/Generated/OrganicTown/Garden_Cultivated_Soil.mat", GameplayAudioFootstepSurface.Dirt),
            ("Assets/_Client/Art/HillsideTown/Materials/HT_soil.mat", GameplayAudioFootstepSurface.Dirt),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Materials/M_Dirt.mat", GameplayAudioFootstepSurface.Dirt),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Meshes/Materials/MI_Dirt.mat", GameplayAudioFootstepSurface.Dirt),
            ("Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Meshes/Props/Materials/MI_Dirt.mat", GameplayAudioFootstepSurface.Dirt),

            // Water surfaces (creek, pond, town fountain)
            ("Assets/_Client/Scenes/StarterTown/Generated/QualityPass/Materials/Creek.mat", GameplayAudioFootstepSurface.Water),
            ("Assets/_Client/Scenes/StarterTown/Generated/Town/Detail/Materials/TownDetail_Fountain_Water.mat", GameplayAudioFootstepSurface.Water),
        };

        var materialBindings = new List<GameplayAudioSurfaceCatalog.MaterialBinding>(materialSpecs.Length);
        foreach ((string path, GameplayAudioFootstepSurface surface) in materialSpecs)
        {
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                Debug.LogWarning($"[GameplayAudioAssetWiring] Skipped missing Material: {path}");
                continue;
            }

            materialBindings.Add(new GameplayAudioSurfaceCatalog.MaterialBinding
            {
                Material = mat,
                Surface = surface,
            });
        }

        surfaceCatalog.TerrainLayers = terrainBindings.ToArray();
        surfaceCatalog.Materials = materialBindings.ToArray();
        EditorUtility.SetDirty(surfaceCatalog);
        Debug.Log($"[GameplayAudioAssetWiring] Wired GameplayAudioSurfaceCatalog ({terrainBindings.Count} TerrainLayers, {materialBindings.Count} Materials).");
    }

    private static void WireSceneProfiles()
    {
        GameplayAudioSceneProfile profile = AssetDatabase.LoadAssetAtPath<GameplayAudioSceneProfile>(SceneProfilePath);
        if (profile == null)
            throw new InvalidOperationException($"SceneProfile not found at {SceneProfilePath}");

        AudioClip meadowBed = LoadClip(SfxDir, "MeadowBed.wav");
        AudioClip hauntedBed = LoadClip(SfxDir, "HauntedBed.wav");
        AudioClip[] birds = LoadClipSeries(SfxDir, "BirdAccent", 1, 3);
        AudioClip[] nightAccents = { LoadClip(SfxDir, "NightAccent01.wav") };

        List<GameplayAudioSceneProfile.SceneProfile> scenes = profile.Scenes != null
            ? new List<GameplayAudioSceneProfile.SceneProfile>(profile.Scenes)
            : new List<GameplayAudioSceneProfile.SceneProfile>();

        // Preserve StarterTown houses untouched while updating balanced ambience levels
        GameplayAudioSceneProfile.SceneProfile starterTown = scenes.Find(s => s != null && s.SceneName == "StarterTown");
        if (starterTown != null && starterTown.Ambience != null)
        {
            starterTown.Ambience.BedClip = meadowBed;
            starterTown.Ambience.Level = 0.36f;
            starterTown.Ambience.BackgroundFadeIndoors = 0.35f;
            starterTown.Ambience.BirdLevel = 0.34f;
            starterTown.Ambience.BirdAccents = birds;
        }

        UpsertSceneAmbience(scenes, "Grassland", meadowBed, 0.40f, 0.45f, 0.38f, birds);
        UpsertSceneAmbience(scenes, "AdventureTrailWorld", meadowBed, 0.38f, 0.45f, 0.36f, birds);
        UpsertSceneAmbience(scenes, "HauntedVillage", hauntedBed, 0.42f, 0.45f, 0.28f, nightAccents);

        profile.Scenes = scenes.ToArray();
        EditorUtility.SetDirty(profile);
        Debug.Log($"[GameplayAudioAssetWiring] Updated GameplayAudioSceneProfile ({scenes.Count} scenes).");
    }

    private static void UpsertSceneAmbience(
        List<GameplayAudioSceneProfile.SceneProfile> scenes,
        string sceneName,
        AudioClip bedClip,
        float level,
        float indoorsFade,
        float accentLevel,
        AudioClip[] accents)
    {
        GameplayAudioSceneProfile.SceneProfile existing = scenes.Find(s => s != null && s.SceneName == sceneName);
        if (existing == null)
        {
            existing = new GameplayAudioSceneProfile.SceneProfile
            {
                SceneName = sceneName,
                Houses = Array.Empty<GameplayAudioSceneProfile.HouseAnchor>(),
                Ambience = new GameplayAudioSceneProfile.Ambience(),
            };
            scenes.Add(existing);
        }

        existing.Ambience ??= new GameplayAudioSceneProfile.Ambience();
        existing.Ambience.BedClip = bedClip;
        existing.Ambience.Level = level;
        existing.Ambience.BackgroundFadeIndoors = indoorsFade;
        existing.Ambience.BirdLevel = accentLevel;
        existing.Ambience.BirdAccents = accents;
    }

    private static void TuneEnemyAudioProfiles()
    {
        string[] profiles =
        {
            $"{EnemyProfileDir}/StarterTownHornRabbitAudio.asset",
            $"{EnemyProfileDir}/StarterTownSlimeAudio.asset",
            $"{EnemyProfileDir}/StarterTownWildBoarAudio.asset",
        };

        foreach (string path in profiles)
        {
            EnemyCreatureAudioProfile asset = AssetDatabase.LoadAssetAtPath<EnemyCreatureAudioProfile>(path);
            if (asset == null)
                continue;
            asset.SpawnVolume = 0.30f;
            asset.AttackVolume = 0.62f;
            asset.HurtVolume = 0.54f;
            asset.DeathVolume = 0.68f;
            EditorUtility.SetDirty(asset);
        }

        Debug.Log("[GameplayAudioAssetWiring] Tuned EnemyCreatureAudioProfile volumes for remastered -18.5 dBFS clips.");
    }

    private static AudioMixerGroup FindMixerGroup(AudioMixer mixer, string name)
    {
        AudioMixerGroup[] matches = mixer.FindMatchingGroups(name);
        return matches != null && matches.Length > 0 ? matches[0] : null;
    }

    private static AudioClip LoadClip(string dir, string fileName)
    {
        string fullPath = $"{dir}/{fileName}";
        AudioClip clip = AssetDatabase.LoadAssetAtPath<AudioClip>(fullPath);
        if (clip == null)
            throw new InvalidOperationException($"Missing expected AudioClip at {fullPath}");
        return clip;
    }

    private static AudioClip[] LoadClipSeries(string dir, string prefix, int startIndex, int endIndex)
    {
        var list = new List<AudioClip>(endIndex - startIndex + 1);
        for (int i = startIndex; i <= endIndex; i++)
            list.Add(LoadClip(dir, $"{prefix}{i:00}.wav"));
        return list.ToArray();
    }

    private static IEnumerable<string> FindAudioFiles(string folder)
    {
        string[] guids = AssetDatabase.FindAssets("t:AudioClip", new[] { folder });
        foreach (string guid in guids)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(path))
                yield return path;
        }
    }
}
