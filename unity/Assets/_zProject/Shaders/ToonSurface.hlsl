#ifndef SEAMLESS_TOON_SURFACE_INCLUDED
#define SEAMLESS_TOON_SURFACE_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
TEXTURE2D(_EmissionMap); SAMPLER(sampler_EmissionMap);
TEXTURE2D(_RampMap); SAMPLER(sampler_RampMap);
TEXTURE2D(_OutlineMask); SAMPLER(sampler_OutlineMask);
TEXTURE2D(_FaceShadowMap); SAMPLER(sampler_FaceShadowMap);
float _ToonDebugMode;
float _ToonNightGrade;
#if defined(TOON_CHARACTER)
float _DayNightNightFactor;
#endif
// Global override is sin(elevation); zero selects the default 55 degree limit.
float _ToonBandMaxElevationSin;
TEXTURE2D_SHADOW(_CharacterSelfShadowMap);
float4x4 _CharacterSelfShadowMatrix;
float4 _CharacterSelfShadowParams;
CBUFFER_START(UnityPerMaterial)
float4 _BaseMap_ST, _BumpMap_ST, _EmissionMap_ST;
half4 _BaseColor, _ShadeColor, _EmissionColor, _RimColor, _SpecColor, _OutlineColor;
half4 _FaceShadowTint;
float4 _FaceHeadForward, _FaceHeadRight;
half _BumpScale, _ShadeThreshold, _ShadeSmooth, _ShadowStrength, _Cutoff, _Cull, _AlphaClip;
half _RampStrength, _FaceNormalBlend, _SpecSize, _SpecSmooth, _RimPower, _RimThreshold, _OutlineWidth, _HairHighlight;
half _FaceSphericalNormal, _FaceLightBias, _FaceBrightness;
half _FaceShadowEnable, _FaceShadowSoftness, _FaceShadowFloor, _FaceSideThresholdBias, _FaceShadowLift, _FaceHairShadowStrength, _FaceHairShadowOffset, _FaceShadowAngleAdvance;
half _SurfaceSpecular, _SurfaceSmoothness, _EyeShadowLift, _SelfShadowStrength;
half _MinAmbient, _MinShadeLight, _MinBaseLight, _EmissionNightOnly;
CBUFFER_END
struct ToonAttributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; float4 tangentOS : TANGENT; float2 uv : TEXCOORD0; half4 color : COLOR; UNITY_VERTEX_INPUT_INSTANCE_ID };
struct ToonVaryings { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; half3 normalWS : TEXCOORD1; half4 tangentWS : TEXCOORD2; float2 uv : TEXCOORD3; half fog : TEXCOORD4; UNITY_VERTEX_INPUT_INSTANCE_ID UNITY_VERTEX_OUTPUT_STEREO };
ToonVaryings ToonVertex(ToonAttributes v) {
 ToonVaryings o = (ToonVaryings)0; UNITY_SETUP_INSTANCE_ID(v); UNITY_TRANSFER_INSTANCE_ID(v,o); UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
 VertexPositionInputs p=GetVertexPositionInputs(v.positionOS.xyz); VertexNormalInputs n=GetVertexNormalInputs(v.normalOS,v.tangentOS);
 o.positionCS=p.positionCS; o.positionWS=p.positionWS; o.normalWS=n.normalWS; o.tangentWS=half4(n.tangentWS,v.tangentOS.w*GetOddNegativeScale()); o.uv=v.uv; o.fog=ComputeFogFactor(p.positionCS.z); return o;
}
half4 ToonBase(float2 uv) { half4 c=SAMPLE_TEXTURE2D(_BaseMap,sampler_BaseMap,TRANSFORM_TEX(uv,_BaseMap))*_BaseColor;
#if defined(_ALPHATEST_ON)
 clip(c.a-_Cutoff);
#endif
 return c; }
half ToonBandValue(half3 n, half3 l) { half h=saturate(dot(n,l)*0.5h+0.5h);
#if defined(TOON_CHARACTER)
 h=saturate(h+0.14h*(1.0h-saturate(_ToonNightGrade)));
#endif
 half band=smoothstep(_ShadeThreshold-_ShadeSmooth,_ShadeThreshold+_ShadeSmooth,h);
#if defined(TOON_CHARACTER)
 half rampH=saturate(h+(0.5h-_ShadeThreshold)*(1.0h-saturate(_ToonNightGrade)));
 return lerp(band,SAMPLE_TEXTURE2D_LOD(_RampMap,sampler_RampMap,float2(rampH,0.5),0).r,_RampStrength);
#else
 return band;
#endif
}
half3 ToonAdditional(Light l, half3 n, half3 albedo) { return albedo*l.color*ToonBandValue(n,l.direction)*l.distanceAttenuation*l.shadowAttenuation; }
#if defined(TOON_CHARACTER)
half3 ToonRim(Light light, half3 n, half3 view, half fresnel) {
 half backlight=smoothstep(-0.2h,0.5h,dot(-view,light.direction));
 half facingLight=saturate(dot(n,light.direction)*0.5h+0.5h);
 return 4.5h*_RimColor.rgb*light.color*fresnel*backlight*facingLight*light.distanceAttenuation*light.shadowAttenuation;
}
half SampleCharacterSelfShadow(float3 positionWS)
{
 if(_CharacterSelfShadowParams.x<0.5) return 1.0h;
 float4 coord=mul(_CharacterSelfShadowMatrix,float4(positionWS,1.0));
 coord.xyz/=max(coord.w,1e-5);
 if(coord.x<=0.001||coord.x>=0.999||coord.y<=0.001||coord.y>=0.999||coord.z<=0.001||coord.z>=0.999) return 1.0h;
 float2 edge=min(coord.xy,1.0-coord.xy);
 half fade=saturate(min(edge.x,edge.y)*12.0);
 float o=_CharacterSelfShadowParams.y*_CharacterSelfShadowParams.z;
 real4 taps;
 taps.x=SAMPLE_TEXTURE2D_SHADOW(_CharacterSelfShadowMap,sampler_LinearClampCompare,coord.xyz+float3(-o,-o,0));
 taps.y=SAMPLE_TEXTURE2D_SHADOW(_CharacterSelfShadowMap,sampler_LinearClampCompare,coord.xyz+float3( o,-o,0));
 taps.z=SAMPLE_TEXTURE2D_SHADOW(_CharacterSelfShadowMap,sampler_LinearClampCompare,coord.xyz+float3(-o, o,0));
 taps.w=SAMPLE_TEXTURE2D_SHADOW(_CharacterSelfShadowMap,sampler_LinearClampCompare,coord.xyz+float3( o, o,0));
 half s=smoothstep(0.25h,0.75h,(half)dot(taps,0.25));
 return lerp(1.0h,s,fade);
}
#endif
half4 ToonFragment(ToonVaryings i) : SV_Target {
 UNITY_SETUP_INSTANCE_ID(i); UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
 half4 base=ToonBase(i.uv); half3 n=normalize(i.normalWS);
#if defined(_NORMALMAP)
 half3 bitangent=i.tangentWS.w*cross(n,i.tangentWS.xyz); half3 t=UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap,sampler_BumpMap,TRANSFORM_TEX(i.uv,_BumpMap)),_BumpScale); n=normalize(TransformTangentToWorld(t,half3x3(i.tangentWS.xyz,bitangent,n)));
#endif
 Light main=GetMainLight(TransformWorldToShadowCoord(i.positionWS));
#if defined(TOON_CHARACTER)
 half3 face=normalize(TransformObjectToWorldDir(float3(0,0,1)));
 if(_FaceSphericalNormal>0.001h) {
  half3 sphere=n;
  face=normalize(lerp(face,sphere,_FaceSphericalNormal));
  face=normalize(lerp(face,main.direction,_FaceLightBias));
 }
 n=normalize(lerp(n,face,_FaceNormalBlend));
#endif
 half3 bandDirection=main.direction;
#if defined(TOON_CHARACTER)
 // The light and its shadow map remain unchanged; only the drawn band direction is capped.
 float limit=_ToonBandMaxElevationSin>0.0 ? saturate(_ToonBandMaxElevationSin) : 0.81915204;
 if (bandDirection.y>limit) {
  // A small bias near zenith provides a continuous azimuth as the sun crosses overhead.
  float2 horizontal=bandDirection.xz;
  float zenithWeight=1.0-smoothstep(0.0,0.16,length(horizontal));
  horizontal+=zenithWeight*float2(0.08,0.02);
  horizontal=dot(horizontal,horizontal)>1e-8 ? normalize(horizontal) : float2(1,0);
  half3 capped=half3(horizontal.x*sqrt(1.0-limit*limit),limit,horizontal.y*sqrt(1.0-limit*limit));
  bandDirection=normalize(lerp(capped,bandDirection,saturate(_ToonNightGrade)));
 }
#endif
 half band=ToonBandValue(n,bandDirection);
#if defined(TOON_CHARACTER)
 if (_FaceShadowEnable > 0.001h) {
  // Match the body band direction; return to the physical light as night grade rises.
  half3 faceDirection=bandDirection;
  float3 objectLight=TransformWorldToObjectDir(faceDirection, true);
  float horizontal=length(faceDirection.xz);
  if (_FaceHeadForward.w>0.5 && _FaceHeadRight.w>0.5) {
   float3 f=normalize(_FaceHeadForward.xyz), r=normalize(_FaceHeadRight.xyz);
   float3 up=normalize(cross(f,r));
   objectLight=float3(dot(faceDirection,r),dot(faceDirection,up),dot(faceDirection,f));
   horizontal=length(objectLight.xz);
  }
  // Azimuth is undefined at the zenith; fade it out rather than flicker or darken the entire face.
  float angle=abs(atan2(objectLight.x,objectLight.z))*0.318309886*smoothstep(0.02,0.15,horizontal);
  half4 faceShadow=SAMPLE_TEXTURE2D(_FaceShadowMap,sampler_FaceShadowMap,i.uv);
  half threshold=clamp(objectLight.x>=0.0 ? faceShadow.r : faceShadow.g,0.20h,0.55h)-_FaceShadowAngleAdvance;
  threshold+=_FaceSideThresholdBias*smoothstep(0.25h,0.50h,angle);
  half softness=max(_FaceShadowSoftness,0.001h);
  half faceBand=lerp(_FaceShadowFloor,1.0h,1.0h-smoothstep(threshold-softness,threshold+softness,angle));
  float2 shift=float2(objectLight.x,-objectLight.y)*_FaceHairShadowOffset;
  half hair=SAMPLE_TEXTURE2D(_FaceShadowMap,sampler_FaceShadowMap,i.uv+shift).b;
  faceBand*=1.0h-hair*_FaceHairShadowStrength;
  band=lerp(band,faceBand,_FaceShadowEnable);
 }
#endif
#if defined(TOON_CHARACTER)
 half selfShadowAtten=lerp(1.0h,SampleCharacterSelfShadow(i.positionWS),_SelfShadowStrength);
 band*=selfShadowAtten;
#endif
 band*=lerp(1.0h,main.shadowAttenuation,_ShadowStrength);
#if defined(TOON_CHARACTER) && defined(_TOON_DEBUG_BAND)
 return band>0.8h ? half4(1,0,0,1) : (band>0.3h ? half4(0,1,0,1) : half4(0,0,1,1));
#endif
#if defined(TOON_CHARACTER)
 half nightGrade=saturate(_ToonNightGrade);
 half3 shadowAlbedo=lerp(base.rgb,dot(base.rgb,half3(0.2126h,0.7152h,0.0722h)).xxx,nightGrade)*_ShadeColor.rgb;
 shadowAlbedo=lerp(shadowAlbedo,base.rgb*_FaceShadowTint.rgb,_FaceShadowEnable*_FaceShadowLift);
 shadowAlbedo=lerp(shadowAlbedo,base.rgb,_EyeShadowLift);
 half3 ambient=max(SampleSH(n),_MinAmbient.xxx);
 half3 nightColor=base.rgb*ambient*lerp(0.25h,1.0h,band)+main.color*main.distanceAttenuation*main.shadowAttenuation*lerp(shadowAlbedo,base.rgb,band);
 half3 view=SafeNormalize(GetWorldSpaceViewDir(i.positionWS));
 half halfLambert=saturate(dot(n,main.direction)*0.5h+0.5h);
 half softBand=smoothstep(0.35h,0.80h,band);
 half3 dayShadow=lerp(max(ambient,_MinShadeLight.xxx),max(ambient,_MinShadeLight.xxx)*half3(0.70h,0.72h,1.0h),0.25h);
 dayShadow=lerp(dayShadow,_FaceShadowTint.rgb,_FaceShadowEnable*_FaceShadowLift);
 dayShadow=lerp(dayShadow,half3(1.0h,0.92h,0.88h),_EyeShadowLift);
 half3 dayColor=base.rgb*(ambient+main.color*main.distanceAttenuation*main.shadowAttenuation*(lerp(dayShadow,1.0h.xxx,softBand))*(0.55h+0.45h*halfLambert));
 #if defined(_SCREEN_SPACE_OCCLUSION)
 AmbientOcclusionFactor ao=GetScreenSpaceAmbientOcclusion(GetNormalizedScreenSpaceUV(i.positionCS));
 dayColor*=lerp(0.55h,1.0h,ao.indirectAmbientOcclusion);
 #endif
 half3 color=lerp(dayColor,nightColor,nightGrade);
 half3 halfVector=SafeNormalize(view+main.direction);
 half surfaceSpec=pow(saturate(dot(n,halfVector)),lerp(12.0h,128.0h,_SurfaceSmoothness))*main.shadowAttenuation*main.distanceAttenuation*selfShadowAtten;
 half3 reflected=GlossyEnvironmentReflection(reflect(-view,n),i.positionWS,1.0h-_SurfaceSmoothness,1.0h,GetNormalizedScreenSpaceUV(i.positionCS));
 color+=lerp(1.0h,0.15h,nightGrade)*_SurfaceSpecular*(main.color*surfaceSpec+reflected*0.12h);
 half rim=pow(1.0h-saturate(dot(n,view)),max(0.5h,_RimPower*0.45h));
 half fresnel=smoothstep(_RimThreshold*0.7h,1.0h,rim);
 half3 rimColor=ToonRim(main,n,view,fresnel);
 rimColor=lerp(main.color*fresnel*0.12h*main.shadowAttenuation,rimColor,nightGrade);
#else
 half3 color=base.rgb*(SampleSH(n)+main.color*lerp(_ShadeColor.rgb,1.0h.xxx,band));
#endif
#if defined(_ADDITIONAL_LIGHTS)
 InputData inputData=(InputData)0; inputData.positionWS=i.positionWS; inputData.normalizedScreenSpaceUV=GetNormalizedScreenSpaceUV(i.positionCS);
 #if USE_CLUSTER_LIGHT_LOOP
 [loop] for(uint li=0; li<min(URP_FP_DIRECTIONAL_LIGHTS_COUNT,MAX_VISIBLE_LIGHTS);li++) { Light l=GetAdditionalLight(li,i.positionWS,half4(1,1,1,1)); color+=ToonAdditional(l,n,base.rgb);
 #if defined(TOON_CHARACTER)
 rimColor+=ToonRim(l,n,view,fresnel)*nightGrade;
 #endif
 }
 #endif
 uint count=GetAdditionalLightsCount(); LIGHT_LOOP_BEGIN(count) Light l=GetAdditionalLight(lightIndex,i.positionWS,half4(1,1,1,1)); color+=ToonAdditional(l,n,base.rgb);
 #if defined(TOON_CHARACTER)
 rimColor+=ToonRim(l,n,view,fresnel)*nightGrade;
 #endif
 LIGHT_LOOP_END
#endif
#if defined(TOON_CHARACTER)
 // Keep cast-shadow hue readable over saturated albedo without changing its texture.
 half shadowValue=dot(color,half3(0.2126h,0.7152h,0.0722h));
 half3 nightShadowHue=lerp(shadowValue*half3(0.25h,0.32h,0.7h),color*_FaceShadowTint.rgb,_FaceShadowEnable*_FaceShadowLift);
 nightShadowHue=lerp(nightShadowHue,color,_EyeShadowLift);
 color=lerp(color,lerp(nightShadowHue,color,band),nightGrade);
 color=max(color,base.rgb*_MinBaseLight*(1.0h-nightGrade));
 color*=lerp(1.0h,_FaceBrightness,_FaceSphericalNormal);
 color*=lerp(1.0h,1.12h,saturate(_DayNightNightFactor));
 rimColor*=lerp(1.0h,0.4h,band)*(1.0h-saturate(_FaceNormalBlend));
 half3 h=SafeNormalize(view+main.direction);
 half3 tangent=SafeNormalize(i.tangentWS.xyz); half anisotropy=sqrt(saturate(1.0h-dot(tangent,h)*dot(tangent,h)));
 half specSmooth=max(_SpecSmooth,0.04h);
 half spec=smoothstep(1.0h-_SpecSize-specSmooth,1.0h-_SpecSize+specSmooth,pow(anisotropy,32)); color+=_HairHighlight*_SpecColor.rgb*main.color*spec*main.distanceAttenuation*main.shadowAttenuation*selfShadowAtten;
 if(_ToonDebugMode>2.5) return half4(0,0,0,1);
 if(_ToonDebugMode>1.5) return half4(rimColor,1);
 if(_ToonDebugMode<0.5) color+=rimColor;
#endif
 half emissionFactor=1.0h;
#if defined(TOON_CHARACTER)
 emissionFactor=lerp(1.0h,saturate(_ToonNightGrade),_EmissionNightOnly);
#endif
 color+=SAMPLE_TEXTURE2D(_EmissionMap,sampler_EmissionMap,TRANSFORM_TEX(i.uv,_EmissionMap)).rgb*_EmissionColor.rgb*emissionFactor; return half4(MixFog(color,i.fog),base.a);
}
struct ToonDepthVaryings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; half3 normalWS : TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID UNITY_VERTEX_OUTPUT_STEREO };
ToonDepthVaryings ToonDepthVertex(ToonAttributes v) { ToonDepthVaryings o=(ToonDepthVaryings)0; UNITY_SETUP_INSTANCE_ID(v); UNITY_TRANSFER_INSTANCE_ID(v,o); UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o); o.positionCS=TransformObjectToHClip(v.positionOS.xyz); o.normalWS=TransformObjectToWorldNormal(v.normalOS); o.uv=v.uv; return o; }
float3 _LightDirection, _LightPosition;
ToonDepthVaryings ToonShadowVertex(ToonAttributes v) { ToonDepthVaryings o=ToonDepthVertex(v); float3 p=TransformObjectToWorld(v.positionOS.xyz); float3 n=TransformObjectToWorldNormal(v.normalOS);
#if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
 float3 l=normalize(_LightPosition-p);
#else
 float3 l=_LightDirection;
#endif
 o.positionCS=TransformWorldToHClip(ApplyShadowBias(p,n,l));
o.positionCS=ApplyShadowClamping(o.positionCS);
 return o; }
half4 ToonDepthFragment(ToonDepthVaryings i) : SV_Target { UNITY_SETUP_INSTANCE_ID(i); ToonBase(i.uv); return 0; }
half4 ToonNormalsFragment(ToonDepthVaryings i) : SV_Target { UNITY_SETUP_INSTANCE_ID(i); ToonBase(i.uv); return half4(normalize(i.normalWS),0); }
struct ToonOutlineVaryings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; half fog : TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID UNITY_VERTEX_OUTPUT_STEREO };
ToonOutlineVaryings ToonOutlineVertex(ToonAttributes v) { ToonOutlineVaryings o=(ToonOutlineVaryings)0; UNITY_SETUP_INSTANCE_ID(v); UNITY_TRANSFER_INSTANCE_ID(v,o); UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o); float4 p=TransformObjectToHClip(v.positionOS.xyz); float3 n=TransformObjectToWorldNormal(v.normalOS); float2 d=mul((float3x3)UNITY_MATRIX_VP,n).xy; d=dot(d,d)>1e-8?normalize(d):float2(0,0); float mask=SAMPLE_TEXTURE2D_LOD(_OutlineMask,sampler_OutlineMask,TRANSFORM_TEX(v.uv,_BaseMap),0).r; float outlineDistance=distance(GetCameraPositionWS(),TransformObjectToWorld(v.positionOS.xyz)); p.xy+=d*_OutlineWidth*0.40*rcp(1.0+outlineDistance*0.025)*mask*v.color.a*2*p.w/_ScreenParams.xy; o.positionCS=p; o.uv=v.uv; o.fog=ComputeFogFactor(p.z); return o; }
half4 ToonOutlineFragment(ToonOutlineVaryings i) : SV_Target { UNITY_SETUP_INSTANCE_ID(i); half4 base=ToonBase(i.uv); clip(_OutlineWidth-0.001); return half4(MixFog(max(base.rgb*0.3h,_OutlineColor.rgb*0.5h),i.fog),1); }
#endif
