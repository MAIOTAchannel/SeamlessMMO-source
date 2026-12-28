using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>キャラクター画面のステータス表示値。</summary>
public readonly struct FrostCharacterStatusState
{
    public readonly ClientCharacterClass CharacterClass;
    public readonly string ClassLabel;
    public readonly string LevelText;
    public readonly string ExpText;
    public readonly float ExpRatio;
    public readonly string MaxHealthText;
    public readonly string MaxManaText;
    public readonly string AttackText;
    public readonly string DefenseText;

    public FrostCharacterStatusState(
        ClientCharacterClass characterClass,
        string classLabel,
        string levelText,
        string expText,
        float expRatio,
        string maxHealthText,
        string maxManaText,
        string attackText,
        string defenseText)
    {
        CharacterClass = characterClass;
        ClassLabel = classLabel;
        LevelText = levelText;
        ExpText = expText;
        ExpRatio = expRatio;
        MaxHealthText = maxHealthText;
        MaxManaText = maxManaText;
        AttackText = attackText;
        DefenseText = defenseText;
    }
}

/// <summary>キャラクター画面の装備候補 1 件分。</summary>
public readonly struct FrostEquipCandidateState
{
    public readonly ClientEquipmentSlot Slot;
    public readonly string SlotLabel;
    public readonly int InventorySlotIndex;
    public readonly string ItemId;
    public readonly string DisplayName;
    public readonly long Count;
    public readonly int FlatDefense;
    public readonly string DefenseDiffText;

    public FrostEquipCandidateState(
        ClientEquipmentSlot slot,
        string slotLabel,
        int inventorySlotIndex,
        string itemId,
        string displayName,
        long count,
        int flatDefense,
        string defenseDiffText)
    {
        Slot = slot;
        SlotLabel = slotLabel;
        InventorySlotIndex = inventorySlotIndex;
        ItemId = itemId;
        DisplayName = displayName;
        Count = count;
        FlatDefense = flatDefense;
        DefenseDiffText = defenseDiffText;
    }
}

/// <summary>キャラクター画面の部位別装備状態。</summary>
public readonly struct FrostEquipSlotState
{
    public readonly ClientEquipmentSlot Slot;
    public readonly string SlotLabel;
    public readonly string EquippedItemId;
    public readonly string EquippedDisplayName;
    public readonly string IconKey;
    public readonly int EquippedDefense;
    public readonly bool HasEquipped;
    public readonly IReadOnlyList<FrostEquipCandidateState> Candidates;

    public FrostEquipSlotState(
        ClientEquipmentSlot slot,
        string slotLabel,
        string equippedItemId,
        string equippedDisplayName,
        string iconKey,
        int equippedDefense,
        IReadOnlyList<FrostEquipCandidateState> candidates)
    {
        Slot = slot;
        SlotLabel = slotLabel;
        EquippedItemId = equippedItemId ?? string.Empty;
        EquippedDisplayName = string.IsNullOrEmpty(equippedItemId) ? FrostText.EquipNone : equippedDisplayName;
        IconKey = iconKey ?? string.Empty;
        EquippedDefense = equippedDefense;
        HasEquipped = !string.IsNullOrEmpty(equippedItemId);
        Candidates = candidates ?? Array.Empty<FrostEquipCandidateState>();
    }
}

/// <summary>キャラクター画面でのスキル状態区分。</summary>
public enum FrostSkillRowKind
{
    Ready,
    Cooldown,
    Unlockable,
    Locked,
}

/// <summary>キャラクター画面のスキル一覧 1 行分。</summary>
public readonly struct FrostCharacterSkillRowState
{
    public readonly string SkillId;
    public readonly string Name;
    public readonly string Description;
    public readonly string StateText;
    public readonly FrostSkillRowKind Kind;
    public readonly string AssignedSlotLabel;
    public readonly bool IsLearned;

    public FrostCharacterSkillRowState(
        string skillId,
        string name,
        string description,
        string stateText,
        FrostSkillRowKind kind,
        string assignedSlotLabel,
        bool isLearned)
    {
        SkillId = skillId ?? string.Empty;
        Name = name ?? string.Empty;
        Description = description ?? string.Empty;
        StateText = stateText ?? string.Empty;
        Kind = kind;
        AssignedSlotLabel = assignedSlotLabel ?? string.Empty;
        IsLearned = isLearned;
    }
}

/// <summary>キャラクター画面の表示値を作る。UnityEngine に依存しない。</summary>
public static class FrostCharacterViewModel
{
    /// <summary>選択可能な職の一覧（Adventurer は初期値のため含めない）。</summary>
    public static readonly ClientCharacterClass[] SelectableClasses =
    {
        ClientCharacterClass.Warrior,
        ClientCharacterClass.Mage,
        ClientCharacterClass.Ranger,
    };

    /// <summary>装備部位の表示名を返す。</summary>
    public static string SlotLabel(ClientEquipmentSlot slot) => slot switch
    {
        ClientEquipmentSlot.Weapon => FrostText.EquipSlotWeapon,
        ClientEquipmentSlot.Head => FrostText.EquipSlotHead,
        ClientEquipmentSlot.Body => FrostText.EquipSlotBody,
        _ => slot.ToString(),
    };

    /// <summary>所持金の表示文字列（「1,200 G」）。</summary>
    public static string FormatGold(long gold)
        => string.Format(CultureInfo.InvariantCulture, "{0:N0} G", Math.Max(0, gold));

    /// <summary>ステータス欄の表示値を作る。</summary>
    public static FrostCharacterStatusState BuildStatus(
        ClientCharacterClass characterClass,
        int level,
        long experience,
        long experienceToNext,
        int maxHealth,
        int maxMana,
        int attack,
        int totalDefense)
    {
        float expRatio = FrostStatusHudViewModel.Ratio(experience, experienceToNext);
        return new FrostCharacterStatusState(
            characterClass,
            FrostPartyHudViewModel.ClassLabel(characterClass),
            $"{FrostText.LevelPrefix} {level}",
            FrostStatusHudViewModel.Pair(experience, experienceToNext),
            expRatio,
            maxHealth.ToString("N0", CultureInfo.InvariantCulture),
            maxMana.ToString("N0", CultureInfo.InvariantCulture),
            attack.ToString("N0", CultureInfo.InvariantCulture),
            totalDefense.ToString("N0", CultureInfo.InvariantCulture));
    }

    /// <summary>部位別の現在装備と候補一覧を作る。</summary>
    public static List<FrostEquipSlotState> BuildEquipment(
        IReadOnlyList<ClientInventorySlotView> inventorySlots,
        IReadOnlyList<ClientItemDisplayView> catalog,
        Func<ClientEquipmentSlot, string> equippedItemIdResolver,
        Func<ClientEquipmentSlot, int> equippedDefenseResolver)
    {
        IReadOnlyList<EquipmentSlotListViewModel> rawSlots = EquipmentListViewModel.BuildAll(
            inventorySlots, catalog, equippedItemIdResolver);
        var result = new List<FrostEquipSlotState>(rawSlots.Count);

        for (int i = 0; i < rawSlots.Count; i++)
        {
            EquipmentSlotListViewModel slotVm = rawSlots[i];
            string slotLabel = SlotLabel(slotVm.Slot);
            int equippedDef = !string.IsNullOrEmpty(slotVm.EquippedItemId) && equippedDefenseResolver != null
                ? equippedDefenseResolver(slotVm.Slot)
                : 0;
            string iconKey = string.IsNullOrEmpty(slotVm.EquippedItemId)
                ? string.Empty
                : FrostItemIcons.ResolveIconKey(slotVm.EquippedItemId, ClientItemCategory.Equipment, slotVm.Slot);

            var candidates = new List<FrostEquipCandidateState>(slotVm.Candidates.Count);
            for (int j = 0; j < slotVm.Candidates.Count; j++)
            {
                EquipmentCandidateViewModel cand = slotVm.Candidates[j];
                string diffText = FormatDefenseDiff(slotVm.Slot, equippedDef, cand.FlatDefense);
                candidates.Add(new FrostEquipCandidateState(
                    slotVm.Slot,
                    slotLabel,
                    cand.InventorySlotIndex,
                    cand.ItemId,
                    cand.DisplayName,
                    cand.Count,
                    cand.FlatDefense,
                    diffText));
            }

            result.Add(new FrostEquipSlotState(
                slotVm.Slot,
                slotLabel,
                slotVm.EquippedItemId,
                slotVm.EquippedDisplayName,
                iconKey,
                equippedDef,
                candidates));
        }

        return result;
    }

    /// <summary>防御差分の表示文字列（例: "防御 12 → 20"）。胴以外で防御 0 の場合は空文字。</summary>
    public static string FormatDefenseDiff(ClientEquipmentSlot slot, int currentDefense, int candidateDefense)
    {
        if (slot != ClientEquipmentSlot.Body && currentDefense == 0 && candidateDefense == 0)
            return string.Empty;

        return $"防御 {currentDefense} → {candidateDefense}";
    }

    /// <summary>スキル一覧の表示行を作る。</summary>
    public static List<FrostCharacterSkillRowState> BuildSkills(
        IReadOnlyList<ClientSkillView> skills,
        IReadOnlyList<string> loadout,
        Func<ClientSkillView, float> remainingCooldownResolver,
        Func<int, string> slotKeyLabelResolver)
    {
        var result = new List<FrostCharacterSkillRowState>(skills?.Count ?? 0);
        if (skills == null)
            return result;

        for (int i = 0; i < skills.Count; i++)
        {
            ClientSkillView skill = skills[i];
            if (skill == null)
                continue;

            float remaining = remainingCooldownResolver != null ? remainingCooldownResolver(skill) : 0f;
            FrostSkillRowKind kind;
            string stateText;
            if (skill.IsLearned)
            {
                if (remaining > 0f)
                {
                    kind = FrostSkillRowKind.Cooldown;
                    stateText = "CD " + FrostSkillBarViewModel.FormatCooldown(remaining);
                }
                else
                {
                    kind = FrostSkillRowKind.Ready;
                    stateText = "使用可";
                }
            }
            else if (skill.CanUnlock)
            {
                kind = FrostSkillRowKind.Unlockable;
                stateText = $"{skill.PointCost}pt で取得";
            }
            else
            {
                kind = FrostSkillRowKind.Locked;
                stateText = skill.RequiredLevel > 1
                    ? $"Lv{skill.RequiredLevel} で解放"
                    : $"{skill.PointCost}pt で取得";
            }

            string assignedLabel = FindAssignedSlotLabel(skill.SkillId, loadout, slotKeyLabelResolver);
            result.Add(new FrostCharacterSkillRowState(
                skill.SkillId,
                string.IsNullOrEmpty(skill.Name) ? skill.SkillId : skill.Name,
                skill.Description,
                stateText,
                kind,
                assignedLabel,
                skill.IsLearned));
        }

        return result;
    }

    private static string FindAssignedSlotLabel(
        string skillId,
        IReadOnlyList<string> loadout,
        Func<int, string> slotKeyLabelResolver)
    {
        if (string.IsNullOrEmpty(skillId) || loadout == null)
            return string.Empty;

        for (int slot = 0; slot < loadout.Count; slot++)
        {
            if (string.Equals(loadout[slot], skillId, StringComparison.Ordinal))
            {
                string key = slotKeyLabelResolver != null ? slotKeyLabelResolver(slot) : (slot + 1).ToString(CultureInfo.InvariantCulture);
                return $"[{key}]";
            }
        }

        return string.Empty;
    }
}
