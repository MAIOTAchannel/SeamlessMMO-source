Shader "StarterMeadow/FlowingCreek"
{
 Properties
 {
  _NormalMap("Ripples",2D)="bump"{}
  _SkyTex("Sky reflection",2D)="white"{}
  _WaterColor("Water tint",Color)=(0.10,0.24,0.20,1)
 }
 SubShader
 {
  Tags {"RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent"}
  Pass
  {
   Name "Creek" Tags {"LightMode"="UniversalForward"}
   ZWrite Off Cull Off
   HLSLPROGRAM
   #pragma vertex Vert
   #pragma fragment Frag
   #pragma multi_compile_fog
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
   TEXTURE2D(_NormalMap);SAMPLER(sampler_NormalMap);
   TEXTURE2D(_SkyTex);SAMPLER(sampler_SkyTex);
   CBUFFER_START(UnityPerMaterial)
   half4 _WaterColor;
   CBUFFER_END
   struct Attributes {float4 positionOS:POSITION;float2 uv:TEXCOORD0;};
   struct Varyings {float4 positionCS:SV_POSITION;float3 positionWS:TEXCOORD0;float4 screen:TEXCOORD1;float eyeDepth:TEXCOORD2;half fog:TEXCOORD3;};
   Varyings Vert(Attributes input){Varyings o;VertexPositionInputs p=GetVertexPositionInputs(input.positionOS.xyz);o.positionCS=p.positionCS;o.positionWS=p.positionWS;o.screen=ComputeScreenPos(p.positionCS);o.eyeDepth=-p.positionVS.z;o.fog=ComputeFogFactor(p.positionCS.z);return o;}
   half4 Frag(Varyings i):SV_Target
   {
    float2 uv=i.screen.xy/i.screen.w;
    float2 flow=i.positionWS.xz*.26+float2(_Time.y*.012,-_Time.y*.04);
    half3 a=UnpackNormal(SAMPLE_TEXTURE2D(_NormalMap,sampler_NormalMap,flow));
    half3 b=UnpackNormal(SAMPLE_TEXTURE2D(_NormalMap,sampler_NormalMap,flow*1.73+float2(-_Time.y*.02,0)));
    half3 normal=normalize(half3((a.x+b.x)*.22,1,(a.y+b.y)*.22));
    float depth=max(0,LinearEyeDepth(SampleSceneDepth(uv),_ZBufferParams)-i.eyeDepth);
    float2 distorted=uv+normal.xz*.008*saturate(depth);
    half3 bed=SampleSceneColor(distorted);
    half3 water=lerp(bed,_WaterColor.rgb,saturate(1-exp(-depth*1.5))*.85);
    half3 view=SafeNormalize(GetWorldSpaceViewDir(i.positionWS));
    half3 reflected=reflect(-view,normal);
    float2 skyUV=float2(atan2(reflected.z,reflected.x)*.15915494+.5,asin(clamp(reflected.y,-1,1))*.31830989+.5);
    half3 sky=SAMPLE_TEXTURE2D(_SkyTex,sampler_SkyTex,skyUV).rgb;
    half fresnel=.07+.70*pow(1-saturate(dot(view,normal)),4);
    half3 color=lerp(water,sky*.20,fresnel);
    half ripple=pow(saturate(dot(normal,normalize(half3(-.5,.9,.3)))),80);
    color+=ripple*.12;
    half edge=(1-smoothstep(.025,.25,depth))*smoothstep(0,.025,depth);
    half breakup=saturate(sin(flow.x*37+sin(flow.y*25))*sin(flow.y*43-_Time.y*1.5)*2+.3);
    color=lerp(color,half3(.82,.87,.83),edge*breakup*.25);
    return half4(MixFog(color,i.fog),1);
   }
   ENDHLSL
  }
 }
}


