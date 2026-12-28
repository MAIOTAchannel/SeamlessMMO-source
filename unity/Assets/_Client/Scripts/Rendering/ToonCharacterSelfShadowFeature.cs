using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if !UNITY_SERVER
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#endif

public sealed class ToonCharacterSelfShadowFeature : ScriptableRendererFeature
{
    [Serializable]
    public sealed class Settings
    {
        public LayerMask characterLayers = ~0;
        [Range(256, 2048)] public int resolution = 1024;
        [Min(0.5f)] public float halfExtent = 2.2f;
        [Min(2f)] public float depthRange = 16f;
        [Range(1f, 89f)] public float maxElevationDegrees = 55f;
        [Range(0f, 6f)] public float depthBias = 2f;
        [Range(0f, 6f)] public float normalBias = 2.5f;
        [Range(0f, 3f)] public float pcfSpread = 1.25f;
    }

    [SerializeField] private Settings settings = new Settings();

#if !UNITY_SERVER
    private static readonly int CharacterSelfShadowMapId = Shader.PropertyToID("_CharacterSelfShadowMap");
    private static readonly int WorldToSelfShadowId = Shader.PropertyToID("_CharacterSelfShadowMatrix");
    private static readonly int SelfShadowParamsId = Shader.PropertyToID("_CharacterSelfShadowParams");
    private static readonly int ToonBandMaxElevationSinId = Shader.PropertyToID("_ToonBandMaxElevationSin");
    private static readonly int ToonNightGradeId = Shader.PropertyToID("_ToonNightGrade");
    private static readonly int ShadowBiasId = Shader.PropertyToID("_ShadowBias");
    private static readonly int LightDirectionId = Shader.PropertyToID("_LightDirection");

    private CharacterSelfShadowPass _pass;

    public override void Create()
    {
        _pass = new CharacterSelfShadowPass(settings)
        {
            renderPassEvent = RenderPassEvent.AfterRenderingShadows
        };
        RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
    }

    private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
    {
        Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        if (_pass == null)
            return;

        CameraType cameraType = renderingData.cameraData.cameraType;
        if (cameraType != CameraType.Game && cameraType != CameraType.SceneView)
        {
            Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
            return;
        }

        if (renderingData.lightData.mainLightIndex < 0)
        {
            Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
            return;
        }

        renderer.EnqueuePass(_pass);
    }

    private void OnDisable()
    {
        RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
    }

    protected override void Dispose(bool disposing)
    {
        RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
        _pass = null;
    }

    private sealed class CharacterSelfShadowPass : ScriptableRenderPass
    {
        private static readonly ShaderTagId SelfShadowCasterTagId = new ShaderTagId("ToonCharacterSelfShadow");
        private static readonly GlobalKeyword CastingPunctualLightShadowKeyword = GlobalKeyword.Create("_CASTING_PUNCTUAL_LIGHT_SHADOW");
        private readonly Settings _settings;

        public CharacterSelfShadowPass(Settings settings)
        {
            _settings = settings;
            profilingSampler = new ProfilingSampler("ToonCharacterSelfShadow");
        }

        private class PassData
        {
            internal RendererListHandle rendererList;
            internal Matrix4x4 viewMatrix;
            internal Matrix4x4 projMatrix;
            internal Matrix4x4 worldToShadow;
            internal Matrix4x4 cameraViewMatrix;
            internal Matrix4x4 cameraProjMatrix;
            internal Vector4 shadowBias;
            internal Vector4 lightDirection;
            internal int resolution;
            internal float pcfSpread;
            internal bool valid;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            UniversalRenderingData renderingData = frameData.Get<UniversalRenderingData>();
            UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
            UniversalLightData lightData = frameData.Get<UniversalLightData>();

            int mainIdx = lightData.mainLightIndex;
            if (mainIdx < 0 || mainIdx >= lightData.visibleLights.Length)
            {
                Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
                return;
            }

            VisibleLight mainLight = lightData.visibleLights[mainIdx];
            if (mainLight.lightType != LightType.Directional)
            {
                Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
                return;
            }

            Vector3 lightDir = -((Vector3)mainLight.localToWorldMatrix.GetColumn(2));
            if (lightDir.sqrMagnitude < 1e-6f)
            {
                Shader.SetGlobalVector(SelfShadowParamsId, Vector4.zero);
                return;
            }
            lightDir.Normalize();
            lightDir = ApplyElevationCap(lightDir);

            int resolution = Mathf.Clamp(_settings.resolution, 256, 2048);
            float halfExtent = Mathf.Max(0.5f, _settings.halfExtent);
            float depthRange = Mathf.Max(2f, _settings.depthRange);

            Vector3 cameraPos = cameraData.worldSpaceCameraPos;
            Vector3 focusCenter;
            if (!ToonFaceHeadDirection.TryGetFocusCenter(cameraPos, out focusCenter))
            {
                Transform camTransform = cameraData.camera ? cameraData.camera.transform : null;
                focusCenter = camTransform ? camTransform.position + camTransform.forward * 2.5f : Vector3.zero;
            }

            Vector3 upHint = Mathf.Abs(Vector3.Dot(lightDir, Vector3.up)) > 0.99f ? Vector3.forward : Vector3.up;
            Quaternion lightRot = Quaternion.LookRotation(-lightDir, upHint);
            Vector3 lightRight = lightRot * Vector3.right;
            Vector3 lightUp = lightRot * Vector3.up;

            float texelSize = (2f * halfExtent) / resolution;
            float sx = Mathf.Floor(Vector3.Dot(focusCenter, lightRight) / texelSize) * texelSize;
            float sy = Mathf.Floor(Vector3.Dot(focusCenter, lightUp) / texelSize) * texelSize;
            Vector3 snappedCenter = lightRight * sx + lightUp * sy + (-lightDir) * Vector3.Dot(focusCenter, -lightDir);

            float halfDepth = depthRange * 0.5f;
            Vector3 lightOrigin = snappedCenter + lightDir * halfDepth;
            Matrix4x4 viewMatrix = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * Matrix4x4.TRS(lightOrigin, lightRot, Vector3.one).inverse;
            Matrix4x4 projMatrix = Matrix4x4.Ortho(-halfExtent, halfExtent, -halfExtent, halfExtent, 0.1f, depthRange + 0.1f);
            Matrix4x4 worldToShadow = GetShadowTransform(projMatrix, viewMatrix);

            var desc = new TextureDesc(resolution, resolution)
            {
                name = "_CharacterSelfShadowMap",
                format = GraphicsFormatUtility.GetDepthStencilFormat(24, 0),
                isShadowMap = true,
                clearBuffer = true,
                clearColor = Color.black,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                msaaSamples = MSAASamples.None
            };
            TextureHandle shadowMap = renderGraph.CreateTexture(desc);

            using (var builder = renderGraph.AddRasterRenderPass<PassData>(passName, out var passData, profilingSampler))
            {
                passData.viewMatrix = viewMatrix;
                passData.projMatrix = projMatrix;
                passData.worldToShadow = worldToShadow;
                passData.cameraViewMatrix = cameraData.GetViewMatrix();
                passData.cameraProjMatrix = cameraData.GetProjectionMatrix();
                passData.shadowBias = new Vector4(-_settings.depthBias * texelSize, -_settings.normalBias * texelSize, 1f, 0f);
                passData.lightDirection = new Vector4(lightDir.x, lightDir.y, lightDir.z, 0f);
                passData.resolution = resolution;
                passData.pcfSpread = _settings.pcfSpread;
                passData.valid = true;

                DrawingSettings drawingSettings = RenderingUtils.CreateDrawingSettings(
                    SelfShadowCasterTagId, renderingData, cameraData, lightData, cameraData.defaultOpaqueSortFlags);
                FilteringSettings filteringSettings = new FilteringSettings(RenderQueueRange.opaque, _settings.characterLayers);
                var rendererListParams = new RendererListParams(renderingData.cullResults, drawingSettings, filteringSettings);
                passData.rendererList = renderGraph.CreateRendererList(rendererListParams);

                builder.UseRendererList(passData.rendererList);
                builder.SetRenderAttachmentDepth(shadowMap, AccessFlags.Write);
                builder.AllowGlobalStateModification(true);
                builder.AllowPassCulling(false);
                if (shadowMap.IsValid())
                    builder.SetGlobalTextureAfterPass(shadowMap, CharacterSelfShadowMapId);

                builder.SetRenderFunc((PassData data, RasterGraphContext context) =>
                {
                    if (!data.valid)
                        return;

                    RasterCommandBuffer cmd = context.cmd;
                    cmd.SetGlobalDepthBias(1.0f, 2.5f);
                    cmd.SetViewport(new Rect(0, 0, data.resolution, data.resolution));
                    cmd.SetGlobalVector(ShadowBiasId, data.shadowBias);
                    cmd.SetGlobalVector(LightDirectionId, data.lightDirection);
                    cmd.SetKeyword(CastingPunctualLightShadowKeyword, false);
                    cmd.SetViewProjectionMatrices(data.viewMatrix, data.projMatrix);
                    if (data.rendererList.IsValid())
                        cmd.DrawRendererList(data.rendererList);
                    cmd.SetGlobalDepthBias(0.0f, 0.0f);
                    cmd.SetViewProjectionMatrices(data.cameraViewMatrix, data.cameraProjMatrix);
                    cmd.SetGlobalMatrix(WorldToSelfShadowId, data.worldToShadow);
                    cmd.SetGlobalVector(SelfShadowParamsId, new Vector4(1f, 1f / data.resolution, data.pcfSpread, 0f));
                });
            }
        }

        private Vector3 ApplyElevationCap(Vector3 dir)
        {
            float globalSin = Shader.GetGlobalFloat(ToonBandMaxElevationSinId);
            float limit = globalSin > 0f ? Mathf.Clamp01(globalSin) : Mathf.Sin(_settings.maxElevationDegrees * Mathf.Deg2Rad);
            float nightGrade = Mathf.Clamp01(Shader.GetGlobalFloat(ToonNightGradeId));
            if (dir.y > limit)
            {
                Vector2 horizontal = new Vector2(dir.x, dir.z);
                float zenithWeight = 1f - Mathf.SmoothStep(0f, 0.16f, horizontal.magnitude);
                horizontal += zenithWeight * new Vector2(0.08f, 0.02f);
                horizontal = horizontal.sqrMagnitude > 1e-8f ? horizontal.normalized : Vector2.right;
                float horizRadius = Mathf.Sqrt(Mathf.Max(0f, 1f - limit * limit));
                Vector3 capped = new Vector3(horizontal.x * horizRadius, limit, horizontal.y * horizRadius);
                dir = Vector3.Lerp(capped, dir, nightGrade).normalized;
            }
            return dir;
        }

        private static Matrix4x4 GetShadowTransform(Matrix4x4 proj, Matrix4x4 view)
        {
            if (SystemInfo.usesReversedZBuffer)
            {
                proj.m20 = -proj.m20;
                proj.m21 = -proj.m21;
                proj.m22 = -proj.m22;
                proj.m23 = -proj.m23;
            }

            Matrix4x4 worldToShadow = proj * view;
            Matrix4x4 scaleAndBias = Matrix4x4.identity;
            scaleAndBias.m00 = 0.5f;
            scaleAndBias.m11 = 0.5f;
            scaleAndBias.m22 = 0.5f;
            scaleAndBias.m03 = 0.5f;
            scaleAndBias.m13 = 0.5f;
            scaleAndBias.m23 = 0.5f;
            return scaleAndBias * worldToShadow;
        }
    }
#else
    public override void Create() { }
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData) { }
#endif
}
