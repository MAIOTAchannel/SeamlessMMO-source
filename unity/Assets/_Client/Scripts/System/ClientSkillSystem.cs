using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>クライアントが表示に使う、スキル 1 件分の状態。すべてサーバーから配信された値。</summary>
public sealed class ClientSkillView
{
    public string SkillId = string.Empty;
    public string Name = string.Empty;
    public string Description = string.Empty;
    public int RequiredLevel;
    public int PointCost;
    public string ParentSkillId = string.Empty;
    public int TreeRow;
    public int TreeColumn;
    public float CooldownSeconds;
    public bool IsUnlocked;
    public bool IsLearned;
    public bool CanUnlock;

    /// <summary>サーバーが配信した時点でのクールダウン残り秒。</summary>
    public float ServerRemainingCooldownSeconds;

    /// <summary>上の値を受け取ったときのクライアント時刻（<c>Time.realtimeSinceStartup</c>）。</summary>
    public float ReceivedAtRealtime;
}

/// <summary>
/// スキルの状態をサーバーから受け取って保持し、使用要求を送るクライアント側システム。
///
/// **判定を自前で行わない**のが原則。クールダウンの残り秒は表示のために減算するだけで、
/// 使用できるかどうかは必ずサーバーが決める（要求を送って状態配信で確定させる）。
/// 仕様は docs/skill-system-spec.md 第 5 章に対応する。
/// </summary>
public class ClientSkillSystem : MonoBehaviour, INetworkPacketHandler, IClientProgressStateStage
{
    private Dictionary<string, ClientSkillView> _skillsById = new();

    /// <summary>カタログ順を保つための表示順リスト。初回配信の到着順をそのまま採用する。</summary>
    private List<string> _order = new();

    /// <summary>スキルバーのスロット数。サーバーの SkillService.LoadoutSlotCount と一致させる。</summary>
    public const int LoadoutSlotCount = 6;

    /// <summary>サーバー配信済みの未使用スキルポイント。解除可否の最終判断はサーバーです。</summary>
    public int SkillPoints => FindFirstObjectByType<ClientStatusSystem>()?.UnspentSkillPoints ?? 0;

    /// <summary>
    /// スロット番号ごとの SkillId。空文字は未割り当て。
    /// 割り当てはサーバーが持つので、ここは配信された内容の写しにすぎない。
    /// </summary>
    private string[] _loadout = CreateEmptyLoadout();
    private NetPeer _stagePeer;
    private bool _stageFull, _stageFailed, _stageSkill, _stageLoadout;
    private readonly Dictionary<string, ClientSkillView> _stagedSkills = new();
    private readonly List<string> _stagedOrder = new();
    private string[] _stagedLoadout;
    private readonly HashSet<int> _stagedLoadoutSlots = new();
    internal sealed class ProgressReplacement
    {
        internal ClientSkillSystem Target;
        internal Dictionary<string, ClientSkillView> SkillsById;
        internal List<string> Order;
        internal string[] Loadout;
        internal bool PublishSkillsChanged;
        internal bool PublishLoadoutChanged;
    }

    /// <summary>スキルの状態が変化したときに発火します。HUD の再描画に使います。</summary>
    public event Action SkillsChanged;

    /// <summary>スロットの割り当てが変化したときに発火します。</summary>
    public event Action LoadoutChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientSkillSystem>() != null)
            return;

        client.gameObject.AddComponent<ClientSkillSystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<SkillStatePacket, NetPeer>(OnSkillStateFromPeer);
        processor.SubscribeReusable<SkillLoadoutStatePacket, NetPeer>(OnSkillLoadoutStateFromPeer);
    }

    /// <summary>スロット番号順の SkillId。空文字は未割り当て。</summary>
    public IReadOnlyList<string> GetLoadout() => _loadout;

    /// <summary>
    /// 指定スロットに割り当てられたスキルを返します。未割り当てや未配信なら null。
    /// </summary>
    /// <param name="slot">スロット番号（0 起点）。</param>
    /// <returns>そのスロットのスキル。無ければ null。</returns>
    public ClientSkillView GetSlotSkill(int slot)
    {
        if (slot < 0 || slot >= _loadout.Length)
            return null;

        string skillId = _loadout[slot];
        if (string.IsNullOrEmpty(skillId))
            return null;

        return _skillsById.TryGetValue(skillId, out ClientSkillView view) ? view : null;
    }

    /// <summary>
    /// スロットへスキルを割り当てるよう要求します。
    /// 反映はサーバーからの <see cref="SkillLoadoutStatePacket"/> で確定します。
    /// </summary>
    /// <param name="slot">スロット番号（0 起点）。</param>
    /// <param name="skillId">割り当てるスキル ID。空文字なら解除。</param>
    public void RequestAssignSlot(int slot, string skillId)
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = ResolveGatewayPeer(client);
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientSkillSystem] Gateway へ未接続のため、スロット割り当てを送れません。");
            return;
        }

        if (!client.TrySendProgressCommand("AssignSkillLoadout", new SkillLoadoutAssignRequestPacket
        {
            Slot = slot,
            SkillId = skillId ?? string.Empty,
        }))
            Debug.LogWarning("[ClientSkillSystem] 先行する進行要求の確定待ち、または v2 セッション未確立のため割り当てを送れません。");
    }

    /// <summary>スキルツリーの解除を要求します。反映は次の状態配信で確定します。</summary>
    public void RequestUnlock(string skillId)
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = ResolveGatewayPeer(client);
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientSkillSystem] Gateway へ未接続のため、スキル解除を送れません。");
            return;
        }

        if (!client.TrySendProgressCommand("UnlockSkill", new SkillUnlockRequestPacket { SkillId = skillId ?? string.Empty }))
            Debug.LogWarning("[ClientSkillSystem] 先行する進行要求の確定待ち、または v2 セッション未確立のため解除要求を送れません。");
    }

    private void OnSkillLoadoutState(SkillLoadoutStatePacket packet) { if (packet != null && packet.Slot >= 0 && packet.Slot < LoadoutSlotCount) { _loadout[packet.Slot] = packet.SkillId ?? string.Empty; LoadoutChanged?.Invoke(); } }
    private void OnSkillLoadoutStateFromPeer(SkillLoadoutStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || packet.Slot < 0 || packet.Slot >= LoadoutSlotCount || !_stagedLoadoutSlots.Add(packet.Slot)) { _stageFailed = true; return; }
        _stagedLoadout[packet.Slot] = packet.SkillId ?? string.Empty;
        _stageLoadout = true;
    }

    private static string[] CreateEmptyLoadout()
    {
        var loadout = new string[LoadoutSlotCount];
        for (int i = 0; i < loadout.Length; i++)
            loadout[i] = string.Empty;

        return loadout;
    }

    /// <summary>表示順に並んだ全スキル（未解放を含む）。</summary>
    public IReadOnlyList<ClientSkillView> GetOrderedSkills()
    {
        var views = new List<ClientSkillView>(_order.Count);
        foreach (string skillId in _order)
        {
            if (_skillsById.TryGetValue(skillId, out ClientSkillView view))
                views.Add(view);
        }

        return views;
    }

    /// <summary>
    /// 表示用のクールダウン残り秒を返します。サーバー配信値からの経過分を引くだけで、
    /// 使用可否の判定には使いません。
    /// </summary>
    /// <param name="view">対象スキル。</param>
    /// <returns>残り秒。明けていれば 0。</returns>
    public float GetDisplayRemainingCooldown(ClientSkillView view)
    {
        if (view == null)
            return 0f;

        return ComputeRemainingCooldown(
            view.ServerRemainingCooldownSeconds,
            Time.realtimeSinceStartup - view.ReceivedAtRealtime);
    }

    /// <summary>
    /// サーバー配信値と受信からの経過秒から、表示用の残り秒を求めます。
    /// </summary>
    /// <param name="serverRemainingSeconds">サーバーが配信した残り秒。</param>
    /// <param name="secondsSinceReceived">受信からの経過秒。</param>
    /// <returns>残り秒。負にはならない。</returns>
    public static float ComputeRemainingCooldown(float serverRemainingSeconds, float secondsSinceReceived)
        => Mathf.Max(0f, serverRemainingSeconds - Mathf.Max(0f, secondsSinceReceived));

    private void OnSkillState(SkillStatePacket packet) { if (packet != null) { ClientSkillView direct = GetOrCreate(packet.SkillId); CopySkill(packet, direct); SkillsChanged?.Invoke(); } }
    private void OnSkillStateFromPeer(SkillStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || string.IsNullOrWhiteSpace(packet.SkillId) || _stagedSkills.ContainsKey(packet.SkillId)) { _stageFailed = true; return; }
        ClientSkillView view = new() { SkillId = packet.SkillId };
        CopySkill(packet, view);
        _stagedSkills.Add(view.SkillId, view);
        _stagedOrder.Add(view.SkillId);
        _stageSkill = true;
    }

    private static void CopySkill(SkillStatePacket packet, ClientSkillView view)
    {
        view.Name = packet.Name;
        view.Description = packet.Description;
        view.RequiredLevel = packet.RequiredLevel;
        view.PointCost = packet.PointCost;
        view.ParentSkillId = packet.ParentSkillId;
        view.TreeRow = packet.TreeRow;
        view.TreeColumn = packet.TreeColumn;
        view.CooldownSeconds = packet.CooldownSeconds;
        view.IsUnlocked = packet.IsUnlocked;
        view.IsLearned = packet.IsLearned;
        view.CanUnlock = packet.CanUnlock;
        view.ServerRemainingCooldownSeconds = packet.RemainingCooldownSeconds;
        view.ReceivedAtRealtime = Time.realtimeSinceStartup;

    }

    public void BeginProgressStage(NetPeer peer, int generation, bool fullSnapshot)
    {
        _stagePeer = peer; _stageFull = fullSnapshot; _stageFailed = false; _stageSkill = _stageLoadout = false;
        _stagedSkills.Clear(); _stagedOrder.Clear(); _stagedLoadoutSlots.Clear(); _stagedLoadout = CreateEmptyLoadout();
    }
    public void DiscardProgressStage() { _stagePeer = null; _stagedSkills.Clear(); _stagedOrder.Clear(); _stagedLoadoutSlots.Clear(); _stagedLoadout = null; }
    public bool ValidateProgressStage(bool fullSnapshot, out string error)
    {
        error = string.Empty;
        if (_stageFailed || (fullSnapshot && _stagedLoadoutSlots.Count != LoadoutSlotCount)) { error = "Skill state が不完全または重複しています。"; return false; }
        return true;
    }
    public bool HasStagedDomain(string domain) => string.Equals(domain, "Skill", StringComparison.Ordinal) && (_stageSkill || _stageLoadout);
    public int GetStagedCount(string packetKind) => packetKind switch
    {
        "Skill" => _stagedSkills.Count,
        "SkillLoadout" => _stagedLoadoutSlots.Count,
        _ => 0,
    };
    internal bool TryPrepareProgressReplacement(out ProgressReplacement replacement, out string error)
    {
        replacement = null;
        if (!ValidateProgressStage(_stageFull, out error))
            return false;

        List<string> sourceOrder = _stageSkill ? _stagedOrder : _order;
        Dictionary<string, ClientSkillView> sourceSkills = _stageSkill ? _stagedSkills : _skillsById;
        List<string> order = new(sourceOrder);
        var skills = new Dictionary<string, ClientSkillView>(sourceSkills.Count);
        foreach (string id in order)
            if (sourceSkills.TryGetValue(id, out ClientSkillView view))
                skills.Add(id, CloneSkill(view));
        replacement = new ProgressReplacement
        {
            Target = this,
            SkillsById = skills,
            Order = order,
            Loadout = (string[])(_stageLoadout ? _stagedLoadout : _loadout).Clone(),
            PublishSkillsChanged = _stageSkill,
            PublishLoadoutChanged = _stageLoadout,
        };
        error = string.Empty;
        return true;
    }

    // The Client calls this concrete, non-virtual method only after all four replacements exist.
    // Keep this body to assignments: it is the atomic live-state swap boundary.
    internal void CommitPreparedProgressReplacement(ProgressReplacement replacement)
    {
        _skillsById = replacement.SkillsById;
        _order = replacement.Order;
        _loadout = replacement.Loadout;
    }

    internal void PublishPreparedProgressReplacement(ProgressReplacement replacement)
    {
        if (replacement.PublishSkillsChanged)
            SkillsChanged?.Invoke();
        if (replacement.PublishLoadoutChanged)
            LoadoutChanged?.Invoke();
    }

    private static ClientSkillView CloneSkill(ClientSkillView source)
    {
        return new ClientSkillView
        {
            SkillId = source.SkillId,
            Name = source.Name,
            Description = source.Description,
            RequiredLevel = source.RequiredLevel,
            PointCost = source.PointCost,
            ParentSkillId = source.ParentSkillId,
            TreeRow = source.TreeRow,
            TreeColumn = source.TreeColumn,
            CooldownSeconds = source.CooldownSeconds,
            IsUnlocked = source.IsUnlocked,
            IsLearned = source.IsLearned,
            CanUnlock = source.CanUnlock,
            ServerRemainingCooldownSeconds = source.ServerRemainingCooldownSeconds,
            ReceivedAtRealtime = source.ReceivedAtRealtime,
        };
    }

    private static bool AcceptProgressPacket(NetPeer peer, IClientProgressStatePacket packet)
    {
        Client client = FindFirstObjectByType<Client>();
        return client == null || client.TryAcceptProgressStatePacket(peer, packet);
    }

    private static void RejectUnexpectedProgressPacket(NetPeer peer)
    {
        FindFirstObjectByType<Client>()?.RejectUnexpectedProgressStatePacket(peer);
    }

    private ClientSkillView GetOrCreate(string skillId)
    {
        if (_skillsById.TryGetValue(skillId, out ClientSkillView view))
            return view;

        view = new ClientSkillView { SkillId = skillId };
        _skillsById.Add(skillId, view);
        _order.Add(skillId);
        return view;
    }

    /// <summary>スキルの使用を要求します。成否はサーバーからの状態配信で確定します。</summary>
    /// <param name="skillId">スキル ID。</param>
    public void RequestUse(string skillId)
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = ResolveGatewayPeer(client);
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientSkillSystem] Gateway へ未接続のため、スキル要求を送れません。");
            return;
        }

        client.SendControlPacket(gatewayPeer, new SkillUseRequestPacket { SkillId = skillId });
    }

    /// <summary>
    /// Gateway の peer を解決します。設計上クライアントの接続は Gateway への 1 本だけなので
    /// （docs/seamless-gateway-design.md 第 2 章）、最初の peer をそのまま使います。
    /// </summary>
    private static NetPeer ResolveGatewayPeer(Client client)
        => client != null ? client.NetManager?.FirstPeer : null;
}
