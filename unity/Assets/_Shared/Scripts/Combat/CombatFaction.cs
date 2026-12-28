/// <summary>
/// 攻撃可否を決めるための陣営。異なる陣営同士だけがダメージを与え合える。
/// </summary>
public enum CombatFaction
{
    /// <summary>どの陣営からも攻撃されず、攻撃もしない（地形オブジェクトなど）。</summary>
    Neutral = 0,

    /// <summary>プレイヤー陣営。</summary>
    Player = 1,

    /// <summary>エネミー陣営。</summary>
    Enemy = 2,
}
