using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>ステータス HUD に出す値。値が同じかどうかで DOM の更新要否を決める。</summary>
public readonly struct FrostStatusHudState : IEquatable<FrostStatusHudState>
{
    /// <summary>「Lv 24」。</summary>
    public readonly string LevelText;

    /// <summary>「次のLvまで 63%」。</summary>
    public readonly string ExpText;

    /// <summary>EXP の割合（0〜1）。</summary>
    public readonly float ExpRatio;

    /// <summary>「1,440 / 2,000」。</summary>
    public readonly string HpText;

    /// <summary>HP の割合（0〜1）。</summary>
    public readonly float HpRatio;

    /// <summary>HP が危険域（35% 未満）か。</summary>
    public readonly bool HpLow;

    /// <summary>「270 / 600」。</summary>
    public readonly string MpText;

    /// <summary>MP の割合（0〜1）。</summary>
    public readonly float MpRatio;

    internal FrostStatusHudState(string levelText, string expText, float expRatio, string hpText, float hpRatio, bool hpLow, string mpText, float mpRatio)
    {
        LevelText = levelText;
        ExpText = expText;
        ExpRatio = expRatio;
        HpText = hpText;
        HpRatio = hpRatio;
        HpLow = hpLow;
        MpText = mpText;
        MpRatio = mpRatio;
    }

    /// <inheritdoc />
    public bool Equals(FrostStatusHudState other)
        => LevelText == other.LevelText && ExpText == other.ExpText && ExpRatio == other.ExpRatio &&
           HpText == other.HpText && HpRatio == other.HpRatio && HpLow == other.HpLow &&
           MpText == other.MpText && MpRatio == other.MpRatio;

    /// <inheritdoc />
    public override bool Equals(object obj) => obj is FrostStatusHudState other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(LevelText, ExpText, ExpRatio, HpText, HpRatio, HpLow, MpText);
}

/// <summary>ステータス HUD の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostStatusHudViewModel
{
    /// <summary>HP がこの割合を下回ると危険域。</summary>
    public const float LowRatio = 0.35f;

    /// <summary>表示値を作る。</summary>
    public static FrostStatusHudState Build(int level, int health, int maxHealth, int mana, int maxMana, long experience, long experienceToNext)
    {
        float hp = Ratio(health, maxHealth);
        float exp = Ratio(experience, experienceToNext);
        return new FrostStatusHudState(
            $"{FrostText.LevelPrefix} {level}",
            $"{FrostText.ExpToNext} {(int)Math.Round(exp * 100f)}%",
            exp,
            Pair(health, maxHealth),
            hp,
            hp < LowRatio,
            Pair(mana, maxMana),
            Ratio(mana, maxMana));
    }

    /// <summary>値と最大値から 0〜1 の割合を求める。</summary>
    public static float Ratio(long value, long max)
    {
        if (max <= 0)
            return 0f;

        return Math.Clamp((float)((double)value / max), 0f, 1f);
    }

    /// <summary>「1,440 / 2,000」の形にする。</summary>
    public static string Pair(long value, long max)
        => string.Format(CultureInfo.InvariantCulture, "{0:N0} / {1:N0}", Math.Max(0, value), Math.Max(0, max));
}

/// <summary>スキル枠1つ分の表示値。</summary>
public readonly struct FrostSkillSlotState : IEquatable<FrostSkillSlotState>
{
    /// <summary>空き枠か。</summary>
    public readonly bool IsEmpty;

    /// <summary>円に出す漢字1文字。</summary>
    public readonly string Glyph;

    /// <summary>キー表示。</summary>
    public readonly string KeyLabel;

    /// <summary>スキル名。</summary>
    public readonly string Name;

    /// <summary>全体のクールダウン秒数。</summary>
    public readonly float CooldownTotal;

    internal FrostSkillSlotState(bool isEmpty, string glyph, string keyLabel, string name, float cooldownTotal)
    {
        IsEmpty = isEmpty;
        Glyph = glyph;
        KeyLabel = keyLabel;
        Name = name;
        CooldownTotal = cooldownTotal;
    }

    /// <inheritdoc />
    public bool Equals(FrostSkillSlotState other)
        => IsEmpty == other.IsEmpty && Glyph == other.Glyph && KeyLabel == other.KeyLabel && Name == other.Name && CooldownTotal == other.CooldownTotal;

    /// <inheritdoc />
    public override bool Equals(object obj) => obj is FrostSkillSlotState other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(IsEmpty, Glyph, KeyLabel, Name);
}

/// <summary>スキルバーの表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostSkillBarViewModel
{
    /// <summary>スロット数。バックエンドの SkillService.LoadoutSlotCount と同じ。</summary>
    public const int SlotCount = 6;

    /// <summary>キー名（Input System の Key 名）を表示用にする。Digit1 → 1。</summary>
    public static string FormatKeyLabel(string keyName)
    {
        if (string.IsNullOrEmpty(keyName) || keyName == "None")
            return string.Empty;

        return keyName.StartsWith("Digit", StringComparison.Ordinal) ? keyName.Substring("Digit".Length) : keyName;
    }

    /// <summary>スキル名の先頭1文字。名前が空なら ID の先頭。</summary>
    public static string Glyph(string name, string skillId)
    {
        string source = !string.IsNullOrEmpty(name) ? name : skillId;
        return string.IsNullOrEmpty(source) ? string.Empty : char.ConvertFromUtf32(char.ConvertToUtf32(source, 0));
    }

    /// <summary>スロットの表示値を作る。<paramref name="skillId"/> が空なら空き枠。</summary>
    public static FrostSkillSlotState BuildSlot(string skillId, string name, float cooldownSeconds, string keyLabel)
    {
        if (string.IsNullOrEmpty(skillId))
            return new FrostSkillSlotState(true, FrostText.SkillSlotEmpty, keyLabel ?? string.Empty, string.Empty, 0f);

        return new FrostSkillSlotState(false, Glyph(name, skillId), keyLabel ?? string.Empty, string.IsNullOrEmpty(name) ? skillId : name, Math.Max(0f, cooldownSeconds));
    }

    /// <summary>クールダウンを「3.2秒」にする。0 以下は空文字。</summary>
    public static string FormatCooldown(float remainingSeconds)
    {
        if (remainingSeconds <= 0f || float.IsNaN(remainingSeconds))
            return string.Empty;

        return remainingSeconds.ToString("0.0", CultureInfo.InvariantCulture) + FrostText.SecondsSuffix;
    }
}

/// <summary>パーティメンバー1人分の表示値。</summary>
public readonly struct FrostPartyMemberState
{
    /// <summary>ユーザー名。</summary>
    public readonly string Name;

    /// <summary>「戦士　リーダー」。</summary>
    public readonly string Detail;

    /// <summary>HP の割合（0〜1）。</summary>
    public readonly float HpRatio;

    /// <summary>HP が危険域か。</summary>
    public readonly bool HpLow;

    /// <summary>「HP 1440/2000」。</summary>
    public readonly string HpText;

    /// <summary>「MP 270/600」。</summary>
    public readonly string MpText;

    /// <summary>オンラインか。</summary>
    public readonly bool Online;

    internal FrostPartyMemberState(string name, string detail, float hpRatio, bool hpLow, string hpText, string mpText, bool online)
    {
        Name = name;
        Detail = detail;
        HpRatio = hpRatio;
        HpLow = hpLow;
        HpText = hpText;
        MpText = mpText;
        Online = online;
    }
}

/// <summary>パーティ HUD の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostPartyHudViewModel
{
    /// <summary>キーで操作できるメンバー・候補の数（F1〜F4）。</summary>
    public const int HotkeySlots = 4;

    /// <summary>職の表示名。</summary>
    public static string ClassLabel(ClientCharacterClass characterClass) => characterClass switch
    {
        ClientCharacterClass.Warrior => "戦士",
        ClientCharacterClass.Mage => "魔法使い",
        ClientCharacterClass.Ranger => "狩人",
        _ => "冒険者",
    };

    /// <summary>「45/100」。最大値が未受信（0 以下）なら「--」。</summary>
    public static string Gauge(int current, int max) => max > 0 ? $"{current}/{max}" : "--";

    /// <summary>メンバーの表示値を作る。</summary>
    public static FrostPartyMemberState BuildMember(string userId, ClientCharacterClass characterClass, bool isLeader, bool isOnline, int health, int maxHealth, int mana, int maxMana)
    {
        float ratio = FrostStatusHudViewModel.Ratio(health, maxHealth);
        string detail = ClassLabel(characterClass) + (isLeader ? "　" + FrostText.PartyLeader : string.Empty);
        return new FrostPartyMemberState(
            userId ?? string.Empty,
            detail,
            ratio,
            maxHealth > 0 && ratio < FrostStatusHudViewModel.LowRatio,
            $"HP {Gauge(health, maxHealth)}",
            $"MP {Gauge(mana, maxMana)}",
            isOnline);
    }

    /// <summary>招待の文言。</summary>
    public static string InviteText(string fromUserId) => $"{fromUserId} {FrostText.PartyInviteSuffix}";

    /// <summary>パーティ表示を出すか。メンバーも招待もなければ出さない。</summary>
    public static bool ShouldShow(bool userVisible, int memberCount, bool hasInvite) => userVisible && (memberCount > 0 || hasInvite);

    /// <summary>メンバー表示値の一覧を作る。</summary>
    public static List<FrostPartyMemberState> BuildMembers(IReadOnlyList<ClientPartyMember> members)
    {
        var result = new List<FrostPartyMemberState>(members.Count);
        foreach (ClientPartyMember member in members)
            result.Add(BuildMember(member.UserId, member.Class, member.IsLeader, member.IsOnline, member.CurrentHealth, member.MaxHealth, member.CurrentMana, member.MaxMana));

        return result;
    }
}
