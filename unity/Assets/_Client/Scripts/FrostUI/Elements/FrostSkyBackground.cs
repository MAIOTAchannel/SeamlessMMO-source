using UnityEngine;
using UnityEngine.UIElements;

/// <summary>霧の朝の空。上から下へ #8FA3B9, #B7C5D4, #D9E1EA の縦グラデーションを Painter2D で描く。</summary>
[UxmlElement]
public partial class FrostSkyBackground : VisualElement
{
    private static readonly Color Top = new(0x8F / 255f, 0xA3 / 255f, 0xB9 / 255f, 1f);
    private static readonly Color Mid = new(0xB7 / 255f, 0xC5 / 255f, 0xD4 / 255f, 1f);
    private static readonly Color Bottom = new(0xD9 / 255f, 0xE1 / 255f, 0xEA / 255f, 1f);

    /// <summary>空の要素を作成する。</summary>
    public FrostSkyBackground()
    {
        pickingMode = PickingMode.Ignore;
        AddToClassList("frost-sky");
        generateVisualContent += Paint;
    }

    /// <summary>空のグラデーションを作る。</summary>
    public static Gradient CreateGradient()
    {
        var gradient = new Gradient();
        gradient.SetKeys(
            new[]
            {
                new GradientColorKey(Top, 0f),
                new GradientColorKey(Mid, 0.5f),
                new GradientColorKey(Bottom, 1f),
            },
            new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) });
        return gradient;
    }

    private static void Paint(MeshGenerationContext context)
    {
        Rect rect = context.visualElement.contentRect;
        if (rect.width <= 0f || rect.height <= 0f)
            return;

        // 幅いっぱいの太い縦線を、グラデーションで塗って面とする。
        Painter2D painter = context.painter2D;
        painter.lineWidth = rect.width;
        painter.strokeGradient = CreateGradient();
        painter.BeginPath();
        painter.MoveTo(new Vector2(rect.width * 0.5f, 0f));
        painter.LineTo(new Vector2(rect.width * 0.5f, rect.height));
        painter.Stroke();
    }
}
