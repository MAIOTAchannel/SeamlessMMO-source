using System;
using UnityEngine;

/// <summary>足音に使う表面種別。文字列やマテリアル名の推測には使わない。</summary>
public enum GameplayAudioFootstepSurface
{
    Default,
    Grass,
    Stone,
    Wood,
    Leaves,
    Water,
    Dirt,
}

/// <summary>TerrainLayer と Material の明示参照から足音表面を解決する Resources カタログ。</summary>
[CreateAssetMenu(fileName = "GameplayAudioSurfaceCatalog", menuName = "SeamlessMMO/Audio/Gameplay Audio Surface Catalog")]
public sealed class GameplayAudioSurfaceCatalog : ScriptableObject
{
    public const string ResourcePath = "GameplayAudioSurfaceCatalog";

    [Serializable]
    public struct TerrainLayerBinding
    {
        public TerrainLayer TerrainLayer;
        public GameplayAudioFootstepSurface Surface;
    }

    [Serializable]
    public struct MaterialBinding
    {
        public Material Material;
        public GameplayAudioFootstepSurface Surface;
    }

    [Tooltip("TerrainData.terrainLayers の直接参照だけを解決する。")]
    public TerrainLayerBinding[] TerrainLayers;

    [Tooltip("Renderer.sharedMaterial の直接参照だけを解決する。")]
    public MaterialBinding[] Materials;

    public GameplayAudioFootstepSurface ResolveTerrainLayer(TerrainLayer terrainLayer)
    {
        if (terrainLayer == null || TerrainLayers == null)
            return GameplayAudioFootstepSurface.Default;
        for (int index = 0; index < TerrainLayers.Length; index++)
            if (TerrainLayers[index].TerrainLayer == terrainLayer)
                return TerrainLayers[index].Surface;
        return GameplayAudioFootstepSurface.Default;
    }

    public GameplayAudioFootstepSurface ResolveMaterial(Material material)
    {
        if (material == null || Materials == null)
            return GameplayAudioFootstepSurface.Default;
        for (int index = 0; index < Materials.Length; index++)
            if (Materials[index].Material == material)
                return Materials[index].Surface;
        return GameplayAudioFootstepSurface.Default;
    }

    public static GameplayAudioSurfaceCatalog Load() => Resources.Load<GameplayAudioSurfaceCatalog>(ResourcePath);
}
