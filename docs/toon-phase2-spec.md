# トゥーン フェーズ2 仕様書（調整・マットキャップ・環境/Terrain）

最終確認: 2026-12-04（develop 6876b29f）

パスの `Assets/`、`Packages/`、`ProjectSettings/` はUnityプロジェクト `unity/` を基準とする。今回の確認はソース照合であり、以下の受入条件の実行済み合格を意味しない。


URP 17.3.0 / Unity 6000.3.21f1 / Linear / Forward+。コメントは日本語・UTF-8。エンコード変更禁止。
既存 `Custom/ToonLit`（`Assets/_zProject/Shaders/ToonLit.shader`, guid `6e8ebd646d7f446ba3a5427bca22b368`）を含む描画構成を扱う。現在は通常メッシュとTerrainで照明includeが分かれる。

## 既存アセットのGUID（参照維持）

| ファイル | GUID | importer |
|---|---|---|
| `Assets/_zProject/Shaders/ToonLighting.hlsl` | `c32fa41ea9024e07baeb7e39fae61b39` | ShaderInclude |
| `Assets/_zProject/Shaders/ToonEnvironment.shader` | `804a2c9069124996b053335e654d5c26` | Shader (fileID 4800000) |
| `Assets/_zProject/Shaders/ToonTerrain.shader` | `27a3260f2c184b7cbdf25ea314432cb2` | Shader |
| `Assets/_zProject/Materials/ToonGround.mat` | `466a6c37392742f1bbb57fbc453922f7` | NativeFormat (fileID 2100000) |

参照テクスチャ: Matcap.png = `b9bb373b8e65eb040876d5ae2d904ffe`。

---

## 1. ToonLighting.hlsl（Terrain照明インクルード）

現在はToonTerrainが使用する。ToonLit/ToonEnvironmentは `ToonSurface.hlsl` を使用する。**spec/rim/matcap/outline は含めない**（拡散トーンと受影・追加ライト・グレーディングのみ）。
インクルード側シェーダーは CBUFFER に `_ShadeColor(half4) _ShadeThreshold _ShadeSmooth _ShadowStrength _Saturation _Brightness(half)` を持つ前提。

```hlsl
#ifndef TOON_LIGHTING_INCLUDED
#define TOON_LIGHTING_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

half ToonStep(half v, half thr, half sm){ return smoothstep(thr-sm, thr+sm, v); }

// ハーフランバートのセル段差(0=影/1=光)。lightDirが0なら真上からの光とみなす(光源不在対策)
half ToonBand(half3 N, half3 L){
    L = (dot(L,L) > 1.0e-4h) ? L : half3(0,1,0);
    return ToonStep(dot(N,L)*0.5h+0.5h, _ShadeThreshold, _ShadeSmooth);
}

// メインはlerpでトーンを作り、追加ライトは加算。影は段差後に乗算。
// screenUV は追加ライト(Forward+)用。shadowは _RECEIVE_SHADOWS_OFF と _ShadowStrength で制御。
half3 ToonDiffuse(half3 albedo, half3 N, float3 positionWS, float2 screenUV){
    #if defined(_RECEIVE_SHADOWS_OFF)
        Light mainLight = GetMainLight();
        half shadowAtten = 1.0h;
    #else
        Light mainLight = GetMainLight(TransformWorldToShadowCoord(positionWS));
        half shadowAtten = lerp(1.0h, mainLight.shadowAttenuation, _ShadowStrength);
    #endif
    half lit = ToonBand(N, mainLight.direction) * shadowAtten;

    half3 ambientFlat = SampleSH(half3(0,1,0));
    half3 sceneTone = max(mainLight.color, ambientFlat);
    sceneTone /= max(max(sceneTone.r, max(sceneTone.g, sceneTone.b)), 1.0h); // HDR上限正規化
    half3 color = albedo * sceneTone * lerp(_ShadeColor.rgb, half3(1,1,1), lit);

    #if defined(_ADDITIONAL_LIGHTS)
        InputData inputData = (InputData)0;
        inputData.positionWS = positionWS;
        inputData.normalizedScreenSpaceUV = screenUV;
        #if USE_CLUSTER_LIGHT_LOOP
        [loop] for(uint di=0; di<min(URP_FP_DIRECTIONAL_LIGHTS_COUNT, MAX_VISIBLE_LIGHTS); di++){
            Light l = GetAdditionalLight(di, positionWS, half4(1,1,1,1));
            color += albedo * l.color * (ToonBand(N,l.direction)*l.distanceAttenuation*l.shadowAttenuation);
        }
        #endif
        uint cnt = GetAdditionalLightsCount();
        LIGHT_LOOP_BEGIN(cnt)
            Light l = GetAdditionalLight(lightIndex, positionWS, half4(1,1,1,1));
            color += albedo * l.color * (ToonBand(N,l.direction)*l.distanceAttenuation*l.shadowAttenuation);
        LIGHT_LOOP_END
    #endif
    return color;
}

// 彩度・明度グレーディング（BPの鮮やかさ）。fog適用前に通す
half3 ToonGrade(half3 c){
    half luma = dot(c, half3(0.2126h,0.7152h,0.0722h));
    return max(0.0h, lerp(luma.xxx, c, _Saturation) * _Brightness);
}
#endif
```

`.meta`（ShaderInclude）例:
```
fileFormatVersion: 2
guid: c32fa41ea9024e07baeb7e39fae61b39
ShaderIncludeImporter:
  externalObjects: {}
  userData:
  assetBundleName:
  assetBundleVariant:
```

---

## 2. ToonLit.shader（現行の材質契約）

旧MatCap実装は描画再構築で置換済み（2026-11-18, `21db028d`）。`_MATCAP`、`_MatCapTex`、`_MatCapStrength`、`_MatCapAdditive` とToonLitのSaturation/Brightnessを追加する旧手順は適用しない。

現行の型・範囲・既定値を以下に示す。shaderのCBUFFERと関数は `ToonSurface.hlsl` にあり、キャラクターは `TOON_CHARACTER` を定義する。旧 `SpecAndRim` の二重ライト取得方式ではない。

```shaderlab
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
```

顔方向は `Assets/_Client/Scripts/ToonFaceHeadDirection.cs` が頭ボーンのbind poseを基準に設定する。顔の影閾値と髪の投影マスクは `Assets/Editor/Toon/ToonFaceShadowBake.cs`、顔法線は `ToonFaceNormalBake.cs` に処理がある。材質ごとの実際の値は `Assets/_zProject/Materials/ConvertedToon/` を参照する。

Forward、Outline、ShadowCaster、DepthOnly、DepthNormalsに加えCharacterSelfShadowパスを持つ。髪の異方性ハイライト、表面specular、目のshadow lift、顔の影、夜だけのEmissionがある。詳細な照明計算は `toon-shader-spec.md` を参照。

---

## 3. ToonEnvironment.shader（通常メッシュ用）

`Custom/ToonEnvironment`。SubShaderタグは ToonLit と同様（Opaque/UniversalPipeline）。MatCapなし。Outline/Rim関連のプロパティは残るが、Outlineパスとキャラクター専用処理は持たない。
- Properties: `_BaseMap _BaseColor _BumpMap _BumpScale _ShadeColor _ShadeThreshold _ShadeSmooth _ShadowStrength _AlphaClip _Cutoff _Cull _EmissionMap _EmissionColor _RampMap _RampStrength _FaceNormalBlend _SpecColor _SpecSize _SpecSmooth _RimColor _RimPower _RimThreshold _OutlineWidth _OutlineColor _OutlineMask`
- CBUFFER に同名を保持（SRP Batcher）。
- パス: **UniversalForwardOnly / ShadowCaster / DepthOnly / DepthNormals**（ToonLit から outline 以外を流用）。Forward は:
  ```hlsl
  // ToonSurface.hlslの非TOON_CHARACTER分岐
  half3 color = base.rgb * (SampleSH(n) + main.color * lerp(_ShadeColor.rgb, 1.0h.xxx, band));
  // 追加ライト・EmissionMap等を加算しMixFogで出力
  ```
- 旧 `_TRIPLANAR` と `_TriplanarScale` は現行プロパティにない（描画再構築 `21db028d`）。現在はToonSurfaceのUV経路を使用する。
- `#pragma multi_compile` は ToonLit Forward と同一（shadows/additional/cluster/fog）＋`_ALPHATEST_ON`/`_NORMALMAP`。includeは `ToonSurface.hlsl`。
- `.meta` は Shader importer、guid `804a2c90...`。

### ToonGround.mat（新規）
- shader = ToonEnvironment（guid `804a2c90...`）。ベース白＋寒色シェード。`_ShadeColor`(0.66,0.68,0.78)、`_ShadeThreshold` 0.5、保存データには旧Saturation 1も残るが、現行shaderのプロパティではない。
- `.meta` guid `466a6c37...`、fileID 2100000。
- **旧Clientシーン差し替え記録**（未確認: 現在のTestSceneと固定行番号への参照は未再照合。再適用しない）: `Assets/_Client/Scenes/TestScene.unity` の Plane の MeshRenderer materials（`31321ba15b8f8eb4c954353edc038b1d` の行＝line 509 付近）を `466a6c37392742f1bbb57fbc453922f7` に変更。他は触らない。

---

## 4. ToonTerrain.shader（Unity Terrain互換）

`Custom/ToonTerrain`。**URPの地形プラミングを流用し、ForwardLitのライティングのみ差し替える**方針。

参照（読み取り専用・改変不可）: `Packages/com.unity.render-pipelines.universal@<ver>/Shaders/Terrain/` の
`TerrainLit.shader` / `TerrainLitInput.hlsl` / `TerrainLitPasses.hlsl` / `TerrainLitDepthNormalsPass.hlsl`。

- SubShader タグ: `TerrainLit.shader` と同一（`"TerrainCompatible"="True"` 等）。
- **ForwardLit パス（自作）**:
  - `#include "ToonTerrainInput.hlsl"`。
  - URPの頂点・スプラット処理は複製せず、`#define UniversalFragmentPBR ToonTerrainFragment` の下で `TerrainLitPasses.hlsl` をincludeし、その後undefする。
  - フラグメント末尾の `UniversalFragmentPBR(...)` 呼び出しを次に置換:
    ```hlsl
    half3 color = ToonDiffuse(albedo, inputData.normalWS, inputData.positionWS, inputData.normalizedScreenSpaceUV);
    color = ToonGrade(color);
    // Fogはinclude側のTerrain処理に従う
    return half4(color, 1.0h);
    ```
  - `_ShadeColor` 等は本シェーダーの CBUFFER（`UnityPerMaterial`）に追加（Terrain は per-material プロパティを持てる）。`#include "ToonLighting.hlsl"`。
  - Terrain Holes クリップ（`ClipHoles`/`_TerrainHolesTexture`）は URP 同様に維持。
  - multi_compile/keyword は URP ForwardLit と同一に揃える（`_NORMALMAP` `_ALPHATEST_ON` `_TERRAIN_BLEND_HEIGHT` `ENABLE_TERRAIN_PERPIXEL_NORMAL` instancing、shadows/additional/cluster/fog）。
- **ShadowCaster / DepthOnly / DepthNormals / SceneSelection / Meta**: `TerrainLit.shader` と同じ include で**そのまま流用**（トゥーン化不要）。
- 対応範囲: **4層スプラット＋層別ノーマル＋Holes＋GPUインスタンシング**。8層アドパス(`TerrainLitAdd`)・Basemap生成(`TerrainLitBasemapGen`)は**対象外**（将来拡張。仕様書に明記）。
- `.meta` guid `27a3260f2c184b7cbdf25ea314432cb2`。

---

## 5. アバターのマテリアル調整（現行）

旧ShinanoのMatCap追加表は撤去済みのToonLit機能に依存するため置換する（2026-11-18, `21db028d`）。素材自体の存在と、その素材が現在のプレイヤーに採用されているかは別に確認する。

| 材質群 | 現行の調整経路 |
| --- | --- |
| Hair | `_HairHighlight`、`_SpecColor`、`_SpecSize`、`_SpecSmooth`、自己影と輪郭 |
| Head / Eyes | `_FaceShadowEnable`、顔shadow map、tint/lift、`_EyeShadowLift`、頭方向追従 |
| Skin / Clothing | `_SurfaceSpecular`、`_SurfaceSmoothness`、受影、最小照明、輪郭 |
| HoodieLED | EmissionMap、EmissionColor、`_EmissionNightOnly` |
| EyesHL | `ToonEyeHighlight.shader` の透明overlay |

現行変換材質は `Assets/_zProject/Materials/ConvertedToon/UCSSU_*_Character.mat`。適用入口は `Assets/Editor/Toon/ToonCharacterPrefabApply.cs`。各保存値はshader既定値と一致する必要はなく、旧表のMatcap強度0.5／0.2やSaturation 1.1を転記しない。

---

## 受け入れ条件

1. 4シェーダー（ToonLit/Environment/Terrain＋include）がコンパイルエラー・ピンク化なし。SRP Batcher compatible。
2. アバター: 髪にビュー追従の異方性ハイライトのツヤが出て、材質と昼夜照明でBPらしくメリハリが出る。既存の白飛び/モザイクは無し。
3. 地面: ToonGround でキャラと同じライト応答（影色・ライト方向追従）。アウトラインが地面に出ない。SSAO/影が破綻しない。
4. Directional Light の色・角度変更にキャラと地面が**揃って**追従（質感統一）。
5. ToonTerrain: コンパイル成功。実Terrain（Material=Custom→ToonTerrain）で4層ブレンド＋影＋トゥーン陰影が出る（**確認はユーザーがTerrain作成後**）。
6. `UNITY_SERVER` ヘッドレスに影響なし（Renderer はサーバーで除去）。

## 現行の追加構成と検証範囲

描画再構築 `21db028d` 以降の処理を正とする。`Assets/_Client/Scripts/ToonWorldVolume.cs`、`ToonNightGradeVolume.cs`、`ToonMobileVolumeGuard.cs` と `Assets/_zProject/Resources/ToonWorldProfile.asset` が存在する。Worldの後処理にも後続更新 `b7bed353` があるため、旧仕様の固定GUID・Shinano MatCap調整を新規実装の指示として再適用しない。

## 検証

今回はコードと存在パスの静的照合のみ。昼夜のキャラクターと地面の照明応答、Terrain実描画、SSAO、SRP Batcher、モバイル品質、シェーダーコンパイルは（未確認: Unity実行・Playerビルドを今回行っていない）。旧文書の「見た目不変」「サーバーに影響なし」は実行済み結果として扱わない。
