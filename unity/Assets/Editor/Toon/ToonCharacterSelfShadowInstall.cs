using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;

public static class ToonCharacterSelfShadowInstall
{
    private const string PcRendererPath = "Assets/_zProject/Settings/PC_Renderer.asset";

    public static void Install()
    {
        var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(PcRendererPath);
        if (!rendererData)
            throw new InvalidOperationException("Missing renderer asset: " + PcRendererPath);

        foreach (ScriptableRendererFeature existing in rendererData.rendererFeatures)
        {
            if (existing is ToonCharacterSelfShadowFeature)
            {
                existing.SetActive(true);
                EditorUtility.SetDirty(rendererData);
                AssetDatabase.SaveAssets();
                Debug.Log("TOON SELF SHADOW feature already installed on " + PcRendererPath);
                return;
            }
        }

        var feature = ScriptableObject.CreateInstance<ToonCharacterSelfShadowFeature>();
        feature.name = nameof(ToonCharacterSelfShadowFeature);
        AssetDatabase.AddObjectToAsset(feature, rendererData);
        if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out long localId))
            throw new InvalidOperationException("Failed to resolve local identifier for ToonCharacterSelfShadowFeature");

        var serialized = new SerializedObject(rendererData);
        serialized.Update();
        SerializedProperty features = serialized.FindProperty("m_RendererFeatures");
        SerializedProperty map = serialized.FindProperty("m_RendererFeatureMap");
        if (features == null || map == null)
            throw new InvalidOperationException("Missing m_RendererFeatures or m_RendererFeatureMap on " + PcRendererPath);

        int index = features.arraySize;
        features.arraySize++;
        features.GetArrayElementAtIndex(index).objectReferenceValue = feature;

        int mapIndex = map.arraySize;
        map.arraySize++;
        map.GetArrayElementAtIndex(mapIndex).longValue = localId;

        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(feature);
        EditorUtility.SetDirty(rendererData);
        AssetDatabase.SaveAssets();
        rendererData.SetDirty();
        Debug.Log("TOON SELF SHADOW installed on " + PcRendererPath + " localId=" + localId);
    }
}
