using System;
using System.Collections.Generic;

/// <summary>敵名札1件分の候補データ。UnityEngine に依存しない。</summary>
public readonly struct FrostNameplateCandidate
{
    /// <summary>識別子（エンティティ ID またはインスタンス ID）。</summary>
    public readonly int Key;

    /// <summary>敵の表示名。</summary>
    public readonly string DisplayName;

    /// <summary>敵のレベル。</summary>
    public readonly int Level;

    /// <summary>サーバー確定の現在 HP。</summary>
    public readonly int CurrentHealth;

    /// <summary>サーバー確定の最大 HP。</summary>
    public readonly int MaxHealth;

    /// <summary>サーバーから HP を受信済みか。</summary>
    public readonly bool HasAuthoritativeHealth;

    /// <summary>カメラからの距離の二乗。</summary>
    public readonly float DistanceSq;

    /// <summary>候補を作る。</summary>
    public FrostNameplateCandidate(int key, string displayName, int level, int currentHealth, int maxHealth, bool hasAuthoritativeHealth, float distanceSq)
    {
        Key = key;
        DisplayName = displayName ?? string.Empty;
        Level = level;
        CurrentHealth = currentHealth;
        MaxHealth = maxHealth;
        HasAuthoritativeHealth = hasAuthoritativeHealth;
        DistanceSq = distanceSq;
    }
}

/// <summary>表示対象として選ばれた敵名札1件分の表示値。</summary>
public readonly struct FrostNameplateDisplay
{
    /// <summary>元の候補キー。</summary>
    public readonly int Key;

    /// <summary>「スライム  Lv.3」。</summary>
    public readonly string Title;

    /// <summary>HP の割合（0〜1）。</summary>
    public readonly float HpRatio;

    /// <summary>HP が危険域（35% 未満）か。</summary>
    public readonly bool HpLow;

    internal FrostNameplateDisplay(int key, string title, float hpRatio, bool hpLow)
    {
        Key = key;
        Title = title;
        HpRatio = hpRatio;
        HpLow = hpLow;
    }
}

/// <summary>敵名札の上限管理と並び替え。UnityEngine に依存しない。</summary>
public static class FrostNameplatePool
{
    /// <summary>同時に表示する敵名札の上限。</summary>
    public const int MaxVisible = 24;

    /// <summary>名札の見出しを組み立てる。</summary>
    public static string FormatTitle(string displayName, int level) => $"{displayName}  Lv.{level}";

    /// <summary>
    /// サーバー確定 HP を持つ候補だけを距離の近い順に並べ、最大 <paramref name="maxVisible"/> 件を返す。
    /// </summary>
    public static List<FrostNameplateDisplay> SelectVisible(IReadOnlyList<FrostNameplateCandidate> candidates, int maxVisible = MaxVisible)
    {
        var eligible = new List<FrostNameplateCandidate>();
        if (candidates != null && maxVisible > 0)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                FrostNameplateCandidate c = candidates[i];
                if (c.HasAuthoritativeHealth && c.MaxHealth > 0)
                    eligible.Add(c);
            }
        }

        eligible.Sort((a, b) => a.DistanceSq.CompareTo(b.DistanceSq));
        int count = Math.Min(eligible.Count, Math.Max(0, maxVisible));
        var result = new List<FrostNameplateDisplay>(count);
        for (int i = 0; i < count; i++)
        {
            FrostNameplateCandidate c = eligible[i];
            float ratio = FrostStatusHudViewModel.Ratio(c.CurrentHealth, c.MaxHealth);
            result.Add(new FrostNameplateDisplay(
                c.Key,
                FormatTitle(c.DisplayName, c.Level),
                ratio,
                ratio < FrostStatusHudViewModel.LowRatio));
        }

        return result;
    }
}

/// <summary>ダメージ数字1件分のスロット状態。</summary>
public struct FrostDamageNumberSlot
{
    /// <summary>使用中か。</summary>
    public bool Active;

    /// <summary>対象エンティティ ID。</summary>
    public int EntityId;

    /// <summary>表示するダメージ量。</summary>
    public int Amount;

    /// <summary>発生時刻（秒）。</summary>
    public float StartedAt;

    /// <summary>経過割合（0〜1）。</summary>
    public float Progress;

    /// <summary>不透明度（1→0）。</summary>
    public float Alpha;
}

/// <summary>
/// ダメージ数字の固定長プール。上限を超えたときは最も古いスロットを使い回す。UnityEngine に依存しない。
/// </summary>
public sealed class FrostDamageNumberPool
{
    /// <summary>同時表示の上限。</summary>
    public const int DefaultCapacity = 16;

    /// <summary>表示時間（秒）。</summary>
    public const float DefaultLifetime = 0.8f;

    private readonly FrostDamageNumberSlot[] _slots;
    private readonly float _lifetime;

    /// <summary>プールを作成する。</summary>
    public FrostDamageNumberPool(int capacity = DefaultCapacity, float lifetime = DefaultLifetime)
    {
        _slots = new FrostDamageNumberSlot[Math.Max(1, capacity)];
        _lifetime = Math.Max(0.01f, lifetime);
    }

    /// <summary>プールの総枠数。</summary>
    public int Capacity => _slots.Length;

    /// <summary>現在表示中の件数。</summary>
    public int ActiveCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
                if (_slots[i].Active)
                    count++;
            return count;
        }
    }

    /// <summary>全スロットへの読み取りアクセス。</summary>
    public IReadOnlyList<FrostDamageNumberSlot> Slots => _slots;

    /// <summary>新しいダメージ数字を1件登録する。空きが無ければ最古のスロットを再利用する。</summary>
    public int Spawn(int entityId, int amount, float now)
    {
        if (amount <= 0)
            return -1;

        int chosen = -1;
        float oldestStart = float.MaxValue;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Active)
            {
                chosen = i;
                break;
            }

            if (_slots[i].StartedAt < oldestStart)
            {
                oldestStart = _slots[i].StartedAt;
                chosen = i;
            }
        }

        _slots[chosen] = new FrostDamageNumberSlot
        {
            Active = true,
            EntityId = entityId,
            Amount = amount,
            StartedAt = now,
            Progress = 0f,
            Alpha = 1f,
        };
        return chosen;
    }

    /// <summary>時刻を進めて進行度・不透明度を更新し、寿命を終えたスロットを解放する。</summary>
    public void Tick(float now)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Active)
                continue;

            float progress = (now - _slots[i].StartedAt) / _lifetime;
            if (progress >= 1f)
            {
                _slots[i].Active = false;
                _slots[i].Progress = 1f;
                _slots[i].Alpha = 0f;
                continue;
            }

            float clamped = Math.Clamp(progress, 0f, 1f);
            _slots[i].Progress = clamped;
            _slots[i].Alpha = 1f - clamped;
        }
    }

    /// <summary>指定スロットを非表示へ戻す。</summary>
    public void Release(int index)
    {
        if (index >= 0 && index < _slots.Length)
            _slots[index].Active = false;
    }

    /// <summary>すべて解放する。</summary>
    public void Clear()
    {
        for (int i = 0; i < _slots.Length; i++)
            _slots[i].Active = false;
    }
}
