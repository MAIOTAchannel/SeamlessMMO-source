using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if !UNITY_SERVER
using UnityEngine.Rendering.RenderGraphModule;
#endif

/// <summary>
/// URP 17 RenderGraph ネイティブのワールド大気・光学ポストプロセス機能。
/// Bloom / Tonemapping の直前（HDR リニア空間）で空気遠近・高さフォグ・ミー散乱・ゴッドレイ・微細コントラストを合成する。
/// </summary>
public sealed class WorldAtmospherePostProcessFeature : ScriptableRendererFeature
{
    public const string DefaultShaderName = "Hidden/SeamlessMMO/WorldAtmospherePostProcess";

    [SerializeField] private Shader atmosphereShader;

#if !UNITY_SERVER
    private Material _material;
    private WorldAtmospherePass _pass;

    public override void Create()
    {
        EnsureMaterial();
        _pass ??= new WorldAtmospherePass
        {
            renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing,
        };
        _pass.ConfigureInput(ScriptableRenderPassInput.Depth);
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        if (_pass == null || !EnsureMaterial())
            return;

        CameraData cameraData = renderingData.cameraData;
        if (!cameraData.postProcessEnabled)
            return;

        CameraType cameraType = cameraData.cameraType;
        if (cameraType != CameraType.Game && cameraType != CameraType.SceneView)
            return;

        WorldAtmosphereVolumeComponent settings = VolumeManager.instance.stack?.GetComponent<WorldAtmosphereVolumeComponent>();
        if (settings == null || !settings.IsActive())
            return;

        _pass.Setup(_material, settings);
        renderer.EnqueuePass(_pass);
    }

    protected override void Dispose(bool disposing)
    {
        if (_material != null)
        {
            CoreUtils.Destroy(_material);
            _material = null;
        }
        _pass = null;
    }

    private bool EnsureMaterial()
    {
        Shader shader = atmosphereShader != null ? atmosphereShader : Shader.Find(DefaultShaderName);
        if (shader == null || !shader.isSupported)
            return false;

        if (_material == null || _material.shader != shader)
        {
            if (_material != null)
                CoreUtils.Destroy(_material);
            _material = CoreUtils.CreateEngineMaterial(shader);
        }

        return _material != null;
    }

    /// <summary>
    /// ワールド座標復元用の逆 View-Projection 行列を構築する。
    /// Blit.hlsl の input.texcoord は全 API で下=0・上=1 のため、renderIntoTexture=false の射影を用いる。
    /// </summary>
    public static Matrix4x4 BuildInvViewProj(Matrix4x4 viewMatrix, Matrix4x4 projectionMatrix)
    {
        Matrix4x4 gpuProj = GL.GetGPUProjectionMatrix(projectionMatrix, false);
        return (gpuProj * viewMatrix).inverse;
    }

    /// <summary>
    /// 光源方向を画面 UV（下=0・上=1）へ射影し、画面外・背面・地平線下で滑らかに減衰する可視係数を返す。
    /// </summary>
    public static float ComputeSunScreenProjection(
        Vector3 cameraPos,
        Vector3 cameraForward,
        Matrix4x4 viewMatrix,
        Matrix4x4 projectionMatrix,
        Vector3 lightDirection,
        out Vector2 sunScreenUv)
    {
        sunScreenUv = new Vector2(0.5f, 0.5f);
        if (lightDirection.sqrMagnitude < 1e-6f)
            return 0f;

        Vector3 dir = lightDirection.normalized;
        float horizonFade = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.14f, dir.y));
        float facing = Vector3.Dot(cameraForward.normalized, dir);
        float forwardFade = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.05f, 0.35f, facing));
        if (horizonFade <= 0.0001f || forwardFade <= 0.0001f)
            return 0f;

        Matrix4x4 viewProj = GL.GetGPUProjectionMatrix(projectionMatrix, false) * viewMatrix;
        Vector3 farLightPos = cameraPos + dir * 1000f;
        Vector4 clip = viewProj * new Vector4(farLightPos.x, farLightPos.y, farLightPos.z, 1f);
        if (clip.w <= 1e-4f)
            return 0f;

        Vector2 ndc = new Vector2(clip.x / clip.w, clip.y / clip.w);
        sunScreenUv = new Vector2(ndc.x * 0.5f + 0.5f, ndc.y * 0.5f + 0.5f);

        // 画面端を超えても急に消えず、太陽の縁がフレーム外 0.65 まで滑らかに残るようフェードする
        float edgeDist = Mathf.Max(
            Mathf.Max(-sunScreenUv.x, sunScreenUv.x - 1f),
            Mathf.Max(-sunScreenUv.y, sunScreenUv.y - 1f));
        float screenFade = 1f - Mathf.SmoothStep(0.05f, 0.65f, edgeDist);
        return horizonFade * forwardFade * screenFade;
    }

    private sealed class WorldAtmospherePass : ScriptableRenderPass
    {
        private static readonly int BlitTextureId = Shader.PropertyToID("_BlitTexture");
        private static readonly int BlitScaleBiasId = Shader.PropertyToID("_BlitScaleBias");
        private static readonly int DepthTexId = Shader.PropertyToID("_WorldAtmosphereDepthTex");
        private static readonly int InvVpId = Shader.PropertyToID("_WorldAtmosphereInvVP");
        private static readonly int ColorScaleBiasId = Shader.PropertyToID("_ColorScaleBias");
        private static readonly int DepthScaleBiasId = Shader.PropertyToID("_DepthScaleBias");
        private static readonly int TexelSizeId = Shader.PropertyToID("_TexelSize");
        private static readonly int AerialParamsId = Shader.PropertyToID("_AerialParams");
        private static readonly int AerialHeightParamsId = Shader.PropertyToID("_AerialHeightParams");
        private static readonly int AerialHorizonColorId = Shader.PropertyToID("_AerialHorizonColor");
        private static readonly int AerialZenithColorId = Shader.PropertyToID("_AerialZenithColor");
        private static readonly int SunScatterColorId = Shader.PropertyToID("_SunScatterColor");
        private static readonly int AtmosphereLightDirId = Shader.PropertyToID("_AtmosphereLightDir");
        private static readonly int SunScreenPosId = Shader.PropertyToID("_SunScreenPos");
        private static readonly int SunShaftsParamsId = Shader.PropertyToID("_SunShaftsParams");
        private static readonly int SunShaftsColorId = Shader.PropertyToID("_SunShaftsColor");

        private static readonly MaterialPropertyBlock PropertyBlock = new MaterialPropertyBlock();

        private Material _material;
        private WorldAtmosphereVolumeComponent _settings;

        public WorldAtmospherePass()
        {
            profilingSampler = new ProfilingSampler("WorldAtmospherePostProcess");
        }

        public void Setup(Material material, WorldAtmosphereVolumeComponent settings)
        {
            _material = material;
            _settings = settings;
        }

        private sealed class PassData
        {
            internal TextureHandle sourceColor;
            internal TextureHandle cameraDepth;
            internal Material material;
            internal Matrix4x4 invViewProj;
            internal Vector4 texelSize;
            internal Vector4 aerialParams;
            internal Vector4 aerialHeightParams;
            internal Color aerialHorizonColor;
            internal Color aerialZenithColor;
            internal Color sunScatterColor;
            internal Vector4 atmosphereLightDir;
            internal Vector4 sunScreenPos;
            internal Vector4 sunShaftsParams;
            internal Color sunShaftsColor;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (_material == null || _settings == null || !_settings.IsActive())
                return;

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            if (resourceData.isActiveTargetBackBuffer)
                return;

            TextureHandle sourceColor = resourceData.activeColorTexture;
            TextureHandle cameraDepth = resourceData.cameraDepthTexture;
            if (!sourceColor.IsValid() || !cameraDepth.IsValid())
                return;

            UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
            UniversalLightData lightData = frameData.Get<UniversalLightData>();

            Vector3 lightDir = ResolveLightDirection(lightData);
            float aboveHorizon = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.12f, 0.16f, lightDir.y));

            Matrix4x4 viewMatrix = cameraData.GetViewMatrix();
            Matrix4x4 projMatrix = cameraData.GetProjectionMatrix();
            Matrix4x4 invVp = BuildInvViewProj(viewMatrix, projMatrix);

            Transform camTransform = cameraData.camera != null ? cameraData.camera.transform : null;
            Vector3 camForward = camTransform != null ? camTransform.forward : Vector3.forward;
            float sunVisibility = ComputeSunScreenProjection(
                cameraData.worldSpaceCameraPos,
                camForward,
                viewMatrix,
                projMatrix,
                lightDir,
                out Vector2 sunScreenUv);

            TextureDesc sourceDesc = renderGraph.GetTextureDesc(sourceColor);
            float width = Mathf.Max(1f, sourceDesc.width);
            float height = Mathf.Max(1f, sourceDesc.height);

            TextureDesc destDesc = sourceDesc;
            destDesc.name = "_WorldAtmosphereColor";
            destDesc.clearBuffer = false;
            destDesc.depthBufferBits = DepthBits.None;
            TextureHandle destColor = renderGraph.CreateTexture(destDesc);

            using (IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass<PassData>(passName, out PassData passData, profilingSampler))
            {
                passData.sourceColor = sourceColor;
                passData.cameraDepth = cameraDepth;
                passData.material = _material;
                passData.invViewProj = invVp;
                passData.texelSize = new Vector4(1f / width, 1f / height, width, height);
                passData.aerialParams = new Vector4(
                    _settings.aerialIntensity.value,
                    _settings.fogStartDistance.value,
                    _settings.fogDensity.value,
                    _settings.heightFalloff.value);
                passData.aerialHeightParams = new Vector4(
                    _settings.heightBase.value,
                    _settings.maxAerialOpacity.value,
                    _settings.sunScatterIntensity.value,
                    _settings.sunScatterExponent.value);
                passData.aerialHorizonColor = _settings.aerialHorizonColor.value;
                passData.aerialZenithColor = _settings.aerialZenithColor.value;
                passData.sunScatterColor = _settings.sunScatterColor.value;
                passData.atmosphereLightDir = new Vector4(lightDir.x, lightDir.y, lightDir.z, aboveHorizon);
                passData.sunScreenPos = new Vector4(
                    sunScreenUv.x,
                    sunScreenUv.y,
                    width / height,
                    _settings.clarityIntensity.value);
                passData.sunShaftsParams = new Vector4(
                    _settings.sunShaftsIntensity.value * sunVisibility,
                    _settings.sunShaftsRadius.value,
                    _settings.sunShaftsDecay.value,
                    _settings.sunShaftsMaxLuminance.value);
                passData.sunShaftsColor = _settings.sunShaftsColor.value;

                builder.UseTexture(sourceColor, AccessFlags.Read);
                builder.UseTexture(cameraDepth, AccessFlags.Read);
                builder.SetRenderAttachment(destColor, 0, AccessFlags.Write);

                builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                {
                    RTHandle colorHandle = data.sourceColor;
                    RTHandle depthHandle = data.cameraDepth;
                    Vector2 colorScale = colorHandle.useScaling
                        ? new Vector2(colorHandle.rtHandleProperties.rtHandleScale.x, colorHandle.rtHandleProperties.rtHandleScale.y)
                        : Vector2.one;
                    Vector2 depthScale = depthHandle.useScaling
                        ? new Vector2(depthHandle.rtHandleProperties.rtHandleScale.x, depthHandle.rtHandleProperties.rtHandleScale.y)
                        : Vector2.one;

                    PropertyBlock.Clear();
                    PropertyBlock.SetTexture(BlitTextureId, colorHandle);
                    PropertyBlock.SetTexture(DepthTexId, depthHandle);
                    PropertyBlock.SetVector(BlitScaleBiasId, new Vector4(1f, 1f, 0f, 0f));
                    PropertyBlock.SetVector(ColorScaleBiasId, new Vector4(colorScale.x, colorScale.y, 0f, 0f));
                    PropertyBlock.SetVector(DepthScaleBiasId, new Vector4(depthScale.x, depthScale.y, 0f, 0f));
                    PropertyBlock.SetMatrix(InvVpId, data.invViewProj);
                    PropertyBlock.SetVector(TexelSizeId, data.texelSize);
                    PropertyBlock.SetVector(AerialParamsId, data.aerialParams);
                    PropertyBlock.SetVector(AerialHeightParamsId, data.aerialHeightParams);
                    PropertyBlock.SetVector(AerialHorizonColorId, data.aerialHorizonColor);
                    PropertyBlock.SetVector(AerialZenithColorId, data.aerialZenithColor);
                    PropertyBlock.SetVector(SunScatterColorId, data.sunScatterColor);
                    PropertyBlock.SetVector(AtmosphereLightDirId, data.atmosphereLightDir);
                    PropertyBlock.SetVector(SunScreenPosId, data.sunScreenPos);
                    PropertyBlock.SetVector(SunShaftsParamsId, data.sunShaftsParams);
                    PropertyBlock.SetVector(SunShaftsColorId, data.sunShaftsColor);

                    context.cmd.DrawProcedural(Matrix4x4.identity, data.material, 0, MeshTopology.Triangles, 3, 1, PropertyBlock);
                });
            }

            resourceData.cameraColor = destColor;
        }

        private static Vector3 ResolveLightDirection(UniversalLightData lightData)
        {
            int mainIdx = lightData.mainLightIndex;
            if (mainIdx >= 0 && mainIdx < lightData.visibleLights.Length)
            {
                VisibleLight mainLight = lightData.visibleLights[mainIdx];
                if (mainLight.lightType == LightType.Directional)
                {
                    Vector3 dir = -((Vector3)mainLight.localToWorldMatrix.GetColumn(2));
                    if (dir.sqrMagnitude > 1e-6f)
                        return dir.normalized;
                }
            }

            Light sun = RenderSettings.sun;
            if (sun != null)
            {
                Vector3 sunDir = -sun.transform.forward;
                if (sunDir.sqrMagnitude > 1e-6f)
                    return sunDir.normalized;
            }

            return new Vector3(0.3f, 0.7f, 0.6f).normalized;
        }
    }
#else
    public override void Create() { }
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData) { }
#endif
}
