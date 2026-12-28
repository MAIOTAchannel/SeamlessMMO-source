using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
internal static class ToonVolumeProfileBuilder
{
    public static void Create()
    {
        const string path = "Assets/_zProject/Resources/ToonWorldProfile.asset";
        var existing = AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
        if (existing && existing.components.Exists(component => component != null)) { Debug.LogError("Profile already contains components: " + path); return; }
        var profile = existing ? existing : ScriptableObject.CreateInstance<VolumeProfile>();
        if (!existing) AssetDatabase.CreateAsset(profile, path);
        profile.components.Clear();
        var bloom = profile.Add<Bloom>(true); bloom.threshold.Override(1.0f); bloom.intensity.Override(0.45f);
        var tone = profile.Add<Tonemapping>(true); tone.mode.Override(TonemappingMode.Neutral);
        var color = profile.Add<ColorAdjustments>(true); color.colorFilter.Override(new Color(0.88f, 0.92f, 1f)); color.saturation.Override(12f);
        var dof = profile.Add<DepthOfField>(true); dof.mode.Override(DepthOfFieldMode.Gaussian); dof.gaussianStart.Override(18f); dof.gaussianEnd.Override(60f); dof.gaussianMaxRadius.Override(0.5f);
        var vignette = profile.Add<Vignette>(true); vignette.intensity.Override(0.15f); vignette.smoothness.Override(0.4f);
        foreach (var component in profile.components) AssetDatabase.AddObjectToAsset(component, profile);
        EditorUtility.SetDirty(profile);
        AssetDatabase.SaveAssetIfDirty(profile);
    }
}
