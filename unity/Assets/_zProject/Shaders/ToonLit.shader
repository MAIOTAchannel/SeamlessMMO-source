Shader "Custom/ToonLit" {
Properties {

_BaseMap("Base Map", 2D) = "white" {}
_DepthOffset("Depth Offset", Float) = 0
_BaseColor("Base Color", Color) = (1,1,1,1)
[Normal] _BumpMap("Normal Map", 2D) = "bump" {}
_BumpScale("Normal Scale", Float) = 1
_ShadeColor("Shade Color", Color) = (0.48,0.46,0.76,1)
_ShadeThreshold("Shade Threshold", Range(0,1)) = 0.5
_ShadeSmooth("Shade Smooth", Range(0.001,0.5)) = 0.04
_ShadowStrength("Shadow Strength", Range(0,1)) = 0.8
_SelfShadowStrength("Self Shadow Strength", Range(0,1)) = 1
_MinAmbient("Minimum Ambient", Range(0,0.2)) = 0.02
_MinShadeLight("Minimum Shade Light", Range(0,0.2)) = 0.04
_MinBaseLight("Minimum Base Light", Range(0,0.2)) = 0.01
_EmissionNightOnly("Night Only Emission", Range(0,1)) = 0
[Toggle(_ALPHATEST_ON)] _AlphaClip("Alpha Clip", Float) = 0
_Cutoff("Alpha Cutoff", Range(0,1)) = 0.5
[Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull", Float) = 2
_EmissionMap("Emission", 2D) = "white" {}
[HDR] _EmissionColor("Emission Color", Color) = (0,0,0,1)
_RampMap("Ramp", 2D) = "white" {}
_RampStrength("Ramp Strength", Range(0,1)) = 0
_FaceNormalBlend("Face Normal Blend", Range(0,1)) = 0
_FaceSphericalNormal("Face Spherical Normal", Range(0,1)) = 0
_FaceLightBias("Face Light Bias", Range(0,1)) = 0
_FaceBrightness("Face Brightness", Range(0,2)) = 1
_FaceShadowMap("Face shadow thresholds and hair mask", 2D) = "white" {}
_FaceShadowEnable("Face shadow enable", Range(0,1)) = 0
[HideInInspector] _FaceHeadForward("Face head forward", Vector) = (0,0,0,0)
[HideInInspector] _FaceHeadRight("Face head right", Vector) = (0,0,0,0)
_FaceShadowSoftness("Face shadow softness", Range(0.001,0.25)) = 0.06
_FaceShadowAngleAdvance("Face shadow angle advance", Range(0,0.2)) = 0
_FaceSideThresholdBias("Face side shadow threshold bias", Range(0,0.2)) = 0
_FaceShadowTint("Face shadow tint", Color) = (1,1,1,1)
_FaceShadowLift("Face shadow lift", Range(0,1)) = 0
_EyeShadowLift("Eye shadow lift", Range(0,1)) = 0
_FaceShadowFloor("Face shadow minimum band", Range(0,1)) = 0.45
_FaceHairShadowStrength("Hair shadow strength", Range(0,1)) = 0.3
_FaceHairShadowOffset("Hair shadow UV offset", Range(0,0.1)) = 0.012
[Toggle] _HairHighlight("Hair Highlight", Float) = 0
_SurfaceSpecular("Surface Specular", Range(0,1)) = 0.08
_SurfaceSmoothness("Surface Smoothness", Range(0,1)) = 0.4
[HDR] _SpecColor("Hair Highlight Color", Color) = (0.4,0.5,0.8,1)
_SpecSize("Hair Highlight Size", Range(0.001,1)) = 0.1
_SpecSmooth("Hair Highlight Softness", Range(0.001,0.5)) = 0.05
[HDR] _RimColor("Rim Color", Color) = (0.2,0.6,1,1)
_RimPower("Rim Power", Range(0.5,8)) = 3
_RimThreshold("Rim Threshold", Range(0,0.99)) = 0.3
_OutlineWidth("Outline Width (pixels)", Range(0,8)) = 1.5
_OutlineColor("Outline Color", Color) = (0.06,0.04,0.12,1)
_OutlineMask("Outline Mask", 2D) = "white" {}
}
SubShader { Tags { "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" }
Pass { Name "Forward" Tags { "LightMode"="UniversalForwardOnly" } Cull [_Cull] ZWrite On Offset 0, [_DepthOffset]
 HLSLPROGRAM
 #pragma target 3.5
 #pragma vertex ToonVertex
 #pragma fragment ToonFragment
 #pragma multi_compile_instancing
 #pragma shader_feature_local_fragment _ALPHATEST_ON
 #pragma shader_feature_local_fragment _TOON_DEBUG_BAND
 #define TOON_CHARACTER 1
#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
 #pragma multi_compile _ _ADDITIONAL_LIGHTS
 #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
 #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
 #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
 #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
 #pragma multi_compile_fog
 #pragma shader_feature_local _NORMALMAP
 #include "ToonSurface.hlsl"
 ENDHLSL
 }
Pass { Name "Outline" Tags { "LightMode"="SRPDefaultUnlit" } Cull Front ZWrite On
 HLSLPROGRAM
 #pragma target 3.5
 #pragma vertex ToonOutlineVertex
 #pragma fragment ToonOutlineFragment
 #pragma multi_compile_instancing
 #pragma shader_feature_local_fragment _ALPHATEST_ON
 #define TOON_CHARACTER 1
#pragma multi_compile_fog
 #include "ToonSurface.hlsl"
 ENDHLSL
 }
Pass { Name "ShadowCaster" Tags { "LightMode"="ShadowCaster" } Cull [_Cull] ZWrite On ColorMask 0
 HLSLPROGRAM
 #pragma target 3.5
 #pragma vertex ToonShadowVertex
 #pragma fragment ToonDepthFragment
 #pragma multi_compile_instancing
 #pragma shader_feature_local_fragment _ALPHATEST_ON
 #define TOON_CHARACTER 1
#pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
 #include "ToonSurface.hlsl"
 ENDHLSL
 }
Pass { Name "CharacterSelfShadow" Tags { "LightMode"="ToonCharacterSelfShadow" } Cull [_Cull] ZWrite On ColorMask 0
 HLSLPROGRAM
 #pragma target 3.5
 #pragma vertex ToonShadowVertex
 #pragma fragment ToonDepthFragment
 #pragma multi_compile_instancing
 #pragma shader_feature_local_fragment _ALPHATEST_ON
 #define TOON_CHARACTER 1
 #include "ToonSurface.hlsl"
 ENDHLSL
 }
Pass { Name "DepthOnly" Tags { "LightMode"="DepthOnly" } Cull [_Cull] ZWrite On ColorMask 0 Offset 0, [_DepthOffset]
 HLSLPROGRAM
 #pragma target 3.5
 #pragma vertex ToonDepthVertex
 #pragma fragment ToonDepthFragment
 #pragma multi_compile_instancing
 #pragma shader_feature_local_fragment _ALPHATEST_ON
 #define TOON_CHARACTER 1

 #include "ToonSurface.hlsl"
 ENDHLSL
 }
Pass { Name "DepthNormals" Tags { "LightMode"="DepthNormals" } Cull [_Cull] ZWrite On Offset 0, [_DepthOffset]
 HLSLPROGRAM
 #pragma target 3.5
 #pragma vertex ToonDepthVertex
 #pragma fragment ToonNormalsFragment
 #pragma multi_compile_instancing
 #pragma shader_feature_local_fragment _ALPHATEST_ON
 #define TOON_CHARACTER 1

 #include "ToonSurface.hlsl"
 ENDHLSL
 }
}
Fallback Off
}
