/// <summary>
/// エネミーの攻撃手段。<see cref="EnemyDefinition"/> がどのサブクラス実装を前提にするかを表す。
/// </summary>
public enum EnemyAttackKind
{
    /// <summary>接近して正面の対象を直接殴る。</summary>
    Melee = 0,

    /// <summary>距離を取り、投射物を発射する。</summary>
    Ranged = 1,
}
