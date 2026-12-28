using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

#if !UNITY_SERVER
public sealed class ToonCharacterSelfShadowTests
{
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Call(ToonFaceHeadDirection c, string method) =>
        typeof(ToonFaceHeadDirection).GetMethod(method, Flags).Invoke(c, null);

    private static bool TryGetFocusCenter(Vector3 cameraPosition, out Vector3 center)
    {
        object[] args = { cameraPosition, default(Vector3) };
        bool result = (bool)typeof(ToonFaceHeadDirection)
            .GetMethod("TryGetFocusCenter", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, args);
        center = (Vector3)args[1];
        return result;
    }

    [Test]
    public void RendererAssetsHaveSelfShadowOnlyOnPcRenderer()
    {
        var pcRenderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Assets/_zProject/Settings/PC_Renderer.asset");
        var mobileRenderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Assets/_zProject/Settings/Mobile_Renderer.asset");
        Assert.That(pcRenderer, Is.Not.Null);
        Assert.That(mobileRenderer, Is.Not.Null);

        var pcFeature = pcRenderer.rendererFeatures.OfType<ToonCharacterSelfShadowFeature>().FirstOrDefault();
        Assert.That(pcFeature, Is.Not.Null);
        Assert.That(pcFeature.isActive, Is.True);
        Assert.That(mobileRenderer.rendererFeatures.OfType<ToonCharacterSelfShadowFeature>().Any(), Is.False);
    }

    [Test]
    public void ToonLitShaderHasCharacterSelfShadowPassAndProperty()
    {
        Shader shader = Shader.Find("Custom/ToonLit");
        Assert.That(shader, Is.Not.Null);
        Assert.That(shader.FindPropertyIndex("_SelfShadowStrength"), Is.GreaterThanOrEqualTo(0));
        ShaderMessage[] messages = ShaderUtil.GetShaderMessages(shader);
        Assert.That(messages.Any(m => m.severity == ShaderCompilerMessageSeverity.Error), Is.False);

        var mat = new Material(shader) { hideFlags = HideFlags.DontSave };
        try
        {
            Assert.That(mat.FindPass("CharacterSelfShadow"), Is.GreaterThanOrEqualTo(0));
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(mat);
        }
    }

    [Test]
    public void RenderingSetsGlobalSelfShadowStateAndDisableClearsIt()
    {
        var pcRenderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Assets/_zProject/Settings/PC_Renderer.asset");
        var feature = pcRenderer.rendererFeatures.OfType<ToonCharacterSelfShadowFeature>().FirstOrDefault();
        Assert.That(feature, Is.Not.Null);

        bool originalFeatureActive = feature.isActive;
        int originalQuality = QualitySettings.GetQualityLevel();
        int pcQuality = Array.IndexOf(QualitySettings.names, "PC");
        if (pcQuality >= 0)
            QualitySettings.SetQualityLevel(pcQuality, false);

        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        var root = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
        var lightGo = new GameObject("SelfShadowTestLight");
        var camGo = new GameObject("SelfShadowTestCamera");
        var rt = new RenderTexture(256, 256, 24);
        ToonFaceHeadDirection headDir = root.GetComponent<ToonFaceHeadDirection>();

        try
        {
            foreach (var b in root.GetComponentsInChildren<MonoBehaviour>(true))
                b.enabled = false;
            root.transform.position = Vector3.zero;
            Call(headDir, "OnEnable");

            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1f;
            lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

            var cam = camGo.AddComponent<Camera>();
            cam.transform.position = new Vector3(0f, 1.4f, 2.5f);
            cam.transform.LookAt(new Vector3(0f, 1.2f, 0f));
            cam.targetTexture = rt;

            feature.SetActive(true);
            cam.Render();

            Vector4 paramsOn = Shader.GetGlobalVector("_CharacterSelfShadowParams");
            Assert.That(paramsOn.x, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(paramsOn.y, Is.GreaterThan(0f));
            Assert.That(Shader.GetGlobalTexture("_CharacterSelfShadowMap"), Is.Not.Null);

            Matrix4x4 shadowMatrix = Shader.GetGlobalMatrix("_CharacterSelfShadowMatrix");
            Vector3 chestWorld = root.transform.position + new Vector3(0f, 1.1f, 0f);
            Vector4 shadowCoord = shadowMatrix * new Vector4(chestWorld.x, chestWorld.y, chestWorld.z, 1f);
            shadowCoord /= Mathf.Max(shadowCoord.w, 1e-5f);
            Assert.That(shadowCoord.x, Is.InRange(0.05f, 0.95f));
            Assert.That(shadowCoord.y, Is.InRange(0.05f, 0.95f));
            Assert.That(shadowCoord.z, Is.InRange(0.05f, 0.95f));

            feature.SetActive(false);
            cam.Render();
            Vector4 paramsOff = Shader.GetGlobalVector("_CharacterSelfShadowParams");
            Assert.That(paramsOff, Is.EqualTo(Vector4.zero));
        }
        finally
        {
            feature.SetActive(originalFeatureActive);
            if (originalQuality >= 0)
                QualitySettings.SetQualityLevel(originalQuality, false);
            if (headDir)
                Call(headDir, "OnDisable");
            UnityEngine.Object.DestroyImmediate(camGo);
            UnityEngine.Object.DestroyImmediate(lightGo);
            UnityEngine.Object.DestroyImmediate(root);
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
        }
    }

    [Test]
    public void TryGetFocusCenterSelectsClosestEnabledCharacter()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        var nearGo = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
        var farGo = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
        ToonFaceHeadDirection nearHead = nearGo.GetComponent<ToonFaceHeadDirection>();
        ToonFaceHeadDirection farHead = farGo.GetComponent<ToonFaceHeadDirection>();
        try
        {
            foreach (var b in nearGo.GetComponentsInChildren<MonoBehaviour>(true)) b.enabled = false;
            foreach (var b in farGo.GetComponentsInChildren<MonoBehaviour>(true)) b.enabled = false;
            nearGo.transform.position = new Vector3(1f, 0f, 0f);
            farGo.transform.position = new Vector3(20f, 0f, 0f);

            Call(nearHead, "OnEnable");
            Call(farHead, "OnEnable");

            Assert.That(TryGetFocusCenter(Vector3.zero, out Vector3 center), Is.True);
            Assert.That(Mathf.Abs(center.x - 1f), Is.LessThan(0.5f));

            Call(nearHead, "OnDisable");
            Assert.That(TryGetFocusCenter(Vector3.zero, out Vector3 farCenter), Is.True);
            Assert.That(Mathf.Abs(farCenter.x - 20f), Is.LessThan(0.5f));

            Call(farHead, "OnDisable");
            Assert.That(TryGetFocusCenter(Vector3.zero, out _), Is.False);
        }
        finally
        {
            if (nearHead) Call(nearHead, "OnDisable");
            if (farHead) Call(farHead, "OnDisable");
            UnityEngine.Object.DestroyImmediate(nearGo);
            UnityEngine.Object.DestroyImmediate(farGo);
        }
    }
}
#endif

#if UNITY_SERVER
public sealed class ToonCharacterSelfShadowServerTests
{
    [Test]
    public void ServerUsesStubFeatureWithoutRenderPass()
    {
        var feature = ScriptableObject.CreateInstance<ToonCharacterSelfShadowFeature>();
        try
        {
            feature.Create();
            Assert.That(typeof(ToonCharacterSelfShadowFeature).GetNestedType("CharacterSelfShadowPass", BindingFlags.NonPublic), Is.Null);
            Assert.That(typeof(ToonFaceHeadDirection).GetMethod("TryGetFocusCenter", BindingFlags.Static | BindingFlags.NonPublic), Is.Null);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(feature);
        }
    }
}
#endif
