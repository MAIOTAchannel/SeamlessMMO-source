// Flowing creek water for StarterTown (URP 17, forward, transparent queue).
// The creek mesh is a strip: U runs across the channel (0..1) and V runs downstream,
// so ripples, foam and flow are laid out in that space and converted to world space with a
// screen-derivative tangent frame. Requires the Depth and Opaque textures on the URP asset.
Shader "StarterTown/QualityCreek"
{
 Properties
 {
  [Header(Flow)]
  [Normal][NoScaleOffset]_NormalMap("Ripple normal",2D)="bump"{}
  _FlowUVMeters("UV to meters (x across, y downstream)",Vector)=(13.7,5,0,0)
  _FlowSpeed("Flow speed (m/s)",Float)=0.85
  _RippleTiling("Ripple size (m)",Float)=4
  _RippleStrength("Ripple strength",Range(0,2))=0.45
  _DetailTiling("Detail size (m)",Float)=0.9
  _DetailStrength("Detail strength",Range(0,2))=0.22
  _Smoothness("Smoothness",Range(0.5,1))=0.92
  _SurfaceVariation("Rough and calm patches",Range(0,1))=0.75
  _VariationSize("Patch size (m)",Float)=7

  [Header(Water Body)]
  _ShallowColor("Shallow scatter",Color)=(0.10,0.16,0.11,1)
  _DeepColor("Deep scatter",Color)=(0.015,0.045,0.04,1)
  _Absorption("Absorption per meter (RGB)",Vector)=(0.55,0.22,0.20,0)
  _ScatterDensity("Scatter density",Range(0,4))=0.35
  _DepthColorFalloff("Deep color falloff",Range(0.05,4))=0.7
  _RefractionStrength("Refraction",Range(0,0.08))=0.018
  _WetDarkening("Wet bed darkening",Range(0,0.5))=0.18

  [Header(Light)]
  _ReflectionStrength("Reflection",Range(0,1.5))=0.72
  _NightReflectionScale("Night reflection scale",Range(0,1))=0.55
  _SSRStrength("Screen space reflection",Range(0,1))=0.9
  _SunSpecular("Sun glint",Range(0,8))=3
  _CausticStrength("Caustics",Range(0,4))=0.55
  _CausticScale("Caustic size (m)",Float)=0.55
  _CausticDepthFade("Caustic fade depth (m)",Float)=1

  [Header(Foam)]
  _FoamColor("Foam",Color)=(0.82,0.85,0.83,1)
  _FoamTiling("Foam size (m)",Float)=1.1
  _ShoreFoamDepth("Shore foam depth (m)",Float)=0.3
  _ShoreFoamStrength("Shore foam",Range(0,1))=0.15
  _SlopeFoamStrength("Riffle foam on slopes",Range(0,3))=1
  _EdgeSoftness("Edge softness (m)",Float)=0.12
 }
 SubShader
 {
  Tags {"RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True"}
  Pass
  {
   Name "Creek" Tags {"LightMode"="UniversalForward"}
   ZWrite Off Cull Off
   HLSLPROGRAM
   #pragma target 3.5
   #pragma vertex Vert
   #pragma fragment Frag
   #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
   #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
   #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
   #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
   #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
   #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
   #pragma multi_compile_fog
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
   #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"

   TEXTURE2D(_NormalMap);SAMPLER(sampler_NormalMap);
   CBUFFER_START(UnityPerMaterial)
   float4 _FlowUVMeters;
   float _FlowSpeed,_RippleTiling,_RippleStrength,_DetailTiling,_DetailStrength,_Smoothness,_SurfaceVariation,_VariationSize;
   half4 _ShallowColor,_DeepColor;
   float4 _Absorption;
   float _ScatterDensity,_DepthColorFalloff,_RefractionStrength,_WetDarkening;
   float _ReflectionStrength,_NightReflectionScale,_SSRStrength,_SunSpecular,_CausticStrength,_CausticScale,_CausticDepthFade;
   half4 _FoamColor;
   float _FoamTiling,_ShoreFoamDepth,_ShoreFoamStrength,_SlopeFoamStrength,_EdgeSoftness;
   CBUFFER_END
   float _DayNightNightFactor;

   struct Attributes {float4 positionOS:POSITION;float3 normalOS:NORMAL;float2 uv:TEXCOORD0;};
   struct Varyings
   {
    float4 positionCS:SV_POSITION;
    float3 positionWS:TEXCOORD0;
    float2 uv:TEXCOORD1;
    float4 screen:TEXCOORD2;
    float eyeDepth:TEXCOORD3;
    half fog:TEXCOORD4;
    float3 normalWS:TEXCOORD5; // smooth vertex normal, used for the channel slope
   };

   Varyings Vert(Attributes input)
   {
    Varyings o;
    VertexPositionInputs p=GetVertexPositionInputs(input.positionOS.xyz);
    o.positionCS=p.positionCS;
    o.positionWS=p.positionWS;
    o.uv=input.uv;
    o.screen=ComputeScreenPos(p.positionCS);
    o.eyeDepth=-p.positionVS.z;
    o.fog=ComputeFogFactor(p.positionCS.z);
    float3 n=TransformObjectToWorldNormal(input.normalOS);
    o.normalWS=n.y<0?-n:n;
    return o;
   }

   // ---------- noise ----------
   float Hash21(float2 p){p=frac(p*float2(123.34,456.21));p+=dot(p,p+45.32);return frac(p.x*p.y);}
   float2 Hash22(float2 p){float n=Hash21(p);return float2(n,Hash21(p+n+17.17));}
   float ValueNoise(float2 p)
   {
    float2 i=floor(p),f=frac(p);
    float2 u=f*f*(3-2*f);
    return lerp(lerp(Hash21(i),Hash21(i+float2(1,0)),u.x),lerp(Hash21(i+float2(0,1)),Hash21(i+1),u.x),u.y);
   }
   float FoamNoise(float2 p)
   {
    float n=ValueNoise(p)*.55+ValueNoise(p*2.13+7.1)*.3+ValueNoise(p*4.37-3.3)*.15;
    return n;
   }
   // Animated Voronoi border distance (F2-F1): thin bright lines where cells meet look like caustics.
   float CausticCells(float2 p,float t)
   {
    float2 i=floor(p),f=frac(p);
    float f1=8,f2=8;
    [unroll] for(int y=-1;y<=1;y++)
    [unroll] for(int x=-1;x<=1;x++)
    {
     float2 g=float2(x,y);
     float2 h=Hash22(i+g);
     float2 c=g+.5+.42*sin(t*(.6+.5*h)+6.2831*h)-f;
     float d=dot(c,c);
     if(d<f1){f2=f1;f1=d;}else if(d<f2){f2=d;}
    }
    return sqrt(f2)-sqrt(f1);
   }
   float Caustic(float2 p,float t)
   {
    p+=float2(ValueNoise(p*.31+t*.07),ValueNoise(p*.31+5.2-t*.06))*1.6-.8;
    p+=float2(sin(p.y*1.7+t*.9),cos(p.x*1.5-t*.8))*.12;
    float a=saturate(1-CausticCells(p,t)*4);
    float b=saturate(1-CausticCells(p*1.37+float2(3.1,-1.7),t*1.21)*4);
    return pow(a,5)*.65+pow(a*b,3)*1.1;
   }

   // ---------- screen space reflection ----------
   // explicit LOD sampling: these run inside a dynamic loop where gradients are undefined
   float SceneEyeDepthLod(float2 uv){return LinearEyeDepth(SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture,sampler_CameraDepthTexture,UnityStereoTransformScreenSpaceTex(uv),0).r,_ZBufferParams);}
   half3 SceneColorLod(float2 uv){return SAMPLE_TEXTURE2D_X_LOD(_CameraOpaqueTexture,sampler_CameraOpaqueTexture,UnityStereoTransformScreenSpaceTex(uv),0).rgb;}
   half3 TraceReflection(float3 originWS,float3 dirWS,float jitter,out half hit)
   {
    hit=0;
    float stepLen=.25;
    float3 p=originWS+dirWS*stepLen*jitter;
    float3 prev=originWS;
    [loop] for(int s=0;s<22;s++)
    {
     prev=p;
     p+=dirWS*stepLen;
     stepLen*=1.22;
     float4 cs=TransformWorldToHClip(p);
     if(cs.w<=0)break;
     float4 sp=ComputeScreenPos(cs);
     float2 uv=sp.xy/sp.w;
     if(any(uv<0)||any(uv>1))break;
     float sceneEye=SceneEyeDepthLod(uv);
     float diff=cs.w-sceneEye;
     if(diff>0)
     {
      if(diff>stepLen*3+.4)continue; // passed behind a thin object
      float3 a=prev,b=p;
      [unroll] for(int r=0;r<4;r++)
      {
       float3 m=(a+b)*.5;
       float4 mcs=TransformWorldToHClip(m);
       float4 msp=ComputeScreenPos(mcs);
       float2 muv=msp.xy/msp.w;
       if(mcs.w>SceneEyeDepthLod(muv))b=m;else a=m;
      }
      float4 hcs=TransformWorldToHClip(b);
      float4 hsp=ComputeScreenPos(hcs);
      float2 huv=hsp.xy/hsp.w;
      float2 edge=saturate(min(huv,1-huv)*8);
      hit=edge.x*edge.y*(1-s/22.0);
      return SceneColorLod(huv);
     }
    }
    return 0;
   }

   half4 Frag(Varyings i,bool frontFace:SV_IsFrontFace):SV_Target
   {
    float t=_Time.y;
    float2 suv=i.screen.xy/i.screen.w;
    float3 camToSurf=i.positionWS-_WorldSpaceCameraPos;
    half3 V=SafeNormalize(-camToSurf);

    // --- tangent frame from screen derivatives (U across, V downstream, both in meters) ---
    float2 m=i.uv*_FlowUVMeters.xy;
    float3 dp1=ddx(i.positionWS),dp2=ddy(i.positionWS);
    float2 dm1=ddx(m),dm2=ddy(m);
    float3 geoN=cross(dp1,dp2);
    geoN=geoN*rsqrt(max(dot(geoN,geoN),1e-12));
    float3 dp2perp=cross(dp2,geoN),dp1perp=cross(geoN,dp1);
    float3 T=SafeNormalize(dp2perp*dm1.x+dp1perp*dm2.x);
    float3 B=SafeNormalize(dp2perp*dm1.y+dp1perp*dm2.y);
    float3 upN=geoN*(geoN.y<0?-1:1);
    if(dot(upN,upN)<.5)upN=float3(0,1,0);

    // --- ripples: elongated along the flow, two speeds plus a fine detail layer ---
    float flow=t*_FlowSpeed;
    float2 r1=float2(m.x,m.y-flow)/(_RippleTiling*float2(1,1.7));
    float2 r2=float2(m.x*.8+m.y*.35+5.3,m.y*.9-m.x*.3-flow*1.3)/(_RippleTiling*.63*float2(1,1.4));
    float2 r3=float2(m.x+sin(m.y*.7+t*.8)*.15,m.y-flow*1.6)/_DetailTiling;
    half3 n1=UnpackNormalScale(SAMPLE_TEXTURE2D(_NormalMap,sampler_NormalMap,r1),_RippleStrength);
    half3 n2=UnpackNormalScale(SAMPLE_TEXTURE2D(_NormalMap,sampler_NormalMap,r2),_RippleStrength);
    half3 n3=UnpackNormalScale(SAMPLE_TEXTURE2D(_NormalMap,sampler_NormalMap,r3),_DetailStrength);
    half3 nTS=normalize(half3(n1.xy+n2.xy+n3.xy,n1.z*n2.z*n3.z));
    // calm the far field so distant water reads as a smooth mirror instead of noise
    float distFade=saturate(1-length(camToSurf)/180);
    // riffles: where the channel drops faster the surface turns choppy and white
    // (vertex normals interpolate across rows, so this stays smooth where face normals would step)
    float3 smoothN=normalize(i.normalWS);
    float slope=length(smoothN.xz);
    float chop=smoothstep(.03,.12,slope);
    float steep=smoothstep(.07,.17,slope)*_SlopeFoamStrength;
    float patchN=FoamNoise(float2(m.x*.6,m.y-flow*.9)/_VariationSize);
    float rough=lerp(1,lerp(.3,1.35,smoothstep(.3,.72,patchN)),_SurfaceVariation);
    nTS.xy*=lerp(.35,1,distFade)*rough*(1+chop*.8);
    half3 N=normalize(T*nTS.x+B*nTS.y+upN*max(nTS.z,.2));

    // --- water column along the view ray ---
    float surfEye=i.eyeDepth;
    float sceneEye=LinearEyeDepth(SampleSceneDepth(suv),_ZBufferParams);
    float3 bedWS=_WorldSpaceCameraPos+camToSurf*(sceneEye/surfEye);
    float vDepth=max(0,i.positionWS.y-bedWS.y);

    // refraction (rejected where the offset lands on something in front of the water)
    float2 ruv=suv+(N.xz-upN.xz)*_RefractionStrength*saturate(vDepth*2)*saturate(12/surfEye+.25);
    float rEye=LinearEyeDepth(SampleSceneDepth(ruv),_ZBufferParams);
    if(rEye<surfEye){ruv=suv;rEye=sceneEye;}
    float3 bedR=_WorldSpaceCameraPos+camToSurf*(rEye/surfEye);
    float viewPath=length(camToSurf)*max(0,rEye/surfEye-1);
    float vDepthR=max(0,i.positionWS.y-bedR.y);

    // --- light ---
    Light mainLight=GetMainLight(TransformWorldToShadowCoord(i.positionWS));
    half surfShadow=mainLight.shadowAttenuation;
    half3 L=mainLight.direction;
    half sunUp=saturate(L.y);
    half3 ambient=SampleSH(upN);
    half3 diffuseLight=ambient+mainLight.color*sunUp*surfShadow;

    // --- bed seen through the water: absorption + caustics ---
    half3 bed=SampleSceneColor(ruv);
    half wet=1-_WetDarkening*saturate(vDepthR/.04);
    bed=lerp(Luminance(bed).xxx,bed,1.12)*wet;
    float2 cp=(bedR.xz+N.xz*.35+L.xz*vDepthR)/_CausticScale;
    float ct=t*1.1;
    half3 caustic=half3(Caustic(cp+float2(.006,0),ct),Caustic(cp,ct),Caustic(cp-float2(.006,0),ct));
    half bedShadow=MainLightRealtimeShadow(TransformWorldToShadowCoord(bedR));
    half causticMask=distFade*smoothstep(.02,.18,vDepthR)*exp(-vDepthR/_CausticDepthFade)*bedShadow*sunUp;
    bed+=bed*caustic*mainLight.color*(_CausticStrength*causticMask);

    half3 transmittance=exp(-_Absorption.rgb*(viewPath+vDepthR));
    half3 scatterColor=lerp(_ShallowColor.rgb,_DeepColor.rgb,saturate(1-exp(-vDepthR*_DepthColorFalloff)));
    half scatterAmount=1-exp(-_ScatterDensity*(viewPath+vDepthR*.5));
    half3 under=bed*transmittance+scatterColor*diffuseLight*scatterAmount;
    // forward scattering: the sun glows through thin water when looking towards it
    half forward=pow(saturate(dot(-V,L)*.5+.5),6)*sunUp*surfShadow;
    under+=_ShallowColor.rgb*mainLight.color*forward*scatterAmount*.6;

    // --- reflection: probes + screen space hits ---
    half night=saturate(_DayNightNightFactor);
    half NdotV=saturate(dot(N,V));
    half3 R=reflect(-V,N);
    R.y=abs(R.y);
    half perceptualRoughness=(1-_Smoothness)*lerp(.7,1.3,saturate(rough-.3));
    half3 probe=GlossyEnvironmentReflection(R,i.positionWS,perceptualRoughness,1,suv);
    // Static cubemaps hold daytime sky; blend to directional night ambient so night water matches the dark sky.
    half3 nightSky=max((half3)0,SampleSH(R))*lerp(1.15,.25,pow(saturate(R.y),.65));
    half3 env=lerp(probe,nightSky,smoothstep(0,.85,night));
    half ssrHit=0;
    half3 ssr=0;
    if(_SSRStrength>0)
    {
     float jitter=InterleavedGradientNoise(i.positionCS.xy,0);
     ssr=TraceReflection(i.positionWS+upN*.02,R,jitter,ssrHit);
    }
    half reflScale=_ReflectionStrength*lerp(1,_NightReflectionScale,night);
    half3 reflection=lerp(env,ssr,ssrHit*_SSRStrength)*reflScale;
    half fresnel=(.02+.80*pow(1-NdotV,5))*lerp(1,.75,night);

    // --- sun glint (GGX, as URP's minimal BRDF) ---
    half3 H=SafeNormalize(L+V);
    half NdotH=saturate(dot(N,H)),LdotH=saturate(dot(L,H)),NdotL=saturate(dot(N,L));
    half roughness=max(perceptualRoughness*perceptualRoughness,.002);
    half rough2=roughness*roughness;
    half d=NdotH*NdotH*(rough2-1)+1.00001;
    half specTerm=min(rough2/(d*d*max(.1,LdotH*LdotH)*(roughness*4+2)),400);
    half3 sun=specTerm*.02*mainLight.color*NdotL*surfShadow*(_SunSpecular*lerp(1,.25,night));

    half3 color=lerp(under,reflection,fresnel)+sun;

    // --- foam: soft shoreline and riffles where the bed drops ---
    float2 fm=float2(m.x,m.y-flow*.95)/_FoamTiling;
    float foamN=FoamNoise(fm*float2(1.6,.55));
    float foamN2=FoamNoise(float2(m.x,m.y-flow*1.25)/(_FoamTiling*.55)*float2(1.4,.5)+3.7);
    float shore=saturate(1-vDepth/_ShoreFoamDepth);
    float shoreBreak=FoamNoise(float2(m.x,m.y-flow*.6)/(_FoamTiling*.35)+11.3);
    float shoreFoam=saturate((foamN*.6+shoreBreak*.6-(1-shore)*1.1-.15)*3.5)*shore*_ShoreFoamStrength;
    // streaks stretched downstream; even the steepest drop keeps gaps of clear water
    float streak=FoamNoise(float2(m.x,m.y-flow*1.4)/(_FoamTiling*.5)*float2(2.2,.28)+21.7);
    float riffle=saturate((streak*.75+foamN2*.4-(1.02-saturate(steep)*.5-chop*.08))*3.2)*saturate(steep*1.2+chop*.3)*.85;
    float foam=saturate(max(shoreFoam,riffle*.75));
    half3 foamLit=_FoamColor.rgb*(ambient+mainLight.color*sunUp*(surfShadow*.85+.15));
    color=lerp(color,foamLit,foam*.85);

    // fade into the bank where the water gets paper thin
    half edge=smoothstep(0,max(_EdgeSoftness,1e-3),vDepth);
    color=lerp(SampleSceneColor(suv),color,edge);
    color=MixFog(color,i.fog);
    return half4(color,1);
   }
   ENDHLSL
  }
 }
}
