using UnityEngine;
using UnityEngine.UIElements;

/// <summary>値と最大値から塗りの割合を決める細いバー。35% 未満で <c>frost-bar--low</c> を付ける。</summary>
[UxmlElement]
public partial class FrostBar : VisualElement
{
    /// <summary>低下とみなす割合の上限（この値未満で low）。</summary>
    public const float LowThreshold = 0.35f;

    /// <summary>low 状態のクラス名。</summary>
    public const string LowClass = "frost-bar--low";

    private readonly VisualElement _fill;

    /// <summary>バーを作成する。</summary>
    public FrostBar()
    {
        AddToClassList("frost-bar");
        pickingMode = PickingMode.Ignore;
        _fill = new VisualElement { name = "fill", pickingMode = PickingMode.Ignore };
        _fill.AddToClassList("frost-bar__fill");
        Add(_fill);
        SetValue(0f, 1f);
    }

    /// <summary>現在の塗りの割合（0〜1）。</summary>
    public float Ratio { get; private set; }

    /// <summary>low 状態か。</summary>
    public bool IsLow { get; private set; }

    /// <summary>値と最大値から割合を求める。最大値が 0 以下なら 0。範囲は 0〜1 に収める。</summary>
    public static float ComputeRatio(float value, float max)
    {
        if (max <= 0f || float.IsNaN(value) || float.IsNaN(max))
            return 0f;

        return Mathf.Clamp01(value / max);
    }

    /// <summary>値を反映する。塗りの幅だけがインラインスタイル。</summary>
    public void SetValue(float value, float max)
    {
        Ratio = ComputeRatio(value, max);
        IsLow = Ratio < LowThreshold;
        _fill.style.width = Length.Percent(Ratio * 100f);
        EnableInClassList(LowClass, IsLow);
    }
}
