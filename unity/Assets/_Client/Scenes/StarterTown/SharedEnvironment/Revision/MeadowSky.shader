Shader "StarterMeadow/SunnyCloudSky"
{
 Properties { _CloudTex("Cloud detail",2D)="white"{} }
 SubShader {
 Tags {"Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox"}
 Cull Off ZWrite Off
 Pass {HLSLPROGRAM
 #pragma vertex Vert
 #pragma fragment Frag
 #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
 TEXTURE2D(_CloudTex);SAMPLER(sampler_CloudTex);
 struct A {float4 positionOS:POSITION;};struct V {float4 positionCS:SV_POSITION;float3 direction:TEXCOORD0;};
 V Vert(A v){V o;o.positionCS=TransformObjectToHClip(v.positionOS.xyz);o.direction=v.positionOS.xyz;return o;}
 half4 Frag(V i):SV_Target{
 float3 d=normalize(i.direction);float h=saturate(d.y);float2 uv=d.xz/max(d.y+.12,.08)*.15+float2(.21,.37);
 float n=SAMPLE_TEXTURE2D(_CloudTex,sampler_CloudTex,uv).r*.7+SAMPLE_TEXTURE2D(_CloudTex,sampler_CloudTex,uv*2.7+.34).r*.22+SAMPLE_TEXTURE2D(_CloudTex,sampler_CloudTex,uv*7.1).r*.08;
 float clouds=smoothstep(.68,.86,n)*smoothstep(-.03,.08,d.y);
 half3 blue=lerp(half3(.59,.76,.94),half3(.075,.28,.64),pow(h,.45));
 half3 white=lerp(half3(.38,.48,.62),half3(.96,.94,.88),smoothstep(.62,.94,n));
 half3 color=lerp(blue,white,clouds);if(d.y<0)color=lerp(half3(.48,.61,.69),half3(.27,.38,.31),saturate(-d.y*3));return half4(color,1);
 }
 ENDHLSL}
 }
}

