using System;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>セーフエリアから求めた余白（パネル座標の px）。</summary>
public readonly struct SafeAreaPadding : IEquatable<SafeAreaPadding>
{
    /// <summary>余白を作成する。</summary>
    public SafeAreaPadding(float left, float top, float right, float bottom)
    {
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }

    /// <summary>左の余白。</summary>
    public float Left { get; }

    /// <summary>上の余白。</summary>
    public float Top { get; }

    /// <summary>右の余白。</summary>
    public float Right { get; }

    /// <summary>下の余白。</summary>
    public float Bottom { get; }

    /// <inheritdoc/>
    public bool Equals(SafeAreaPadding other) => Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom;

    /// <inheritdoc/>
    public override bool Equals(object obj) => obj is SafeAreaPadding other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);
}

/// <summary>
/// 要素へセーフエリアの余白を padding で反映する。画面・セーフエリア・パネルの大きさが
/// 変わったときだけ書き換える。
/// </summary>
public sealed class SafeAreaInsetter
{
    private readonly VisualElement _target;
    private readonly Func<(Rect Screen, Rect Safe)> _source;
    private Rect _lastScreen;
    private Rect _lastSafe;
    private Vector2 _lastPanelSize;
    private bool _applied;

    /// <summary>反映先と入力元を指定する。</summary>
    /// <param name="target">padding を設定する要素。</param>
    /// <param name="source">画面とセーフエリアの矩形。省略時は <see cref="UnityEngine.Screen"/> の値。</param>
    public SafeAreaInsetter(VisualElement target, Func<(Rect Screen, Rect Safe)> source = null)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _source = source ?? (() => (new Rect(0f, 0f, Screen.width, Screen.height), Screen.safeArea));
    }

    /// <summary>画面とセーフエリアの矩形、パネルの大きさから余白を求める。</summary>
    /// <param name="screen">画面全体（ピクセル）。</param>
    /// <param name="safeArea">セーフエリア（ピクセル、原点は左下）。</param>
    /// <param name="panelSize">padding を設定する要素の大きさ（パネル座標）。</param>
    public static SafeAreaPadding ComputePadding(Rect screen, Rect safeArea, Vector2 panelSize)
    {
        var inset = MobileTouchMath.ComputeSafeAreaInset(screen, safeArea);
        return new SafeAreaPadding(
            inset.Left * panelSize.x,
            inset.Top * panelSize.y,
            inset.Right * panelSize.x,
            inset.Bottom * panelSize.y);
    }

    /// <summary>必要なときだけ余白を再計算して反映する。</summary>
    /// <returns>書き換えたとき true。</returns>
    public bool Tick()
    {
        Vector2 panelSize = _target.panel?.visualTree?.layout.size ?? Vector2.zero;
        (Rect screen, Rect safe) = _source();
        if (_applied && screen == _lastScreen && safe == _lastSafe && panelSize == _lastPanelSize)
            return false;

        _applied = true;
        _lastScreen = screen;
        _lastSafe = safe;
        _lastPanelSize = panelSize;
        SafeAreaPadding padding = ComputePadding(screen, safe, panelSize);
        _target.style.paddingLeft = padding.Left;
        _target.style.paddingTop = padding.Top;
        _target.style.paddingRight = padding.Right;
        _target.style.paddingBottom = padding.Bottom;
        return true;
    }
}
