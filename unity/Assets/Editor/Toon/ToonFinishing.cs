using System;
using UnityEditor;
using UnityEngine;

// Called only while creating a new material, with the original source name.
internal static class ToonFinishing
{
    private const string RampPath = "Assets/_zProject/Shaders/ToonRamp.png";

    internal static void ConfigureCharacter(Material material, string sourceName)
    {
        Texture2D ramp = AssetDatabase.LoadAssetAtPath<Texture2D>(RampPath);
        if (!ramp) throw new InvalidOperationException("Missing toon ramp: " + RampPath);
        material.SetTexture("_RampMap", ramp);
        material.SetFloat("_RampStrength", 1f);
        // Skin also covers non-face areas on Unity-Chan.
        bool face = sourceName.EndsWith("_Head", StringComparison.OrdinalIgnoreCase) || sourceName.IndexOf("Face", StringComparison.OrdinalIgnoreCase) >= 0;
        material.SetFloat("_FaceNormalBlend", face ? 0.25f : 0f);
        material.SetFloat("_HairHighlight", sourceName.IndexOf("Hair", StringComparison.OrdinalIgnoreCase) >= 0 ? 1f : 0f);
    }
}
