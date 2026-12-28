using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>スキル枠（白い円）。漢字1文字、キー、名前、クールダウンの扇形と秒数を持つ。</summary>
[UxmlElement]
public partial class FrostSkillOrb : VisualElement
{
    private static readonly Color PieColor = new(27f / 255f, 42f / 255f, 61f / 255f, 0.72f);

    private readonly Label _glyph;
    private readonly Label _key;
    private readonly Label _name;
    private readonly Label _cooldownText;
    private readonly VisualElement _pie;
    private float _cooldownRatio;

    /// <summary>スキル枠を作成する。</summary>
    public FrostSkillOrb()
    {
        AddToClassList("frost-orb");
        _glyph = new Label { name = "glyph", pickingMode = PickingMode.Ignore };
        _glyph.AddToClassList("frost-orb__glyph");
        _pie = new VisualElement { name = "cooldown-pie", pickingMode = PickingMode.Ignore };
        _pie.AddToClassList("frost-orb__cooldown-pie");
        _pie.generateVisualContent += PaintPie;
        _cooldownText = new Label { name = "cooldown-text", pickingMode = PickingMode.Ignore };
        _cooldownText.AddToClassList("frost-orb__cooldown-text");
        _key = new Label { name = "key", pickingMode = PickingMode.Ignore };
        _key.AddToClassList("frost-key");
        _key.AddToClassList("frost-key--small");
        _key.AddToClassList("frost-orb__key");
        _name = new Label { name = "name", pickingMode = PickingMode.Ignore };
        _name.AddToClassList("frost-orb__name");
        Add(_glyph);
        Add(_pie);
        Add(_cooldownText);
        Add(_key);
        Add(_name);
        SetEmpty(string.Empty);
    }

    /// <summary>クールダウンで暗くする割合（0〜1）。</summary>
    public float CooldownRatio => _cooldownRatio;

    /// <summary>空きの枠かどうか。</summary>
    public bool IsEmpty { get; private set; }

    /// <summary>クールダウン表示の文字列。例: 3.2秒。</summary>
    public string CooldownText => _cooldownText.text;

    /// <summary>スキルを表示する。</summary>
    public void SetSkill(string glyph, string keyLabel, string skillName)
    {
        IsEmpty = false;
        EnableInClassList("frost-orb--empty", false);
        _glyph.text = glyph ?? string.Empty;
        _key.text = keyLabel ?? string.Empty;
        _name.text = skillName ?? string.Empty;
    }

    /// <summary>空き枠（未設定）にする。</summary>
    public void SetEmpty(string keyLabel)
    {
        IsEmpty = true;
        EnableInClassList("frost-orb--empty", true);
        _glyph.text = FrostText.SkillSlotEmpty;
        _key.text = keyLabel ?? string.Empty;
        _name.text = string.Empty;
        SetCooldown(0f, 0f);
    }

    /// <summary>クールダウンを反映する。</summary>
    /// <param name="remainingSeconds">残り秒数。0 以下で非表示。</param>
    /// <param name="totalSeconds">全体の秒数。</param>
    public void SetCooldown(float remainingSeconds, float totalSeconds)
    {
        float ratio = ComputeCooldownRatio(remainingSeconds, totalSeconds);
        _cooldownText.text = FormatCooldown(remainingSeconds);
        if (Mathf.Approximately(ratio, _cooldownRatio))
            return;

        _cooldownRatio = ratio;
        _pie.MarkDirtyRepaint();
    }

    /// <summary>残り秒数を「3.2秒」の形にする。0 以下は空文字。</summary>
    public static string FormatCooldown(float remainingSeconds)
    {
        if (remainingSeconds <= 0f || float.IsNaN(remainingSeconds))
            return string.Empty;

        return remainingSeconds.ToString("0.0", CultureInfo.InvariantCulture) + FrostText.SecondsSuffix;
    }

    /// <summary>暗くする扇形の割合を求める。</summary>
    public static float ComputeCooldownRatio(float remainingSeconds, float totalSeconds)
    {
        if (remainingSeconds <= 0f || totalSeconds <= 0f || float.IsNaN(remainingSeconds) || float.IsNaN(totalSeconds))
            return 0f;

        return Mathf.Clamp01(remainingSeconds / totalSeconds);
    }

    private void PaintPie(MeshGenerationContext context)
    {
        if (_cooldownRatio <= 0f)
            return;

        Rect rect = context.visualElement.contentRect;
        float radius = Mathf.Min(rect.width, rect.height) * 0.5f;
        if (radius <= 0f)
            return;

        var center = new Vector2(rect.width * 0.5f, rect.height * 0.5f);
        Painter2D painter = context.painter2D;
        painter.fillColor = PieColor;
        painter.BeginPath();
        painter.MoveTo(center);
        if (_cooldownRatio >= 0.999f)
        {
            painter.Arc(center, radius, 0f, 360f);
        }
        else
        {
            // 真上から時計回りに、残りの割合だけ暗くする。
            painter.Arc(center, radius, -90f, -90f + 360f * _cooldownRatio);
        }

        painter.ClosePath();
        painter.Fill();
    }
}
