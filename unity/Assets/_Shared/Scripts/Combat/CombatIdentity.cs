using UnityEngine;

/// <summary>
/// このエンティティが属する陣営を保持するコンポーネント。
/// ダメージが通るかどうかの判定は、すべてこの値を根拠にする（<see cref="EntityHealth"/> 参照）。
///
/// プレハブを手編集せずに済ませるため、実行時に <see cref="Ensure"/> で付与できる。
/// </summary>
public class CombatIdentity : MonoBehaviour
{
    [Tooltip("このエンティティの陣営。異なる陣営からの攻撃のみダメージが通る。")]
    [SerializeField] private CombatFaction faction = CombatFaction.Neutral;
    private float _dodgeInvulnerableUntil = float.NegativeInfinity;

    /// <summary>このエンティティの陣営。</summary>
    public CombatFaction Faction => faction;

    /// <summary>
    /// 陣営を上書きします。スポーン直後の初期化を想定しており、戦闘中の変更は想定しません。
    /// </summary>
    /// <param name="value">設定する陣営。</param>
    public void SetFaction(CombatFaction value) => faction = value;

    /// <summary>サーバーが回避受理時に設定する、短時間の被ダメージ無効期限。</summary>
    public void SetDodgeInvulnerableUntil(float until) =>
        _dodgeInvulnerableUntil = Mathf.Max(_dodgeInvulnerableUntil, until);

    /// <summary>
    /// 指定時刻に回避無敵中かを返します。敵・投射物のダメージ経路は
    /// <c>EntityHealth.ApplyDamage</c> の直前にこのフックを参照できます。
    /// </summary>
    public bool IsDodgeInvulnerable(float now) => now < _dodgeInvulnerableUntil;

    /// <summary>
    /// 対象に <see cref="CombatIdentity"/> が無ければ付与し、指定の陣営を設定して返します。
    /// 既に付いている場合は陣営を上書きしません（プレハブ側の設定を尊重するため）。
    /// </summary>
    /// <param name="target">対象のゲームオブジェクト。</param>
    /// <param name="faction">未設定だった場合に適用する陣営。</param>
    /// <returns>対象の <see cref="CombatIdentity"/>。target が null の場合は null。</returns>
    public static CombatIdentity Ensure(GameObject target, CombatFaction faction)
    {
        if (target == null)
            return null;

        if (target.TryGetComponent(out CombatIdentity identity))
            return identity;

        identity = target.AddComponent<CombatIdentity>();
        identity.faction = faction;
        return identity;
    }

    /// <summary>
    /// 対象の陣営を取得します。<see cref="CombatIdentity"/> が無い場合は <see cref="CombatFaction.Neutral"/>。
    /// </summary>
    /// <param name="target">対象のゲームオブジェクト。</param>
    /// <returns>対象の陣営。</returns>
    public static CombatFaction GetFaction(GameObject target)
    {
        if (target != null && target.TryGetComponent(out CombatIdentity identity))
            return identity.Faction;
        return CombatFaction.Neutral;
    }

    /// <summary>
    /// 攻撃側の陣営が対象へダメージを与えられるかを判定します。
    /// どちらかが <see cref="CombatFaction.Neutral"/> の場合、または同一陣営の場合は与えられません。
    /// </summary>
    /// <param name="attacker">攻撃側の陣営。</param>
    /// <param name="target">対象の陣営。</param>
    /// <returns>ダメージを与えられる場合は <c>true</c>。</returns>
    public static bool IsHostile(CombatFaction attacker, CombatFaction target)
    {
        if (attacker == CombatFaction.Neutral || target == CombatFaction.Neutral)
            return false;
        return attacker != target;
    }
}
