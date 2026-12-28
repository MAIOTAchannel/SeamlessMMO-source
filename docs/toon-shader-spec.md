# トゥーンシェーダー仕様書（BLUE PROTOCOL風）

最終確認: 2026-12-04（develop 6876b29f）

パスの `Assets/`、`Packages/`、`ProjectSettings/` はUnityプロジェクト `unity/` を基準とする。今回の確認はソース照合であり、以下の受入条件の実行済み合格を意味しない。


## 目的

アニメ調（セルシェーディング）をベースにしつつ、光源・影・環境光への応答はリアル寄りなキャラクター用シェーダーを作る。BLUE PROTOCOL のルックが目標。

- セル調の段階的な陰影（シェードカラーによる乗算ティント、単純な暗色化はしない）
- シーンのライト（色・強度・角度）、シャドウマップ、SH環境光、フォグに正しく追従する
- 細いアウトライン（背面法線押し出し）

## 環境

- Unity 6000.3.21f1 / URP **17.3.0**（`com.unity.render-pipelines.universal`）
- Linear 色空間、Forward レンダリング
- PC用RPアセットで Depth Texture / Opaque Texture / HDR 有効、**SSAO Renderer Feature 有効**（`Assets/_zProject/Settings/PC_Renderer.asset`）→ **DepthNormals パス必須**
- ファイルは UTF-8、コメントは日本語。エンコードを変更しないこと

## 作成ファイルと GUID（固定値・変更禁止）

既存 `.meta` の参照GUIDを示す。既存アセットを再作成せず、変更時にも参照を保持する:

| ファイル | GUID |
|---|---|
| `Assets/_zProject/Shaders/`（フォルダ） | `2f53dc837ca14b83b8d9de68f24d01d4` |
| `Assets/_zProject/Materials/`（フォルダ） | `e0a634505f7c4fb8ad2bfc9f5d2b1023` |
| `Assets/_zProject/Shaders/ToonLit.shader` | `6e8ebd646d7f446ba3a5427bca22b368` |
| `Assets/_zProject/Materials/ToonPlayer.mat` | `8f374066b89c4d5eae2c2ef88a53b779` |

`.meta` のテンプレート:

- フォルダ: `fileFormatVersion: 2` / `guid:` / `folderAsset: yes` / `DefaultImporter:`
- シェーダー: `ShaderImporter:`（`externalObjects: {}`, `defaultTextures: []`, `nonModifiableTextures: []`, `preprocessorOverride: 0`）
- マテリアル: `NativeFormatImporter:`（`mainObjectFileID: 2100000`）

## 1. ToonLit.shader

シェーダー名: `"Custom/ToonLit"`。SubShader タグ: `"RenderType"="Opaque"`, `"RenderPipeline"="UniversalPipeline"`, `"Queue"="Geometry"`。SRP Batcher 対応のため、全パスで共通の `CBUFFER_START(UnityPerMaterial) ... CBUFFER_END` を使う（現在は `ToonSurface.hlsl` に共通化）。

### プロパティ

以下は現行 `ToonLit.shader` の全Properties（型・範囲・既定値）。実マテリアルの保存値が優先される。旧 `_ReceiveShadowsOff` は現行プロパティに存在せず、受影強度と顔の専用調整を使用する。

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


### Pass 1: Forward / UniversalForwardOnly（ライティング本体）

include は `Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl` と `Lighting.hlsl`。

multi_compile（最低限）:

```
#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
#pragma multi_compile _ _ADDITIONAL_LIGHTS
#pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
#pragma multi_compile_fragment _ _SHADOWS_SOFT
#pragma multi_compile _ _CLUSTER_LIGHT_LOOP
#pragma multi_compile_fog
#pragma multi_compile_fragment _SCREEN_SPACE_OCCLUSION
#pragma shader_feature_local_fragment _ALPHATEST_ON
```

ライティング計算（`ToonSurface.hlsl` の `ToonFragment`）:

1. ベーステクスチャと色を乗算し、AlphaClipを適用。法線マップ、顔用法線補正を求める。
2. `ToonBandValue` はハーフランバートを `smoothstep` で段階化し、`_RampStrength` でRampとの混合を行う。昼のキャラクターではband用ライト仰角を制限し、night gradeで物理ライト方向へ戻す。
3. 顔の専用影は頭のforward/rightを基準にライト方位を求める。天頂では方位寄与をfadeし、`_FaceShadowMap` のR/G閾値とBの髪マスクで顔bandを作る。`_FaceShadowSoftness`、floor、角度advance、side bias、hair strength/offsetを使う。
4. 専用自己影を `_SelfShadowStrength` で混合し、さらにメインライトのshadowAttenuationを `_ShadowStrength` で混合してbandへ乗算する。旧版の固定天頂SHとmain lightのmax方式ではない。
5. `SampleSH(n)` と最小環境光を使う。昼はambientとメインライト・half Lambert・soft band、夜はshade albedoと環境光／直接光から作り、`_ToonNightGrade` で混合する。顔tint/lift、目のshadow liftもこの計算へ入る。
6. SSAO variantでは昼色へ `lerp(0.55,1,ao.indirectAmbientOcclusion)` を乗算する。旧版の「SSAOをサンプリングしない」は現行と異なる。
7. 表面specularはsmoothnessから12〜128の指数を作り、メインライトと自己影で減衰する。環境反射も加える。リムはフレネルを一度求め、昼夜で寄与を調整する。髪はtangentに基づく異方性ハイライトを使用する。
8. 追加ライトは `LIGHT_LOOP_BEGIN/END` とクラスタ方向ライトloopで `ToonAdditional` を加算する。クラスタkeywordは `_CLUSTER_LIGHT_LOOP`。キャラクターの追加リムはnight gradeに応じて加算する。
9. 夜の影色、最小base light、顔brightnessを適用し、EmissionMap×EmissionColorを加算する。`_EmissionNightOnly` により夜だけの発光にできる。最終出力は `MixFog`。

旧来の「全体が加算しないエネルギー保存型」「Blinn-Phongの丸い髪ハイライト」は再構築前の説明であり、現在の計算は上記を使う。


### Pass 2: Outline（背面押し出し）

- タグ `"LightMode" = "SRPDefaultUnlit"`、`Cull Front`
- 頂点シェーダーでクリップ空間に変換後、クリップ空間法線 `normalize(mul((float3x3)UNITY_MATRIX_VP, ... normalWS).xy)` 方向へ押し出す。`positionCS.xy += offset * _OutlineWidth * 0.40 * rcp(1 + distance * 0.025) * mask * vertexColor.a * 2 * positionCS.w / _ScreenParams.xy` の形で 画面サイズ補正に距離減衰・OutlineMask・頂点alphaを加えた幅 にする（`positionCS.w` 補正、アスペクト比は `_ScreenParams` で補正）
- フラグメントは `max(base.rgb * 0.3, _OutlineColor.rgb * 0.5)`（フォグ適用）。幅0.001未満はclipする
- `_OutlineWidth = 0` で実質非表示になること

### Pass 3: ShadowCaster

URP 標準の ShadowCaster 相当（`GetShadowPositionHClip`: `ApplyShadowBias` + ライト方向）。`multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW` を含める。

### Pass 4: CharacterSelfShadow / Pass 5: DepthOnly / Pass 6: DepthNormals

- `CharacterSelfShadow` のLightModeは `ToonCharacterSelfShadow`。専用Renderer Featureが使用する

- `DepthOnly`: 位置のみ出力
- `DepthNormals`: ワールド空間法線を `half4(NormalizeNormalPerPixel(normalWS), 0)` で出力（SSAO が参照する）

## 2. ToonPlayer.mat

- `m_Shader: {fileID: 4800000, guid: 6e8ebd646d7f446ba3a5427bca22b368, type: 3}`
- マテリアルの既存保存値を使用し、shaderの既定値との差は材質ごとの調整として扱う。旧初期設定の方針は（`m_SavedProperties` に `m_TexEnvs` の `_BaseMap`、`m_Floats`、`m_Colors` を列挙）
- ベース色は白のまま、シェードカラーは寒色（仕様どおり）

## 3. Capsule.prefab の材質参照

旧初回導入時の参照差し替えを以下に残す（未確認: 現行Prefabの固定行番号および同一参照の再照合は未実施）。既に存在するPrefabへこの差分を再適用しない。旧参照:

```yaml
  - {fileID: 2100000, guid: 31321ba15b8f8eb4c954353edc038b1d, type: 2}
```

を ToonPlayer.mat の参照に差し替える:

```yaml
  - {fileID: 2100000, guid: 8f374066b89c4d5eae2c2ef88a53b779, type: 2}
```

現在のキャラクターへの適用は `Assets/Editor/Toon/ToonCharacterPrefabApply.cs` と `Assets/_zProject/Materials/ConvertedToon/` を参照する。

## 受け入れ条件

- Unity Editor でコンパイルエラー・ピンクマテリアルにならない
- SRP Batcher 互換（Inspector で "SRP Batcher: compatible" 表示）
- ライトの色・角度変更に陰影境界とライト色が追従、シャドウマップを受影する
- SSAO 有効時に DepthNormals が機能し破綻しない
- サーバービルド（`UNITY_SERVER`）には影響なし（Renderer はサーバー側で除去されるため、シェーダーは Client 表示専用）

## 現行の影・顔・環境統合

`unity/Assets/_Client/Scripts/Rendering/ToonCharacterSelfShadowFeature.cs` がRenderGraph経由で専用自己影を描画する。設定クラスの既定値は解像度1024、halfExtent 2.2、depthRange 16、最大仰角55度、depthBias 2、normalBias 2.5、pcfSpread 1.25。Renderer assetの保存値を別途確認すること。

地面影は `ToonBlobShadow.cs`、顔方向は `ToonFaceHeadDirection.cs`、夜のgradeは `ToonNightGradeVolume.cs`、世界側volumeは `ToonWorldVolume.cs` に分離される。キャラクター適用・影導入・顔ベイク・比較撮影のEditorコードは `unity/Assets/Editor/Toon/` にある。現在の変換マテリアルは `unity/Assets/_zProject/Materials/ConvertedToon/` にあり、旧Shinano材質の手書き差し替え手順を現行アバターへの適用手順として使わない。

## 確認範囲

今回の更新はソース照合のみ。実Editorのコンパイル、ピンク化、SRP Batcher、SSAO、昼夜・顔角度別の実描画、GPU負荷は（未確認: 今回Unityを起動していない）。確認用コードとして `unity/Assets/Editor/Tests/ToonCharacterSelfShadowTests.cs`、`ToonFaceHeadDirectionTests.cs`、`ToonBlobShadowTests.cs` が存在するが、今回の合格結果を意味しない。
