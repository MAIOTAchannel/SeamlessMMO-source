using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using Seamless.Admin;
using UnityEngine;

/// <summary>
/// 通常ログイン済み Client に管理パケットを接続します。権限は UI や起動引数で決めず、
/// Gateway の GetCapabilities 成功応答だけを根拠にします。
/// </summary>
public sealed class AdminClientSystem : MonoBehaviour, INetworkPacketHandler
{
    private Client _client;
    private bool _capabilitiesRequested;
    private bool _authorized;
    private sealed class PendingOperation
    {
        public AdminOperation Operation;
        public string Target;
        public float Deadline;
    }
    private readonly Dictionary<string, PendingOperation> _pendingOperations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _revisions = new(StringComparer.Ordinal);
    private readonly List<string> _expiredRequests = new();
    private AdminZoneDto[] _zones = Array.Empty<AdminZoneDto>();
    private float _nextObservationSendTime;
    private Vector3 _lastObservationCenter;

    public bool IsAuthorized => _authorized;
    public long WorldRevision => _revisions.TryGetValue(SelectedTarget, out long revision) ? revision : -1;
    private string SelectedTarget => TargetKey(SelectedZoneName, SelectedZoneInstanceId, SelectedBootLifecycleId);
    private static string TargetKey(string zone, string instance, string boot) => zone + "|" + instance + "|" + boot;
    public event Action<AdminResultPacket> ResultReceived;
    public event Action<AdminOperation, AdminResultPacket> OperationCompleted;
    public event Action<bool> AuthorizationChanged;
    public event Action<AdminZoneDto[]> ZonesUpdated;
    public string SelectedZoneName { get; private set; } = string.Empty;
    public string SelectedZoneInstanceId { get; private set; } = string.Empty;
    public string SelectedBootLifecycleId { get; private set; } = string.Empty;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.GetComponent<AdminClientSystem>() == null)
            client.gameObject.AddComponent<AdminClientSystem>();
    }

    private void Awake()
    {
        _client = GetComponent<Client>();
        _client?.AddPacketHandler(this);
    }

    private void Start()
    {
        _client ??= FindFirstObjectByType<Client>();
        _client?.AddPacketHandler(this);
        if (_client != null)
            _client.SessionAccepted += OnSessionAccepted;
    }

    private void OnDestroy()
    {
        if (_client != null)
            _client.SessionAccepted -= OnSessionAccepted;
    }

    private void Update()
    {
        if (_client != null && !_client.IsConnected && (_authorized || _pendingOperations.Count > 0)) ResetSession();
        _expiredRequests.Clear();
        foreach (var item in _pendingOperations)
            if (Time.unscaledTime >= item.Value.Deadline) _expiredRequests.Add(item.Key);
        foreach (string requestId in _expiredRequests)
            OnAdminResult(new AdminResultPacket { RequestId = requestId, Succeeded = false, ErrorCode = "Timeout", Message = "応答を確認できません。状態を更新してから再操作してください。" });
        if (!_authorized || Time.unscaledTime < _nextObservationSendTime)
            return;
        Camera camera = Camera.main ?? FindFirstObjectByType<Camera>();
        AdminFreeCamera free = camera != null ? camera.GetComponent<AdminFreeCamera>() : null;
        if (free == null || !free.IsActive)
            return;
        _lastObservationCenter = camera.transform.position;
        _nextObservationSendTime = Time.unscaledTime + 0.75f;
        var observe = new AdminObserveRequest { ObservationId = "free-camera", CenterX = _lastObservationCenter.x, CenterY = _lastObservationCenter.y, CenterZ = _lastObservationCenter.z, Radius = 80f };
        Send(AdminOperation.Observe, JsonUtility.ToJson(observe), expectedRevision: -1);
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<AdminResultPacket>(OnAdminResult);
    }

    private void OnSessionAccepted(SessionAcceptedPacket _)
    {
        ResetSession();
        RequestCapabilities();
    }

    private void ResetSession()
    {
        _capabilitiesRequested = false;
        _authorized = false;
        _pendingOperations.Clear();
        _revisions.Clear();
        _zones = Array.Empty<AdminZoneDto>();
        SelectedZoneName = SelectedZoneInstanceId = SelectedBootLifecycleId = string.Empty;
        AuthorizationChanged?.Invoke(false);
    }

    public bool RequestCapabilities()
    {
        if (_capabilitiesRequested || _client == null)
            return false;
        _capabilitiesRequested = Send(AdminOperation.GetCapabilities, "{}", expectedRevision: -1);
        return _capabilitiesRequested;
    }

    public bool Send(AdminOperation operation, string payloadJson, long? expectedRevision = null,
        string targetZoneName = "", string targetZoneInstanceId = "", string targetZoneBootLifecycleId = "")
    {
        if (_client == null || string.IsNullOrWhiteSpace(payloadJson) || !AdminContractValidation.IsPayloadJson(payloadJson))
            return false;

        bool zoneOperation = IsZoneOperation(operation);
        string zoneName = zoneOperation ? (string.IsNullOrEmpty(targetZoneName) ? SelectedZoneName : targetZoneName) : string.Empty;
        string instanceId = zoneOperation ? (string.IsNullOrEmpty(targetZoneInstanceId) ? SelectedZoneInstanceId : targetZoneInstanceId) : string.Empty;
        string bootId = zoneOperation ? (string.IsNullOrEmpty(targetZoneBootLifecycleId) ? SelectedBootLifecycleId : targetZoneBootLifecycleId) : string.Empty;
        // 観測はUIの選択先ではなく、Gatewayに現在の所属ゾーンを解決させる。
        if (operation == AdminOperation.Observe) zoneName = instanceId = bootId = string.Empty;
        string target = TargetKey(zoneName, instanceId, bootId);
        long revision = expectedRevision ?? (_revisions.TryGetValue(target, out long known) ? known : -1);
        if (IsMutation(operation))
        {
            if (revision < 0) return false;
            foreach (PendingOperation pending in _pendingOperations.Values)
                if (pending.Target == target && IsMutation(pending.Operation)) return false;
        }

        string requestId = Guid.NewGuid().ToString("D");
        var request = new AdminRequestPacket
        {
            RequestId = requestId,
            // Gateway が認証済み userId で置換する。クライアント値は権限根拠にしない。
            AdminUserId = _client.AuthenticatedUserId,
            Operation = operation,
            TargetZoneName = zoneName,
            TargetZoneInstanceId = instanceId,
            TargetZoneBootLifecycleId = bootId,
            ExpectedRevision = revision,
            PayloadJson = payloadJson,
        };
        if (!_client.TrySendAdminRequest(request))
            return false;
        _pendingOperations[requestId] = new PendingOperation { Operation = operation, Target = target, Deadline = Time.unscaledTime + 35f };
        return true;
    }

    /// <summary>Gateway のゾーン一覧から UI が選んだ実行対象を保持します。</summary>
    public void SetSelectedZone(string zoneName, string instanceId, string bootLifecycleId)
    {
        SelectedZoneName = zoneName ?? string.Empty;
        SelectedZoneInstanceId = instanceId ?? string.Empty;
        SelectedBootLifecycleId = bootLifecycleId ?? string.Empty;
    }

    private void OnAdminResult(AdminResultPacket packet)
    {
        if (packet == null)
            return;

        if (!_pendingOperations.TryGetValue(packet.RequestId, out PendingOperation pending)) return;
        _pendingOperations.Remove(packet.RequestId);
        AdminOperation operation = pending.Operation;
        if (packet.Succeeded && packet.WorldRevision >= 0 && CarriesLiveWorldRevision(operation))
            _revisions[pending.Target] = Math.Max(_revisions.TryGetValue(pending.Target, out long previous) ? previous : -1, packet.WorldRevision);
        if (packet.Succeeded && operation == AdminOperation.ListZones)
        {
            _zones = JsonUtility.FromJson<AdminZoneListDto>(packet.PayloadJson)?.Zones ?? Array.Empty<AdminZoneDto>();
            ZonesUpdated?.Invoke(_zones);
        }

        // 最初に送る要求は GetCapabilities のみなので、その成功だけを UI 解放の根拠にする。
        if (packet.Succeeded && operation == AdminOperation.GetCapabilities && !_authorized)
        {
            _authorized = true;
            AuthorizationChanged?.Invoke(true);
        }
        else if (!packet.Succeeded && (packet.ErrorCode == "Forbidden" || packet.ErrorCode == "Unauthenticated"))
        {
            _authorized = false;
            AuthorizationChanged?.Invoke(false);
        }
        ResultReceived?.Invoke(packet);
        if (!IsZoneOperation(operation) || operation == AdminOperation.TransferPlayer || pending.Target == SelectedTarget)
            OperationCompleted?.Invoke(operation, packet);
    }

    public bool TryGetZoneById(int zoneId, out AdminZoneDto zone)
    {
        zone = Array.Find(_zones, candidate => candidate.ZoneId == zoneId);
        return zone != null;
    }

    private static bool IsMutation(AdminOperation operation) => operation is AdminOperation.LoadWorld or AdminOperation.SaveWorld or
        AdminOperation.UpdateWorldObject or AdminOperation.DeleteWorldObject or AdminOperation.UpdateEnemyTuning or AdminOperation.SpawnNpc;

    private static bool IsZoneOperation(AdminOperation operation) => operation is AdminOperation.GetSnapshot or AdminOperation.GetCatalog or
        AdminOperation.Observe or AdminOperation.TransferPlayer || IsMutation(operation);

    private static bool CarriesLiveWorldRevision(AdminOperation operation)
        => operation is AdminOperation.GetSnapshot or AdminOperation.LoadWorld or AdminOperation.UpdateWorldObject or
            AdminOperation.DeleteWorldObject or AdminOperation.UpdateEnemyTuning or AdminOperation.SpawnNpc;
}
