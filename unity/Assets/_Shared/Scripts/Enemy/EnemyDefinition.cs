using UnityEngine;
using Unity.Behavior;

/// <summary>
/// 1 種類のエネミーのパラメータ一式。エネミーの差別化は原則このアセットの値だけで行い、
/// データで表せない挙動（近接 / 遠距離の当て方）だけを <see cref="EnemyAttackKind"/> 別のサブクラスへ委ねる。
///
/// 仕様は docs/enemy-system-spec.md 第 4 章に対応する。
/// 実際に値を読むのはサーバーのみだが、プレハブがクライアントビルドにも含まれるため _Shared に置く。
/// </summary>
[CreateAssetMenu(fileName = "EnemyDefinition", menuName = "SeamlessMMO/Enemy Definition")]
public class EnemyDefinition : ScriptableObject
{
    [Header("Identity")]
    [Tooltip("ログ・集計用の識別子（例: enemy01）。")]
    [SerializeField] private string enemyId = "enemy00";
    [Tooltip("表示名。")]
    [SerializeField] private string displayName = "Enemy";
    [Min(1)]
    [Tooltip("表示用のレベル。クライアントの敵ネームプレートはこの定義値だけを表示する。")]
    [SerializeField] private int level = 1;
    [Tooltip("Addressables のプレハブキー（例: Entity/Enemy01）。転送・再生成時の同一性の根拠。")]
    [SerializeField] private string prefabKey = "Entity/Enemy";

    [Header("Vitals")]
    [Min(1)]
    [Tooltip("最大 HP。")]
    [SerializeField] private int maxHealth = 30;
    [Min(0)]
    [Tooltip("撃破したプレイヤーへ付与する経験値。")]
    [SerializeField] private int experienceReward = 10;
    [Min(0f)]
    [Tooltip("撃破からスポナーが補充するまでの秒数。")]
    [SerializeField] private float respawnDelaySec = 15f;

    [Header("Movement")]
    [Min(0f)]
    [Tooltip("徘徊時の移動速度。PlayerMovement の moveSpeed を上書きする。")]
    [SerializeField] private float moveSpeed = 2f;
    [Min(1f)]
    [Tooltip("追跡時の速度倍率。")]
    [SerializeField] private float chaseSpeedMultiplier = 1.5f;
    [Min(0f)]
    [Tooltip("アンカー（スポーン地点）からの徘徊半径。")]
    [SerializeField] private float wanderRadius = 6f;
    [Min(0f)]
    [Tooltip("次の徘徊目標を選び直すまでの最短秒数。")]
    [SerializeField] private float minRetargetIntervalSec = 2f;
    [Min(0f)]
    [Tooltip("次の徘徊目標を選び直すまでの最長秒数。")]
    [SerializeField] private float maxRetargetIntervalSec = 5f;
    [Min(0.01f)]
    [Tooltip("目標地点へ到達したとみなす水平距離。")]
    [SerializeField] private float arrivalDistance = 0.5f;

    [Header("Perception")]
    [Min(0f)]
    [Tooltip("索敵半径。この距離内の敵対陣営プレイヤーを標的にする。")]
    [SerializeField] private float detectionRadius = 12f;
    [Min(0f)]
    [Tooltip("標的がこの距離を超えたら追跡を打ち切る。detectionRadius 以上であること。")]
    [SerializeField] private float deaggroRadius = 18f;
    [Min(0f)]
    [Tooltip("アンカーからこの距離を超えたら強制帰還する。deaggroRadius 以上であること。")]
    [SerializeField] private float leashRadius = 25f;

    [Header("Combat")]
    [Tooltip("攻撃手段。Melee は MeleeEnemy、Ranged は RangedEnemy が実装する。")]
    [SerializeField] private EnemyAttackKind attackKind = EnemyAttackKind.Melee;
    [Min(0f)]
    [Tooltip("攻撃可能距離。")]
    [SerializeField] private float attackRange = 2f;
    [Min(0f)]
    [Tooltip("攻撃間隔（秒）。")]
    [SerializeField] private float attackCooldownSec = 1.5f;
    [Min(0f)]
    [Tooltip("攻撃解放後、再び移動や次の行動へ遷移するまでの硬直時間（秒）。")]
    [SerializeField] private float attackRecoverySec;
    [Min(0f)]
    [Tooltip("攻撃判定が出るまでの溜め時間（秒）。この間に離脱されると空振りになる。")]
    [SerializeField] private float attackWindupSec = 0.4f;
    [Min(0)]
    [Tooltip("与ダメージ。Ranged では投射物へ引き継ぐ。")]
    [SerializeField] private int attackDamage = 5;
    [Range(0f, 180f)]
    [Tooltip("近接攻撃の有効角度（正面からの片側角度）。")]
    [SerializeField] private float meleeHalfAngleDeg = 60f;
    [Tooltip("Ranged のときに発射する投射物の Addressables キー。")]
    [SerializeField] private string projectileKey = "Entity/Arrow";

    [Header("AI")]
    [Tooltip("この種類がサーバーで実行する Unity Behavior Graph。必ず割り当てる。")]
    [SerializeField] private BehaviorGraph behaviorGraph;

    /// <summary>ログ・集計用の識別子。</summary>
    public string EnemyId => enemyId;
    /// <summary>表示名。</summary>
    public string DisplayName => displayName;
    /// <summary>表示用のレベル。</summary>
    public int Level => Mathf.Max(1, level);
    /// <summary>Addressables のプレハブキー。</summary>
    public string PrefabKey => prefabKey;
    /// <summary>最大 HP。</summary>
    public int MaxHealth => maxHealth;
    /// <summary>撃破したプレイヤーへ付与する経験値。</summary>
    public int ExperienceReward => experienceReward;
    /// <summary>撃破からスポナーが補充するまでの秒数。</summary>
    public float RespawnDelaySec => respawnDelaySec;
    /// <summary>徘徊時の移動速度。</summary>
    public float MoveSpeed => moveSpeed;
    /// <summary>追跡時の速度倍率。</summary>
    public float ChaseSpeedMultiplier => chaseSpeedMultiplier;
    /// <summary>アンカーからの徘徊半径。</summary>
    public float WanderRadius => wanderRadius;
    /// <summary>次の徘徊目標を選び直すまでの最短秒数。</summary>
    public float MinRetargetIntervalSec => minRetargetIntervalSec;
    /// <summary>次の徘徊目標を選び直すまでの最長秒数。</summary>
    public float MaxRetargetIntervalSec => Mathf.Max(minRetargetIntervalSec, maxRetargetIntervalSec);
    /// <summary>目標地点へ到達したとみなす水平距離。</summary>
    public float ArrivalDistance => arrivalDistance;
    /// <summary>索敵半径。</summary>
    public float DetectionRadius => detectionRadius;
    /// <summary>追跡を打ち切る距離。索敵半径を下回らないよう補正した値を返す。</summary>
    public float DeaggroRadius => Mathf.Max(detectionRadius, deaggroRadius);
    /// <summary>強制帰還する、アンカーからの距離。追跡打ち切り距離を下回らないよう補正した値を返す。</summary>
    public float LeashRadius => Mathf.Max(DeaggroRadius, leashRadius);
    /// <summary>攻撃手段。</summary>
    public EnemyAttackKind AttackKind => attackKind;
    /// <summary>攻撃可能距離。</summary>
    public float AttackRange => attackRange;
    /// <summary>攻撃間隔（秒）。</summary>
    public float AttackCooldownSec => attackCooldownSec;
    /// <summary>攻撃解放後の硬直時間。</summary>
    public float AttackRecoverySec => Mathf.Min(attackCooldownSec, attackRecoverySec);
    /// <summary>攻撃判定が出るまでの溜め時間（秒）。</summary>
    public float AttackWindupSec => attackWindupSec;
    /// <summary>与ダメージ。</summary>
    public int AttackDamage => attackDamage;
    /// <summary>近接攻撃の有効角度（正面からの片側角度）。</summary>
    public float MeleeHalfAngleDeg => meleeHalfAngleDeg;
    /// <summary>Ranged のときに発射する投射物の Addressables キー。</summary>
    public string ProjectileKey => projectileKey;
    /// <summary>この種類がサーバーで実行する Unity Behavior Graph。未設定の場合は実行時に停止する。</summary>
    public BehaviorGraph BehaviorGraph => behaviorGraph;

    /// <summary>
    /// 半径の大小関係など、破綻すると挙動が固まる設定をエディタ上で検出して報告します。
    /// 実行時はプロパティ側で補正するため、ここでは値を書き換えずに警告だけ出します。
    /// </summary>
    private void OnValidate()
    {
        if (deaggroRadius < detectionRadius)
        {
            Debug.LogWarning(
                $"[EnemyDefinition] {name}: deaggroRadius({deaggroRadius}) が detectionRadius({detectionRadius}) を下回っています。実行時は detectionRadius へ引き上げられます。",
                this);
        }

        if (leashRadius < deaggroRadius)
        {
            Debug.LogWarning(
                $"[EnemyDefinition] {name}: leashRadius({leashRadius}) が deaggroRadius({deaggroRadius}) を下回っています。実行時は deaggroRadius へ引き上げられます。",
                this);
        }

        if (maxRetargetIntervalSec < minRetargetIntervalSec)
        {
            Debug.LogWarning(
                $"[EnemyDefinition] {name}: maxRetargetIntervalSec({maxRetargetIntervalSec}) が minRetargetIntervalSec({minRetargetIntervalSec}) を下回っています。実行時は minRetargetIntervalSec へ引き上げられます。",
                this);
        }

        if (attackKind == EnemyAttackKind.Ranged && string.IsNullOrWhiteSpace(projectileKey))
        {
            Debug.LogWarning(
                $"[EnemyDefinition] {name}: attackKind が Ranged ですが projectileKey が空です。攻撃は発生しません。",
                this);
        }
    }
}
