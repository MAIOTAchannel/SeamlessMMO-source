using System;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>
/// レベル・経験値・派生ステータスをサーバーから受け取って保持するクライアント側システム。
///
/// **判定を自前で行わない**のが原則で、表示するのはサーバーが配信した値だけ。
/// クライアントから出せる要求は職の変更だけで、結果は必ず <c>StatusStatePacket</c> の
/// 配信で確定する（要求した値を先に反映しない）。
/// 仕様は docs/status-system-spec.md 第 5 章に対応する。
/// </summary>
public class ClientStatusSystem : MonoBehaviour, INetworkPacketHandler, IClientProgressStateStage
{
    private NetPeer _stagePeer;
    private bool _stageFull;
    private bool _stageFailed;
    private bool _stageHasStatus;
    private StatusStatePacket _stagedStatus;
    internal sealed class ProgressReplacement
    {
        internal ClientStatusSystem Target;
        internal int Level;
        internal long Experience;
        internal long ExperienceToNextLevel;
        internal int UnspentSkillPoints;
        internal int MaxHealth;
        internal int CurrentHealth;
        internal int MaxMana;
        internal int CurrentMana;
        internal ClientCharacterClass Class;
        internal int Attack;
        internal bool PublishStatusChanged;
    }
    public int Level { get; private set; } = 1;
    public long Experience { get; private set; }
    public long ExperienceToNextLevel { get; private set; } = 100;
    public int UnspentSkillPoints { get; private set; }
    public int MaxHealth { get; private set; } = 100;

    /// <summary>現在 HP。ゾーンサーバーが Gateway へ報告した値。</summary>
    public int CurrentHealth { get; private set; } = 100;

    /// <summary>最大 MP。</summary>
    public int MaxMana { get; private set; } = 50;

    /// <summary>現在 MP。消費する仕組みがまだ無いので最大値と同じ。</summary>
    public int CurrentMana { get; private set; } = 50;

    /// <summary>職。表示上の肩書きだけで、ステータスには影響しない。</summary>
    public ClientCharacterClass Class { get; private set; } = ClientCharacterClass.Adventurer;
    public int Attack { get; private set; } = 10;

    /// <summary>ステータスが変化したときに発火します。HUD の再描画に使います。</summary>
    public event Action StatusChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientStatusSystem>() != null)
            return;

        client.gameObject.AddComponent<ClientStatusSystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<StatusStatePacket, NetPeer>(OnStatusStateFromPeer);
    }

    /// <summary>
    /// 職の変更をサーバーへ要求します。<see cref="Class"/> はここでは変えません。
    /// サーバーが受理して配信し直した値だけを反映します。
    /// </summary>
    /// <param name="characterClass">変更後の職。</param>
    public void RequestClassChange(ClientCharacterClass characterClass)
    {
        if (characterClass == Class)
            return;

        Client client = FindFirstObjectByType<Client>();

        // 設計上クライアントの接続は Gateway への 1 本だけ（docs/seamless-gateway-design.md 第 2 章）。
        NetPeer gatewayPeer = client != null ? client.NetManager?.FirstPeer : null;
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientStatusSystem] Gateway へ未接続のため、職の変更を送れません。");
            return;
        }

        if (!client.TrySendProgressCommand("SetCharacterClass", new CharacterClassChangeRequestPacket
        {
            Class = (int)characterClass,
        }))
            Debug.LogWarning("[ClientStatusSystem] 先行する進行要求の確定待ち、または v2 セッション未確立のため職変更を送れません。");
    }

    private void OnStatusState(StatusStatePacket packet)
    {
        ApplyStatus(packet);
        if (packet != null)
            StatusChanged?.Invoke();
    }
    private void OnStatusStateFromPeer(StatusStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer)
        {
            FindFirstObjectByType<Client>()?.RejectUnexpectedProgressStatePacket(peer);
            return;
        }
        if (!AcceptProgressPacket(peer, packet))
        {
            _stageFailed = true;
            return;
        }
        if (_stageHasStatus || packet == null)
        {
            _stageFailed = true;
            return;
        }
        _stageHasStatus = true;
        _stagedStatus = new StatusStatePacket
        {
            Level = packet.Level, Experience = packet.Experience, ExperienceToNextLevel = packet.ExperienceToNextLevel,
            UnspentSkillPoints = packet.UnspentSkillPoints, MaxHealth = packet.MaxHealth, CurrentHealth = packet.CurrentHealth,
            MaxMana = packet.MaxMana, CurrentMana = packet.CurrentMana, Attack = packet.Attack, Class = packet.Class,
        };
    }

    public void BeginProgressStage(NetPeer peer, int generation, bool fullSnapshot)
    {
        _stagePeer = peer;
        _stageFull = fullSnapshot;
        _stageFailed = false;
        _stageHasStatus = false;
        _stagedStatus = null;
    }

    public void DiscardProgressStage()
    {
        _stagePeer = null;
        _stageHasStatus = false;
        _stagedStatus = null;
    }

    public bool ValidateProgressStage(bool fullSnapshot, out string error)
    {
        error = string.Empty;
        if (_stageFailed || (fullSnapshot && !_stageHasStatus)) { error = "Status state が不完全です。"; return false; }
        return true;
    }
    public bool HasStagedDomain(string domain) => string.Equals(domain, "Status", StringComparison.Ordinal) && _stageHasStatus;
    public int GetStagedCount(string packetKind) => packetKind == "Status" && _stageHasStatus ? 1 : 0;

    internal bool TryPrepareProgressReplacement(out ProgressReplacement replacement, out string error)
    {
        replacement = null;
        if (!ValidateProgressStage(_stageFull, out error))
            return false;

        StatusStatePacket source = _stageHasStatus ? _stagedStatus : null;
        replacement = new ProgressReplacement
        {
            Target = this,
            Level = source != null ? source.Level : Level,
            Experience = source != null ? source.Experience : Experience,
            ExperienceToNextLevel = source != null ? source.ExperienceToNextLevel : ExperienceToNextLevel,
            UnspentSkillPoints = source != null ? source.UnspentSkillPoints : UnspentSkillPoints,
            MaxHealth = source != null ? source.MaxHealth : MaxHealth,
            CurrentHealth = source != null ? source.CurrentHealth : CurrentHealth,
            MaxMana = source != null ? source.MaxMana : MaxMana,
            CurrentMana = source != null ? source.CurrentMana : CurrentMana,
            Class = source != null && Enum.IsDefined(typeof(ClientCharacterClass), source.Class) ? (ClientCharacterClass)source.Class : Class,
            Attack = source != null ? source.Attack : Attack,
            PublishStatusChanged = _stageHasStatus,
        };
        error = string.Empty;
        return true;
    }

    // The Client calls this concrete, non-virtual method only after all four replacements exist.
    // Keep this body to assignments: it is the atomic live-state swap boundary.
    internal void CommitPreparedProgressReplacement(ProgressReplacement replacement)
    {
        Level = replacement.Level;
        Experience = replacement.Experience;
        ExperienceToNextLevel = replacement.ExperienceToNextLevel;
        UnspentSkillPoints = replacement.UnspentSkillPoints;
        MaxHealth = replacement.MaxHealth;
        CurrentHealth = replacement.CurrentHealth;
        MaxMana = replacement.MaxMana;
        CurrentMana = replacement.CurrentMana;
        Class = replacement.Class;
        Attack = replacement.Attack;
    }

    internal void PublishPreparedProgressReplacement(ProgressReplacement replacement)
    {
        if (replacement.PublishStatusChanged)
            StatusChanged?.Invoke();
    }

    /// <summary>
    /// 自分の戦闘エンティティへ届いた、サーバー確定 HP を HUD 用の状態へ反映します。
    /// 進行スナップショットのステージ中には触れず、ライブ中の被弾表示だけを更新します。
    /// </summary>
    internal void ApplyCombatHealth(int currentHealth, int maxHealth)
    {
        if (maxHealth <= 0)
            return;

        MaxHealth = maxHealth;
        CurrentHealth = Mathf.Clamp(currentHealth, 0, maxHealth);
        StatusChanged?.Invoke();
    }

    private void ApplyStatus(StatusStatePacket packet)
    {
        if (packet == null)
            return;
        Level = packet.Level;
        Experience = packet.Experience;
        ExperienceToNextLevel = packet.ExperienceToNextLevel;
        UnspentSkillPoints = packet.UnspentSkillPoints;
        MaxHealth = packet.MaxHealth;
        CurrentHealth = packet.CurrentHealth;
        MaxMana = packet.MaxMana;
        CurrentMana = packet.CurrentMana;
        Attack = packet.Attack;
        Class = Enum.IsDefined(typeof(ClientCharacterClass), packet.Class)
            ? (ClientCharacterClass)packet.Class
            : ClientCharacterClass.Adventurer;
    }

    private static bool AcceptProgressPacket(NetPeer peer, IClientProgressStatePacket packet)
    {
        Client client = FindFirstObjectByType<Client>();
        return client == null || client.TryAcceptProgressStatePacket(peer, packet);
    }
}
