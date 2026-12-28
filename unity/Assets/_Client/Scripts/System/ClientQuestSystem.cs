using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>クエストの進行状態。Gateway 側の QuestStatus と数値を一致させること。</summary>
public enum ClientQuestStatus
{
    /// <summary>受注可能。</summary>
    Available = 0,
    /// <summary>受注中。</summary>
    Active = 1,
    /// <summary>全目的達成。報酬未受取。</summary>
    Completed = 2,
    /// <summary>報酬受取済み。</summary>
    Claimed = 3,
}

/// <summary>クライアントが表示に使う、クエスト 1 件分の状態。すべてサーバーから配信された値。</summary>
public sealed class ClientQuestView
{
    /// <summary>クエストの目的 1 件分の進行。</summary>
    public sealed class Objective
    {
        public string Description = string.Empty;
        public long Progress;
        public long Required;

        /// <summary>この目的が満たされているか。</summary>
        public bool IsSatisfied => Required > 0 && Progress >= Required;
    }

    public string QuestId = string.Empty;
    public ClientQuestStatus Status = ClientQuestStatus.Available;
    public string Title = string.Empty;
    public string Summary = string.Empty;
    public long RewardExperience;
    /// <summary>Gateway が前提・同時受注数を確認した結果。クライアントは推測しない。</summary>
    public bool CanAccept;
    public bool CanAbandon = true;
    public string UnavailableReason = string.Empty;
    /// <summary>Adventure quest の受注・報告だけを許す固定 NPC Node。空なら通常クエスト。</summary>
    public string RequesterNodeId = string.Empty;
    public string NextObjective = string.Empty;

    public bool RequiresRequesterInteraction => !string.IsNullOrWhiteSpace(RequesterNodeId);

    /// <summary>目的の進行。<see cref="QuestObjectiveStatePacket"/> の到着順ではなく index 順に並ぶ。</summary>
    public readonly List<Objective> Objectives = new();
}

/// <summary>
/// クエストの状態をサーバーから受け取って保持し、受注・放棄・受取の要求を送るクライアント側システム（ガント 46 番）。
///
/// **進行を自前で数えない**のが原則。表示するのはサーバーが配信した値だけで、
/// 要求の成否も必ずサーバーからの状態配信で確定させる（楽観更新はしない）。
/// 仕様は docs/quest-system-spec.md 第 6 章に対応する。
/// </summary>
public class ClientQuestSystem : MonoBehaviour, INetworkPacketHandler, IClientProgressStateStage
{
    private Dictionary<string, ClientQuestView> _questsById = new();

    /// <summary>カタログ順を保つための表示順リスト。初回配信の到着順をそのまま採用する。</summary>
    private List<string> _order = new();
    private NetPeer _stagePeer;
    private bool _stageFull, _stageFailed, _stageQuest;
    private readonly Dictionary<string, ClientQuestView> _stagedQuests = new();
    private readonly List<string> _stagedOrder = new();
    private readonly HashSet<string> _stagedObjectiveKeys = new();
    private string _stagedRewardQuest;
    private long _stagedRewardExperience, _stagedTotalExperience;
    internal sealed class ProgressReplacement
    {
        internal ClientQuestSystem Target;
        internal Dictionary<string, ClientQuestView> QuestsById;
        internal List<string> Order;
        internal long TotalExperience;
        internal bool PublishQuestsChanged;
        internal string RewardQuest;
        internal long RewardExperience;
    }

    /// <summary>受取済み報酬経験値の累計（サーバー確定値）。</summary>
    public long TotalExperience { get; private set; }

    /// <summary>クエストの状態が変化したときに発火します。HUD の再描画に使います。</summary>
    public event Action QuestsChanged;

    /// <summary>報酬が確定したときに発火します。引数は (クエスト ID, 獲得経験値)。</summary>
    public event Action<string, long> RewardGranted;

    /// <summary>
    /// シーンロード後、Client が存在し ClientQuestSystem が未追加であれば Client の GameObject へ自己追加します。
    /// シーン編集を避けるための起動フック（ClientCombatSystem と同じ規約）。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientQuestSystem>() != null)
            return;

        client.gameObject.AddComponent<ClientQuestSystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    /// <summary>
    /// クエストの状態配信と報酬通知を、それぞれの反映処理へ割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<QuestStatePacket, NetPeer>(OnQuestStateFromPeer);
        processor.SubscribeReusable<QuestObjectiveStatePacket, NetPeer>(OnQuestObjectiveStateFromPeer);
        processor.SubscribeReusable<QuestRewardGrantedPacket, NetPeer>(OnQuestRewardGrantedFromPeer);
    }

    /// <summary>表示順に並んだ全クエスト（未受注を含む）。</summary>
    public IReadOnlyList<ClientQuestView> GetOrderedQuests()
    {
        var views = new List<ClientQuestView>(_order.Count);
        foreach (string questId in _order)
        {
            if (_questsById.TryGetValue(questId, out ClientQuestView view))
                views.Add(view);
        }

        return views;
    }

    // -------------------------------------------------------------------------
    // 受信
    // -------------------------------------------------------------------------

    private void OnQuestState(QuestStatePacket packet) { if (packet != null) { ClientQuestView direct = GetOrCreate(packet.QuestId); ApplyQuestState(packet, direct); QuestsChanged?.Invoke(); } }
    private void OnQuestStateFromPeer(QuestStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || string.IsNullOrWhiteSpace(packet.QuestId) || _stagedQuests.ContainsKey(packet.QuestId) || !IsValidQuestObjectiveCount(packet.ObjectiveCount)) { _stageFailed = true; return; }
        ClientQuestView view = new() { QuestId = packet.QuestId };
        ApplyQuestState(packet, view);

        _stagedQuests.Add(view.QuestId, view); _stagedOrder.Add(view.QuestId); _stageQuest = true;
    }

    private void OnQuestObjectiveState(QuestObjectiveStatePacket packet) { if (packet != null && _questsById.TryGetValue(packet.QuestId, out ClientQuestView direct) && packet.ObjectiveIndex >= 0 && packet.ObjectiveIndex < direct.Objectives.Count) { ApplyObjective(packet, direct.Objectives[packet.ObjectiveIndex]); QuestsChanged?.Invoke(); } }
    private void OnQuestObjectiveStateFromPeer(QuestObjectiveStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        string key = packet?.QuestId + ":" + packet?.ObjectiveIndex;
        if (packet == null || !_stagedQuests.TryGetValue(packet.QuestId, out ClientQuestView view) || packet.ObjectiveIndex < 0 || packet.ObjectiveIndex >= view.Objectives.Count || !_stagedObjectiveKeys.Add(key)) { _stageFailed = true; return; }

        ApplyObjective(packet, view.Objectives[packet.ObjectiveIndex]);

    }

    private void OnQuestRewardGranted(QuestRewardGrantedPacket packet) { if (packet != null) { TotalExperience = packet.TotalExperience; RewardGranted?.Invoke(packet.QuestId, packet.Experience); QuestsChanged?.Invoke(); } }
    private void OnQuestRewardGrantedFromPeer(QuestRewardGrantedPacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        RejectUnexpectedProgressPacket(peer);
        _stageFailed = true;
    }

    private ClientQuestView GetOrCreate(string questId)
    {
        if (_questsById.TryGetValue(questId, out ClientQuestView view))
            return view;

        view = new ClientQuestView { QuestId = questId };
        _questsById.Add(questId, view);
        _order.Add(questId);
        return view;
    }

    private static void ApplyQuestState(QuestStatePacket packet, ClientQuestView view)
    {
        view.Status = (ClientQuestStatus)packet.Status; view.Title = packet.Title; view.Summary = packet.Summary; view.RewardExperience = packet.RewardExperience;
        view.CanAccept = packet.CanAccept; view.CanAbandon = packet.CanAbandon; view.UnavailableReason = packet.UnavailableReason;
        view.RequesterNodeId = packet.RequesterNodeId; view.NextObjective = packet.NextObjective;
        int count = Mathf.Max(0, packet.ObjectiveCount); while (view.Objectives.Count < count) view.Objectives.Add(new ClientQuestView.Objective()); while (view.Objectives.Count > count) view.Objectives.RemoveAt(view.Objectives.Count - 1);
    }

    internal static bool IsValidQuestObjectiveCount(int objectiveCount)
        => objectiveCount is >= 0 and <= Client.MaxQuestObjectivesPerQuest;

    private static void ApplyObjective(QuestObjectiveStatePacket packet, ClientQuestView.Objective objective) { objective.Description = packet.Description; objective.Progress = packet.Progress; objective.Required = packet.Required; }

    public void BeginProgressStage(NetPeer peer, int generation, bool fullSnapshot)
    {
        _stagePeer = peer; _stageFull = fullSnapshot; _stageFailed = _stageQuest = false; _stagedQuests.Clear(); _stagedOrder.Clear(); _stagedObjectiveKeys.Clear(); _stagedRewardQuest = string.Empty;
    }
    public void DiscardProgressStage() { _stagePeer = null; _stagedQuests.Clear(); _stagedOrder.Clear(); _stagedObjectiveKeys.Clear(); _stagedRewardQuest = string.Empty; }
    public bool ValidateProgressStage(bool fullSnapshot, out string error)
    {
        error = string.Empty;
        if (_stageFailed) { error = "Quest state が不正です。"; return false; }
        foreach (ClientQuestView q in _stagedQuests.Values) if (q.Objectives.Count > 0 && !_stagedObjectiveKeys.Where(x => x.StartsWith(q.QuestId + ":", StringComparison.Ordinal)).Select(x => x.Substring(x.LastIndexOf(':') + 1)).Select(int.Parse).OrderBy(x => x).SequenceEqual(Enumerable.Range(0, q.Objectives.Count))) { error = "Quest objective が欠落しています。"; return false; }
        return true;
    }
    public bool HasStagedDomain(string domain) => string.Equals(domain, "Quest", StringComparison.Ordinal) && (_stageQuest || !string.IsNullOrEmpty(_stagedRewardQuest));
    public int GetStagedCount(string packetKind) => packetKind switch
    {
        "Quest" => _stagedQuests.Count,
        "QuestObjective" => _stagedObjectiveKeys.Count,
        _ => 0,
    };
    internal bool TryPrepareProgressReplacement(out ProgressReplacement replacement, out string error)
    {
        replacement = null;
        if (!ValidateProgressStage(_stageFull, out error))
            return false;

        List<string> sourceOrder = _stageQuest ? _stagedOrder : _order;
        Dictionary<string, ClientQuestView> sourceQuests = _stageQuest ? _stagedQuests : _questsById;
        List<string> order = new(sourceOrder);
        var quests = new Dictionary<string, ClientQuestView>(sourceQuests.Count);
        foreach (string id in order)
            if (sourceQuests.TryGetValue(id, out ClientQuestView view))
                quests.Add(id, CloneQuest(view));
        replacement = new ProgressReplacement
        {
            Target = this,
            QuestsById = quests,
            Order = order,
            TotalExperience = string.IsNullOrEmpty(_stagedRewardQuest) ? TotalExperience : _stagedTotalExperience,
            PublishQuestsChanged = _stageQuest || !string.IsNullOrEmpty(_stagedRewardQuest),
            RewardQuest = _stagedRewardQuest,
            RewardExperience = _stagedRewardExperience,
        };
        error = string.Empty;
        return true;
    }

    // The Client calls this concrete, non-virtual method only after all four replacements exist.
    // Keep this body to assignments: it is the atomic live-state swap boundary.
    internal void CommitPreparedProgressReplacement(ProgressReplacement replacement)
    {
        _questsById = replacement.QuestsById;
        _order = replacement.Order;
        TotalExperience = replacement.TotalExperience;
    }

    internal void PublishPreparedProgressReplacement(ProgressReplacement replacement)
    {
        if (!string.IsNullOrEmpty(replacement.RewardQuest))
            RewardGranted?.Invoke(replacement.RewardQuest, replacement.RewardExperience);
        if (replacement.PublishQuestsChanged)
            QuestsChanged?.Invoke();
    }

    private static ClientQuestView CloneQuest(ClientQuestView source)
    {
        var result = new ClientQuestView
        {
            QuestId = source.QuestId,
            Status = source.Status,
            Title = source.Title,
            Summary = source.Summary,
            RewardExperience = source.RewardExperience,
            CanAccept = source.CanAccept,
            CanAbandon = source.CanAbandon,
            UnavailableReason = source.UnavailableReason,
            RequesterNodeId = source.RequesterNodeId,
            NextObjective = source.NextObjective,
        };
        foreach (ClientQuestView.Objective objective in source.Objectives)
            result.Objectives.Add(new ClientQuestView.Objective { Description = objective.Description, Progress = objective.Progress, Required = objective.Required });
        return result;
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

    // -------------------------------------------------------------------------
    // 送信
    // -------------------------------------------------------------------------

    /// <summary>クエストの受注を要求します。成否はサーバーからの状態配信で確定します。</summary>
    /// <param name="questId">クエスト ID。</param>
    public void RequestAccept(string questId)
        => SendRequest("AcceptQuest", new QuestAcceptRequestPacket { QuestId = questId });

    /// <summary>受注中クエストの放棄を要求します。</summary>
    /// <param name="questId">クエスト ID。</param>
    public void RequestAbandon(string questId)
        => SendRequest("AbandonQuest", new QuestAbandonRequestPacket { QuestId = questId });

    /// <summary>達成済みクエストの報酬受取を要求します。</summary>
    /// <param name="questId">クエスト ID。</param>
    public void RequestClaim(string questId)
        => SendRequest("ClaimQuestReward", new QuestClaimRequestPacket { QuestId = questId });

    /// <summary>
    /// 状態に応じた主操作（受注 / 報酬受取）を要求します。HUD のキー操作から使います。
    /// </summary>
    /// <param name="view">対象クエスト。</param>
    public void RequestPrimaryAction(ClientQuestView view)
    {
        if (view == null)
            return;

        // Adventure quest は HUD/メニューのクリックで client が直接受注・報告できない。
        // Gateway が固定 requester node を検証した AdventureInteraction だけを受け付ける。
        if (view.RequiresRequesterInteraction)
            return;

        switch (view.Status)
        {
            case ClientQuestStatus.Available:
                if (view.CanAccept)
                    RequestAccept(view.QuestId);
                break;
            case ClientQuestStatus.Completed:
                RequestClaim(view.QuestId);
                break;
        }
    }

    private void SendRequest<T>(string operation, T packet) where T : class, IClientProgressCommandPacket, new()
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = ResolveGatewayPeer(client);
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientQuestSystem] Gateway へ未接続のため、クエスト要求を送れません。");
            return;
        }

        if (!client.TrySendProgressCommand(operation, packet))
            Debug.LogWarning("[ClientQuestSystem] 先行する進行要求の確定待ち、または v2 セッション未確立のため要求を送れません。");
    }

    /// <summary>
    /// Gateway の peer を解決します。設計上クライアントの接続は Gateway への 1 本だけなので
    /// （docs/seamless-gateway-design.md 第 2 章）、最初の peer をそのまま使います。
    /// </summary>
    /// <param name="client">対象のクライアント。</param>
    /// <returns>Gateway の peer。未接続なら null。</returns>
    private static NetPeer ResolveGatewayPeer(Client client)
        => client != null ? client.NetManager?.FirstPeer : null;
}
