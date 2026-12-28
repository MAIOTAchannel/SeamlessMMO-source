Shader "Hidden/SeamlessMMO/WorldAtmospherePostProcess"
{
    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
        }

        ZTest Always
        ZWrite Off
        Cull Off

        Pass
        {
            Name "WorldAtmospherePostProcess"

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            TEXTURE2D_X_FLOAT(_WorldAtmosphereDepthTex);

            SamplerState sampler_linear_clamp;
            SamplerState sampler_point_clamp;

            float4x4 _WorldAtmosphereInvVP;
            float4 _ColorScaleBias;
            float4 _DepthScaleBias;
            float4 _TexelSize;

            // x: aerialIntensity, y: fogStartDistance, z: fogDensity, w: heightFalloff
            float4 _AerialParams;
            // x: heightBase, y: maxAerialOpacity, z: sunScatterIntensity, w: sunScatterExponent
            float4 _AerialHeightParams;
            float4 _AerialHorizonColor;
            float4 _AerialZenithColor;
            float4 _SunScatterColor;

            // xyz: light direction (towards light), w: above-horizon visibility [0..1]
            float4 _AtmosphereLightDir;
            // xy: light UV [0..1], z: aspect ratio (width/height), w: clarityIntensity
            float4 _SunScreenPos;
            // x: effective sunShaftsIntensity, y: radius, z: decay, w: maxLuminance
            float4 _SunShaftsParams;
            float4 _SunShaftsColor;

            bool IsSkyDepth(float rawDepth)
            {
            #if UNITY_REVERSED_Z
                return rawDepth <= 0.00001;
            #else
                return rawDepth >= 0.99999;
            #endif
            }

            float SampleRawDepth(float2 uv)
            {
                float2 depthUv = UnityStereoTransformScreenSpaceTex(saturate(uv) * _DepthScaleBias.xy);
                return SAMPLE_TEXTURE2D_X_LOD(_WorldAtmosphereDepthTex, sampler_point_clamp, depthUv, 0).r;
            }

            float3 SampleSceneColor(float2 uv)
            {
                float2 colorUv = UnityStereoTransformScreenSpaceTex(saturate(uv) * _ColorScaleBias.xy);
                return SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_linear_clamp, colorUv, 0).rgb;
            }

            float InterleavedGradientNoise(float2 pixelCoord)
            {
                float3 magic = float3(0.06711056, 0.00583715, 52.9829189);
                return frac(magic.z * frac(dot(pixelCoord, magic.xy)));
            }

            float3 ReconstructWorldPos(float2 uv, float rawDepth)
            {
                // Blit.hlsl の input.texcoord は D3D/OpenGL 共通で下=0・上=1 であり、
                // _WorldAtmosphereInvVP は renderIntoTexture=false で構築しているため Y 反転は不要。
            #if UNITY_REVERSED_Z
                float clipZ = rawDepth;
            #else
                float clipZ = (UNITY_NEAR_CLIP_VALUE < 0.0) ? (rawDepth * 2.0 - 1.0) : rawDepth;
            #endif
                float4 clipPos = float4(uv * 2.0 - 1.0, clipZ, 1.0);
                float4 worldPos = mul(_WorldAtmosphereInvVP, clipPos);
                return worldPos.xyz / max(abs(worldPos.w), 1e-6) * (worldPos.w < 0.0 ? -1.0 : 1.0);
            }

            float3 ApplyClarity(float2 uv, float3 centerColor, float clarityIntensity)
            {
                float2 offset = _TexelSize.xy * 1.5;
                float3 c0 = SampleSceneColor(uv + float2( offset.x,  offset.y));
                float3 c1 = SampleSceneColor(uv + float2(-offset.x,  offset.y));
                float3 c2 = SampleSceneColor(uv + float2( offset.x, -offset.y));
                float3 c3 = SampleSceneColor(uv + float2(-offset.x, -offset.y));
                float3 blur = (c0 + c1 + c2 + c3) * 0.25;

                const float3 lumaWeights = float3(0.2126, 0.7152, 0.0722);
                float centerLuma = dot(centerColor, lumaWeights);
                float blurLuma = dot(blur, lumaWeights);
                float detail = clamp(centerLuma - blurLuma, -0.14, 0.14);

                // Protect bright HDR highlights and deep blacks from ringing
                float highlightGuard = rcp(1.0 + max(centerLuma, 0.0) * 1.25);
                float shadowGuard = smoothstep(0.01, 0.08, centerLuma);
                float boost = detail * clarityIntensity * highlightGuard * shadowGuard;

                float targetLuma = max(0.0, centerLuma + boost);
                float ratio = centerLuma > 1e-4 ? (targetLuma / centerLuma) : 1.0;
                return centerColor * clamp(ratio, 0.85, 1.20);
            }

            float3 ComputeSunShafts(float2 uv, float2 pixelCoord)
            {
                float intensity = _SunShaftsParams.x;
                if (intensity <= 0.0005)
                    return 0.0;

                float2 sunUv = _SunScreenPos.xy;
                float aspect = max(_SunScreenPos.z, 0.25);
                float2 toSun = sunUv - uv;
                float2 aspectDelta = float2(toSun.x * aspect, toSun.y);
                float sunDist = length(aspectDelta);
                float radius = max(_SunShaftsParams.y, 0.1);
                if (sunDist > radius * 1.65)
                    return 0.0;

                const int SampleCount = 16;
                float2 stepUv = (toSun / SampleCount) * saturate(radius / max(sunDist, radius * 0.35));
                float jitter = InterleavedGradientNoise(pixelCoord);
                float2 sampleUv = uv + stepUv * jitter;

                float decay = _SunShaftsParams.z;
                float illumination = 1.0;
                float accum = 0.0;
                float weightSum = 0.0;

                [unroll]
                for (int i = 0; i < SampleCount; i++)
                {
                    if (sampleUv.x >= 0.0 && sampleUv.x <= 1.0 && sampleUv.y >= 0.0 && sampleUv.y <= 1.0)
                    {
                        float d = SampleRawDepth(sampleUv);
                        float skyMask = IsSkyDepth(d) ? 1.0 : 0.0;
                        accum += skyMask * illumination;
                    }
                    weightSum += illumination;
                    illumination *= decay;
                    sampleUv += stepUv;
                }

                float shaft = accum / max(weightSum, 1e-4);
                float radialFalloff = exp(-sunDist * (2.1 / radius)) * smoothstep(radius * 1.65, radius * 0.15, sunDist);
                float3 rawGlow = _SunShaftsColor.rgb * (shaft * radialFalloff * intensity);
                float maxLum = _SunShaftsParams.w;
                float peak = max(rawGlow.r, max(rawGlow.g, rawGlow.b));
                if (peak > maxLum)
                    rawGlow *= maxLum / peak;
                return rawGlow;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float2 uv = input.texcoord;
                float3 color = SampleSceneColor(uv);
                float rawDepth = SampleRawDepth(uv);
                bool isSky = IsSkyDepth(rawDepth);

                float clarityIntensity = _SunScreenPos.w;
                if (!isSky && clarityIntensity > 0.001)
                {
                    color = ApplyClarity(uv, color, clarityIntensity);
                }

                float aerialIntensity = _AerialParams.x;
                if (!isSky && aerialIntensity > 0.001)
                {
                    float3 posWS = ReconstructWorldPos(uv, rawDepth);
                    float3 delta = posWS - _WorldSpaceCameraPos.xyz;
                    float dist = length(delta);
                    float fogStart = _AerialParams.y;
                    float effectiveDist = max(0.0, dist - fogStart);

                    if (effectiveDist > 0.01)
                    {
                        float3 viewDir = delta / max(dist, 1e-4);
                        float3 startPos = _WorldSpaceCameraPos.xyz + viewDir * min(dist, fogStart);
                        float heightFalloff = max(_AerialParams.w, 1e-4);
                        float heightBase = _AerialHeightParams.x;

                        float h0 = startPos.y - heightBase;
                        float h1 = posWS.y - heightBase;
                        float dh = h1 - h0;

                        float startDensity = exp(-clamp(h0 * heightFalloff, -1.5, 12.0));
                        float x = clamp(dh * heightFalloff, -10.0, 10.0);
                        float heightIntegral = abs(x) > 1e-3
                            ? (1.0 - exp(-x)) / x
                            : 1.0 - 0.5 * x;

                        float opticalDepth = _AerialParams.z * effectiveDist * startDensity * max(heightIntegral, 0.0);
                        float fogFactor = 1.0 - exp(-min(opticalDepth, 12.0));
                        fogFactor = min(fogFactor * aerialIntensity, _AerialHeightParams.y);

                        float elevationT = pow(max(saturate(viewDir.y * 1.4 + 0.15), 1e-4), 0.75);
                        float3 aerialColor = lerp(_AerialHorizonColor.rgb, _AerialZenithColor.rgb, elevationT);

                        float lightDot = saturate(dot(viewDir, _AtmosphereLightDir.xyz));
                        float mieLobe = lightDot > 1e-4 ? pow(lightDot, _AerialHeightParams.w) : 0.0;
                        float horizonWarmth = 0.45 + 0.55 * (1.0 - saturate(abs(viewDir.y) * 1.6));
                        float scatterWeight = mieLobe * _AerialHeightParams.z * _AtmosphereLightDir.w * horizonWarmth;
                        float3 scatterColor = aerialColor + _SunScatterColor.rgb * scatterWeight;

                        color = lerp(color, scatterColor, fogFactor);
                    }
                }

                color += ComputeSunShafts(uv, input.positionCS.xy);

                return half4(max(color, 0.0), 1.0);
            }
            ENDHLSL
        }
    }
}
