using System;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// ワールド全体の空気遠近（高さフォグ・太陽前方散乱）、画面空間ゴッドレイ、微細コントラストを制御する Volume コンポーネント。
/// URP の Volume スタックにより、時間帯やエリア（屋内/屋外）間で滑らかに補間される。
/// </summary>
[Serializable, VolumeComponentMenu("SeamlessMMO/World Atmosphere")]
public sealed class WorldAtmosphereVolumeComponent : VolumeComponent
{
    [Header("Aerial Perspective & Height Fog")]
    [Tooltip("空気遠近・高さフォグの全体強度。0 で無効。")]
    public ClampedFloatParameter aerialIntensity = new ClampedFloatParameter(0f, 0f, 1f);

    [Tooltip("空気遠近が始まるカメラからの距離（m）。近景キャラクターの鮮明さを保護する。")]
    public MinFloatParameter fogStartDistance = new MinFloatParameter(20f, 0f);

    [Tooltip("距離に応じた光学密度。")]
    public ClampedFloatParameter fogDensity = new ClampedFloatParameter(0.0018f, 0f, 0.05f);

    [Tooltip("高度による減衰率。高いほど低地・谷間に霧が集まり、高所は澄む。")]
    public ClampedFloatParameter heightFalloff = new ClampedFloatParameter(0.028f, 0.001f, 0.5f);

    [Tooltip("高さフォグの基準標高（ワールド Y）。")]
    public FloatParameter heightBase = new FloatParameter(6f);

    [Tooltip("遠景の最大不透明度上限。シルエットが完全に潰れるのを防ぐ。")]
    public ClampedFloatParameter maxAerialOpacity = new ClampedFloatParameter(0.72f, 0f, 1f);

    [Tooltip("水平線側の空気遠近カラー（HDR）。")]
    public ColorParameter aerialHorizonColor = new ColorParameter(new Color(0.64f, 0.82f, 1.02f, 1f), true, false, true);

    [Tooltip("仰角側の空気遠近カラー（HDR）。")]
    public ColorParameter aerialZenithColor = new ColorParameter(new Color(0.34f, 0.60f, 0.96f, 1f), true, false, true);

    [Header("Sun / Moon Forward Scattering")]
    [Tooltip("光源方向への前方散乱（ミー散乱）カラー（HDR）。")]
    public ColorParameter sunScatterColor = new ColorParameter(new Color(1.28f, 1.06f, 0.74f, 1f), true, false, true);

    [Tooltip("前方散乱の強度。")]
    public ClampedFloatParameter sunScatterIntensity = new ClampedFloatParameter(0.78f, 0f, 3f);

    [Tooltip("前方散乱の指向性指数。大きいほど太陽周辺に鋭く集中する。")]
    public ClampedFloatParameter sunScatterExponent = new ClampedFloatParameter(7f, 1f, 32f);

    [Header("Volumetric Sun Shafts")]
    [Tooltip("画面空間ゴッドレイの強度。0 で無効。")]
    public ClampedFloatParameter sunShaftsIntensity = new ClampedFloatParameter(0f, 0f, 2f);

    [Tooltip("ゴッドレイの色味（HDR）。")]
    public ColorParameter sunShaftsColor = new ColorParameter(new Color(1.25f, 1.04f, 0.72f, 1f), true, false, true);

    [Tooltip("光源からの画面空間到達半径。")]
    public ClampedFloatParameter sunShaftsRadius = new ClampedFloatParameter(0.72f, 0.1f, 1.5f);

    [Tooltip("レイの減衰係数。")]
    public ClampedFloatParameter sunShaftsDecay = new ClampedFloatParameter(0.93f, 0.75f, 0.99f);

    [Tooltip("ブルーム暴走を防ぐ HDR 最大輝度上限。")]
    public ClampedFloatParameter sunShaftsMaxLuminance = new ClampedFloatParameter(1.4f, 0.1f, 6f);

    [Header("Filmic Micro-Contrast")]
    [Tooltip("建築・地形・植生のディテールを引き立てる微細コントラスト。空とハイライトは保護される。")]
    public ClampedFloatParameter clarityIntensity = new ClampedFloatParameter(0f, 0f, 0.5f);

    public bool IsActive()
    {
        return active && (aerialIntensity.value > 0.001f || sunShaftsIntensity.value > 0.001f || clarityIntensity.value > 0.001f);
    }
}
