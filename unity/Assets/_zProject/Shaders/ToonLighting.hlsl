#ifndef TOON_LIGHTING_INCLUDED
#define TOON_LIGHTING_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

half ToonStep(half v, half thr, half sm)
{
    return smoothstep(thr - sm, thr + sm, v);
}

// ハーフランバートのセル段差。光方向が無効な場合は真上からの光として扱う。
half ToonBand(half3 N, half3 L)
{
    L = (dot(L, L) > 1.0e-4h) ? L : half3(0.0h, 1.0h, 0.0h);
    return ToonStep(dot(N, L) * 0.5h + 0.5h, _ShadeThreshold, _ShadeSmooth);
}

// メインライトと追加ライトの拡散トゥーン色を返す。影は段差の後に乗算する。
half3 ToonDiffuse(half3 albedo, half3 N, float3 positionWS, float2 screenUV)
{
    #if defined(_RECEIVE_SHADOWS_OFF)
        Light mainLight = GetMainLight();
        half shadowAtten = 1.0h;
    #else
        Light mainLight = GetMainLight(TransformWorldToShadowCoord(positionWS));
        half shadowAtten = lerp(1.0h, mainLight.shadowAttenuation, _ShadowStrength);
    #endif

    half lit = ToonBand(N, mainLight.direction) * shadowAtten;

    half3 ambientFlat = SampleSH(half3(0.0h, 1.0h, 0.0h));
    half3 sceneTone = max(mainLight.color, ambientFlat);
    sceneTone /= max(max(sceneTone.r, max(sceneTone.g, sceneTone.b)), 1.0h); // HDR上限を正規化する。
    half3 color = albedo * sceneTone * lerp(_ShadeColor.rgb, half3(1.0h, 1.0h, 1.0h), lit);

    #if defined(_ADDITIONAL_LIGHTS)
        InputData inputData = (InputData)0;
        inputData.positionWS = positionWS;
        inputData.normalizedScreenSpaceUV = screenUV;

        #if USE_CLUSTER_LIGHT_LOOP
        [loop] for (uint di = 0; di < min(URP_FP_DIRECTIONAL_LIGHTS_COUNT, MAX_VISIBLE_LIGHTS); di++)
        {
            Light l = GetAdditionalLight(di, positionWS, half4(1.0h, 1.0h, 1.0h, 1.0h));
            color += albedo * l.color * (ToonBand(N, l.direction) * l.distanceAttenuation * l.shadowAttenuation);
        }
        #endif

        uint cnt = GetAdditionalLightsCount();
        LIGHT_LOOP_BEGIN(cnt)
            Light l = GetAdditionalLight(lightIndex, positionWS, half4(1.0h, 1.0h, 1.0h, 1.0h));
            color += albedo * l.color * (ToonBand(N, l.direction) * l.distanceAttenuation * l.shadowAttenuation);
        LIGHT_LOOP_END
    #endif

    return color;
}

// 彩度と明度を調整する。Fog の前に適用する。
half3 ToonGrade(half3 c)
{
    half luma = dot(c, half3(0.2126h, 0.7152h, 0.0722h));
    return max(0.0h, lerp(luma.xxx, c, _Saturation) * _Brightness);
}

#endif
