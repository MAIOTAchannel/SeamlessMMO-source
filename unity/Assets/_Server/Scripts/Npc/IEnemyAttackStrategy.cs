using UnityEngine;

/// <summary>エネミー種別ごとの差分となる、攻撃の実処理を差し替える戦略。</summary>
public interface IEnemyAttackStrategy
{
    /// <summary>溜めとクールダウンを通過済みの攻撃を実行する。</summary>
    void Execute(EnemyBase enemy, GameObject target);
}
