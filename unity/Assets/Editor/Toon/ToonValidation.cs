using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
internal static class ToonValidation
{
    public static void Run()
    {
        var cameraObject = new GameObject("Toon validation camera");
        var camera = cameraObject.AddComponent<Camera>();
        camera.targetTexture = new RenderTexture(64, 64, 24);
        camera.Render();
        Debug.Log("TOON PIPELINE " + RenderPipelineManager.currentPipeline);
        foreach (string name in new[] { "Custom/ToonLit", "Custom/ToonEnvironment", "Custom/ToonTerrain" })
        {
            Shader shader = Shader.Find(name);
            if (!shader) { Debug.LogError("TOON VALIDATION missing: " + name); continue; }
            var data = ShaderUtil.GetShaderData(shader);
            var material = new Material(shader);
            Debug.Log("TOON DATA " + name + " active=" + data.ActiveSubshaderIndex + " passes=" + material.passCount);
            for (int pass = 0; pass < material.passCount; pass++)
                Debug.Log("TOON VALIDATION " + name + " pass " + material.GetPassName(pass) + ": " + material.SetPass(pass));
            foreach (string keyword in new[] { "_ADDITIONAL_LIGHTS", "_CLUSTER_LIGHT_LOOP" })
            {
                material.EnableKeyword(keyword);
                Debug.Log("TOON VARIANT " + name + " " + keyword + ": " + material.SetPass(0));
                material.DisableKeyword(keyword);
            }
            foreach (var message in ShaderUtil.GetShaderMessages(shader))
                Debug.LogWarning("TOON MESSAGE " + name + ": " + message.message);
            Object.DestroyImmediate(material);
        }
        foreach (string folder in new[] { "Assets/_zProject/Materials/ConvertedToon", "Assets/_zProject/Materials/ConvertedCreatures" })
        {
            int count = 0, validRamp = 0, faces = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:Material", new[] { folder }))
            {
                string materialPath = AssetDatabase.GUIDToAssetPath(guid);
                if (!System.IO.Path.GetFileNameWithoutExtension(materialPath).EndsWith("_Character")) continue;
                Material mat = AssetDatabase.LoadAssetAtPath<Material>(materialPath); count++;
                if (mat.GetTexture("_RampMap") && mat.GetFloat("_RampStrength") > 0 && mat.GetColor("_RimColor").maxColorComponent > 0) validRamp++;
                if (mat.GetFloat("_FaceNormalBlend") > 0) { faces++; Debug.Log("TOON FACE " + materialPath + " " + mat.GetFloat("_FaceNormalBlend")); }
            }
            Debug.Log("TOON RAMP " + folder + " materials=" + count + " valid=" + validRamp + " faces=" + faces);
        }
        var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>("Assets/_zProject/Resources/ToonWorldProfile.asset");
        Debug.Log("TOON PROFILE components=" + (profile ? profile.components.Count : -1) + " missing=" + (profile ? profile.components.FindAll(c => !c).Count : -1));
        Object.DestroyImmediate(camera.targetTexture);
        Object.DestroyImmediate(cameraObject);
        foreach (string path in new[] { "Assets/_Client/Scenes/StarterTown/StarterTown.unity", "Assets/_Client/Scenes/AdventureTrailWorld.unity", "Assets/_Client/Scenes/Grassland.unity" })
        {
            var scene = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(path, UnityEditor.SceneManagement.OpenSceneMode.Single);
            int renderers = 0, toonSlots = 0, nullSlots = 0;
            foreach (var root in scene.GetRootGameObjects()) foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                renderers++;
                foreach (var material in renderer.sharedMaterials)
                {
                    if (!material) nullSlots++;
                    else if (AssetDatabase.GetAssetPath(material).StartsWith("Assets/_zProject/Materials/ConvertedToon/")) toonSlots++;
                }
            }
            foreach (var root in scene.GetRootGameObjects()) foreach (var terrain in root.GetComponentsInChildren<Terrain>(true))
                Debug.Log("TOON TERRAIN " + path + " material=" + (terrain.materialTemplate ? AssetDatabase.GetAssetPath(terrain.materialTemplate) : "null") + " shader=" + (terrain.materialTemplate && terrain.materialTemplate.shader ? terrain.materialTemplate.shader.name : "null"));
            Debug.Log("TOON SCENE " + path + " loaded=" + scene.isLoaded + " renderers=" + renderers + " convertedSlots=" + toonSlots + " nullSlots=" + nullSlots);
        }
        foreach (string path in new[] { "Assets/_Shared/Prefab/Capsule.prefab", "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownHornRabbit.prefab", "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab", "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownWildBoar.prefab" })
        {
            var root = PrefabUtility.LoadPrefabContents(path); int toon = 0, other = 0;
            try { foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true)) foreach (var material in renderer.sharedMaterials) { if (material && material.shader && material.shader.name == "Custom/ToonLit") toon++; else other++; } }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            Debug.Log("TOON PREFAB CHECK " + path + " toonSlots=" + toon + " otherSlots=" + other);
        }

    }
}
