using System.Text.Json;
using System.Diagnostics;
using LiteNetLib;
using Seamless.Admin;
using GatewayServer.ZoneManager.V1;

namespace GatewayServer
{
    /// <summary>認証済み Control channel 上の管理操作。client が送る admin identity は一切信用しません。</summary>
    internal partial class GateWayServer
    {
        private static AdminAuthorization? _adminAuthorization;
        private static AdminWorldStore? _adminWorldStore;
        private static AdminBuildJobStore? _adminBuildJobs;
        private static readonly Dictionary<string, PendingAdminCommand> PendingAdminCommands = new(StringComparer.Ordinal);
        private static readonly JsonSerializerOptions AdminJson = new()
        {
            IncludeFields = true,
            PropertyNamingPolicy = null,
            PropertyNameCaseInsensitive = false,
        };
        private static readonly TimeSpan AdminCommandTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan AdminTopologyRefreshInterval = TimeSpan.FromSeconds(2);
        private static readonly Dictionary<string, AdminTopologyEntry> AdminTopologyByManagerId = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, PendingAdminTopologyTransfer> PendingAdminTopologyTransfers = new(StringComparer.Ordinal);
        private static Task<RuntimeZoneTopologyReply>? _adminTopologyTask;
        private static DateTime _nextAdminTopologyRefreshUtc = DateTime.MinValue;

        private sealed record AdminTopologyEntry(string ZoneManagerId, int RuntimeZoneId, long Generation, string ZoneName, string Ip, int Port, DateTime ExpiresUtc);
        private sealed class PendingAdminTopologyTransfer
        {
            internal required GatewaySession TargetSession;
            internal required GatewaySession AdminSession;
            internal required NetPeer AdminPeer;
            internal required string RequestId;
            internal required AdminTopologyEntry Expected;
            internal required DateTime DeadlineUtc;
            // 接続待ちでも管理者が指定した出現位置を失わないよう保持する。
            internal required float SpawnX;
            internal required float SpawnY;
            internal required float SpawnZ;
            internal required float VelocityX;
            internal required float VelocityY;
            internal required float VelocityZ;
        }

        private sealed class PendingAdminCommand
        {
            internal required GatewaySession Session;
            internal required NetPeer ClientPeer;
            internal required ZoneConnection Zone;
            internal required AdminRequestPacket Request;
            internal required string Nonce;
            internal required DateTime DeadlineUtc;
            internal required long OwnershipFence;
            internal required long SessionGeneration;
        }

        private static void InitializeAdminRuntime()
        {
            _adminAuthorization = AdminAuthorization.FromEnvironment();
            _adminWorldStore = AdminWorldStore.FromEnvironment();
            _adminBuildJobs = AdminBuildJobStore.FromEnvironment();
        }

        private static void OnAdminRequest(AdminRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session)) return;
            if (!AdminContractValidation.IsRequestId(packet.RequestId) || !AdminContractValidation.IsPayloadJson(packet.PayloadJson) ||
                !Enum.IsDefined(typeof(AdminOperation), packet.Operation))
            {
                SendAdminResult(peer, string.Empty, false, "InvalidRequest", "The admin request is malformed.");
                return;
            }
            if (_adminAuthorization is null || !_adminAuthorization.IsAllowed(session))
            {
                SendAdminResult(peer, packet.RequestId, false, "Unauthorized", "This authenticated session is not an administrator.");
                return;
            }
            // 管理者 ID は presentation/wire compatibility 用だけに残す。権限と Zone command は session から再構成する。
            packet.AdminUserId = session.UserId;
            switch (packet.Operation)
            {
                case AdminOperation.ListZones:
                    SendAdminResult(peer, packet.RequestId, true, payloadJson: JsonSerializer.Serialize(new AdminZoneListDto { Zones = ListAdminZones() }, AdminJson));
                    return;
                case AdminOperation.GetCapabilities:
                    SendAdminResult(peer, packet.RequestId, true, message: "Capabilities", payloadJson: JsonSerializer.Serialize(new AdminCapabilitiesDto
                    {
                        Operations = Enum.GetNames<AdminOperation>(),
                        RequiresExpectedRevision = Enum.GetNames<AdminOperation>().Where(name => name is "SpawnNpc" or "UpdateWorldObject" or "DeleteWorldObject" or "UpdateEnemyTuning" or "SaveWorld" or "LoadWorld").ToArray(),
                    }, AdminJson));
                    return;
                case AdminOperation.ListWorlds:
                    SendAdminResult(peer, packet.RequestId, true, payloadJson: JsonSerializer.Serialize(_adminWorldStore!.ListMetadata(), AdminJson));
                    return;
                case AdminOperation.GetWorldMetadata:
                    HandleWorldMetadata(packet, peer);
                    return;
                case AdminOperation.BuildWorld:
                    HandleBuildWorld(packet, peer);
                    return;
                case AdminOperation.BuildStatus:
                    HandleBuildStatus(packet, peer);
                    return;
                case AdminOperation.TransferPlayer:
                    HandleAdminTransfer(packet, peer, session);
                    return;
                case AdminOperation.LoadWorld:
                    HandleLoadWorld(packet, peer, session);
                    return;
            }

            if (RequiresExpectedRevision(packet.Operation) && packet.ExpectedRevision < 0)
            {
                SendAdminResult(peer, packet.RequestId, false, "ExpectedRevisionRequired", "This operation requires a live world revision.");
                return;
            }
            ForwardAdminCommand(packet, peer, session);
        }

        private static void HandleWorldMetadata(AdminRequestPacket packet, NetPeer peer)
        {
            string errorCode = string.Empty;
            if (!TryDeserialize(packet.PayloadJson, out AdminWorldMetadataRequest? request) || request is null ||
                !_adminWorldStore!.TryGetMetadata(request.WorldId, out AdminWorldMetadataDto metadata, out errorCode))
            {
                SendAdminResult(peer, packet.RequestId, false, string.IsNullOrEmpty(errorCode) ? "InvalidRequest" : errorCode, "The world metadata request was rejected.");
                return;
            }
            SendAdminResult(peer, packet.RequestId, true, worldId: metadata.WorldId, worldRevision: metadata.Revision, payloadJson: JsonSerializer.Serialize(metadata, AdminJson));
        }

        private static void HandleBuildWorld(AdminRequestPacket packet, NetPeer peer)
        {
            if (_adminBuildJobs is null) { SendAdminResult(peer, packet.RequestId, false, "BuildUnavailable", "SEAMLESS_ADMIN_BUILD_QUEUE is not configured."); return; }
            string errorCode = string.Empty;
            if (!TryDeserialize(packet.PayloadJson, out AdminBuildWorldRequest? request) || request is null ||
                !_adminWorldStore!.TryLoad(request.WorldId, request.SaveId, out AdminWorldDocumentDto document, out errorCode) ||
                !_adminBuildJobs!.TryEnqueue(document, request.Target, out AdminBuildJobDescriptorDto descriptor, out errorCode))
            {
                SendAdminResult(peer, packet.RequestId, false, string.IsNullOrEmpty(errorCode) ? "InvalidRequest" : errorCode, "The build request was rejected.");
                return;
            }
            var summary = new AdminBuildJobSummaryDto
            {
                JobId = descriptor.JobId, WorldId = descriptor.WorldId, Revision = descriptor.Revision,
                Target = descriptor.Target, CreatedAtUnixMilliseconds = descriptor.CreatedAtUnixMilliseconds,
            };
            SendAdminResult(peer, packet.RequestId, true, worldId: document.WorldId, worldRevision: document.Revision, payloadJson: JsonSerializer.Serialize(summary, AdminJson));
        }

        private static void HandleBuildStatus(AdminRequestPacket packet, NetPeer peer)
        {
            if (_adminBuildJobs is null) { SendAdminResult(peer, packet.RequestId, false, "BuildUnavailable", "SEAMLESS_ADMIN_BUILD_QUEUE is not configured."); return; }
            string errorCode = string.Empty;
            if (!TryDeserialize(packet.PayloadJson, out AdminBuildStatusRequest? request) || request is null ||
                !_adminBuildJobs!.TryGetStatus(request.JobId, out AdminBuildJobStatusDto status, out errorCode))
            {
                SendAdminResult(peer, packet.RequestId, false, string.IsNullOrEmpty(errorCode) ? "InvalidRequest" : errorCode, "The build status request was rejected.");
                return;
            }
            SendAdminResult(peer, packet.RequestId, true, worldId: status.WorldId, worldRevision: status.Revision, payloadJson: JsonSerializer.Serialize(status, AdminJson));
        }

        private static void HandleAdminTransfer(AdminRequestPacket packet, NetPeer peer, GatewaySession adminSession)
        {
            if (!TryDeserialize(packet.PayloadJson, out AdminTransferPlayerRequest? request) || request is null)
            {
                SendAdminResult(peer, packet.RequestId, false, "InvalidRequest", "The transfer request is malformed.");
                return;
            }
            GatewaySession targetSession;
            if (string.IsNullOrWhiteSpace(request.PlayerUserId)) targetSession = adminSession;
            else if (!TryFindSessionByUserId(request.PlayerUserId, out targetSession))
            {
                SendAdminResult(peer, packet.RequestId, false, "NotFound", "The target player is not connected to this gateway.");
                return;
            }
            if (!TryResolveTargetZone(packet, adminSession, out ZoneConnection destination, out string errorCode))
            {
                if (TryBeginTopologyTransfer(packet, request, peer, adminSession, targetSession, out string topologyError)) return;
                SendAdminResult(peer, packet.RequestId, false, topologyError == "NotFound" ? errorCode : topologyError, "The target zone is not authoritative.");
                return;
            }
            if (targetSession.ZonePeer is null || !ZonesByPeer.TryGetValue(targetSession.ZonePeer, out ZoneConnection? source) || !IsCurrentZoneRegistration(source))
            {
                SendAdminResult(peer, packet.RequestId, false, "NoAuthoritativeSource", "The target player has no authoritative source zone.");
                return;
            }
            if (ReferenceEquals(source, destination)) { SendAdminResult(peer, packet.RequestId, false, "SameInstance", "The target player is already in that zone instance."); return; }
            if (targetSession.IsTransferPending) { SendAdminResult(peer, packet.RequestId, false, "TransferPending", "The target player already has a transfer in progress."); return; }

            targetSession.IsTransferPending = true;
            targetSession.TransferStartTimeTicks = Stopwatch.GetTimestamp();
            CompleteHandoff(CapturePendingJoinFence(new PendingJoin(targetSession, false, request.SpawnX, request.SpawnY, request.SpawnZ,
                request.VelocityX, request.VelocityY, request.VelocityZ)), destination);
            SendAdminResult(peer, packet.RequestId, true, message: "TransferStarted");
        }

        private static void HandleLoadWorld(AdminRequestPacket packet, NetPeer peer, GatewaySession session)
        {
            if (packet.ExpectedRevision < 0) { SendAdminResult(peer, packet.RequestId, false, "ExpectedRevisionRequired", "Load requires a live world revision."); return; }
            string errorCode = string.Empty;
            if (!TryDeserialize(packet.PayloadJson, out AdminWorldLoadRequest? load) || load is null ||
                !_adminWorldStore!.TryLoad(load.WorldId, load.SaveId, out AdminWorldDocumentDto document, out errorCode))
            {
                SendAdminResult(peer, packet.RequestId, false, string.IsNullOrEmpty(errorCode) ? "InvalidRequest" : errorCode, "The requested saved world was not found.");
                return;
            }
            string serializedDocument = JsonSerializer.Serialize(document, AdminJson);
            if (!AdminContractValidation.IsPayloadJson(serializedDocument))
            {
                SendAdminResult(peer, packet.RequestId, false, "WorldLimit", "The selected saved world exceeds the one-packet load limit.");
                return;
            }
            packet.PayloadJson = serializedDocument;
            ForwardAdminCommand(packet, peer, session);
        }

        private static void ForwardAdminCommand(AdminRequestPacket packet, NetPeer peer, GatewaySession session)
        {
            if (!TryResolveTargetZone(packet, session, out ZoneConnection zone, out string errorCode))
            {
                SendAdminResult(peer, packet.RequestId, false, errorCode, "The target zone is not authoritative.");
                return;
            }
            if (PendingAdminCommands.Values.Any(pending => ReferenceEquals(pending.Session, session) && pending.Request.RequestId == packet.RequestId))
            {
                SendAdminResult(peer, packet.RequestId, false, "RequestInProgress", "That request id is already in progress for this session.");
                return;
            }
            string nonce = Guid.NewGuid().ToString("N");
            PendingAdminCommands[nonce] = new PendingAdminCommand
            {
                Session = session, ClientPeer = peer, Zone = zone, Request = Copy(packet), Nonce = nonce,
                DeadlineUtc = DateTime.UtcNow + AdminCommandTimeout, OwnershipFence = session.OwnershipFencingToken, SessionGeneration = session.RemoteAttemptGeneration,
            };
            if (!SendControl(zone.Peer, new ZoneAdminCommandPacket
            {
                RequestId = packet.RequestId, AdminUserId = session.UserId, Operation = packet.Operation, TargetZoneName = zone.ZoneName,
                TargetZoneInstanceId = zone.ZoneManagerId, TargetZoneBootLifecycleId = zone.BootLifecycleId,
                ExpectedRevision = packet.ExpectedRevision, PayloadJson = packet.PayloadJson, CommandNonce = nonce,
            }))
            {
                PendingAdminCommands.Remove(nonce);
                SendAdminResult(peer, packet.RequestId, false, "ZoneUnavailable", "The target zone could not receive the command.");
            }
        }

        private static void OnZoneAdminResult(ZoneAdminResultPacket packet, NetPeer peer)
        {
            if (!PendingAdminCommands.TryGetValue(packet.CommandNonce, out PendingAdminCommand? pending) || packet.RequestId != pending.Request.RequestId ||
                !ReferenceEquals(peer, pending.Zone.Peer) || !IsCurrentZoneRegistration(pending.Zone) ||
                !IsCurrentAdminSession(pending)) return;
            if (!PendingAdminCommands.Remove(packet.CommandNonce)) return;

            if (pending.Request.Operation == AdminOperation.SaveWorld && packet.Succeeded)
            {
                string storeError = string.Empty;
                if (!TryDeserialize(packet.PayloadJson, out AdminWorldDocumentDto? document) || document is null ||
                    !TryDeserialize(pending.Request.PayloadJson, out AdminWorldSaveRequest? save) || save is null || document.WorldId != save.WorldId ||
                    packet.WorldId != document.WorldId ||
                    document.SourceRevision != packet.WorldRevision || !_adminWorldStore!.TrySave(packet.RequestId, pending.Zone.ZoneName, document, out AdminWorldDocumentDto saved, out storeError))
                {
                    SendAdminResult(pending.ClientPeer, packet.RequestId, false, string.IsNullOrEmpty(storeError) ? "InvalidWorld" : storeError, "The authoritative snapshot was not saved.");
                    return;
                }
                SendAdminResult(pending.ClientPeer, packet.RequestId, true, worldId: saved.WorldId, worldRevision: packet.WorldRevision, payloadJson: JsonSerializer.Serialize(saved, AdminJson));
                return;
            }
            if (pending.Request.Operation == AdminOperation.LoadWorld && packet.Succeeded && packet.WorldRevision <= pending.Request.ExpectedRevision)
            {
                SendAdminResult(pending.ClientPeer, packet.RequestId, false, "StaleLoadRevision", "The zone did not advance its live revision.");
                return;
            }
            SendAdminResult(pending.ClientPeer, packet.RequestId, packet.Succeeded, packet.ErrorCode, packet.Message, packet.WorldId, packet.WorldRevision, packet.PayloadJson);
        }

        private static void SweepAdminCommandTimeouts()
        {
            DateTime now = DateTime.UtcNow;
            foreach ((string nonce, PendingAdminCommand pending) in PendingAdminCommands.Where(item => item.Value.DeadlineUtc <= now).ToArray())
            {
                PendingAdminCommands.Remove(nonce);
                if (IsCurrentAdminSession(pending)) SendAdminResult(pending.ClientPeer, pending.Request.RequestId, false, "ZoneTimeout", "The zone did not complete the admin command in time.");
            }
            foreach ((string sessionId, PendingAdminTopologyTransfer pending) in PendingAdminTopologyTransfers.Where(item => item.Value.DeadlineUtc <= now).ToArray())
            {
                PendingAdminTopologyTransfers.Remove(sessionId);
                if (IsCurrentAdminTopologyTransfer(pending))
                {
                    pending.TargetSession.IsTransferPending = false;
                    SendAdminResult(pending.AdminPeer, pending.RequestId, false, "ZoneTimeout", "The selected zone did not register in time.");
                }
            }
        }

        private static void RefreshAdminRuntimeTopology()
        {
            DateTime now = DateTime.UtcNow;
            if (_adminTopologyTask is not null)
            {
                if (!_adminTopologyTask.IsCompleted) return;
                try
                {
                    RuntimeZoneTopologyReply reply = _adminTopologyTask.GetAwaiter().GetResult();
                    AdminTopologyByManagerId.Clear();
                    foreach (RuntimeZoneTopologyEntry entry in reply.Zones)
                    {
                        if (!AdminContractValidation.IsIdentifier(entry.ManagerZoneId) || !AdminContractValidation.IsIdentifier(entry.ZoneName) || entry.RuntimeZoneId <= 0 || entry.Generation <= 0 ||
                            string.IsNullOrWhiteSpace(entry.Ip) || entry.Port is < 1 or > 65535 || entry.ExpiresUnixTimeMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) continue;
                        AdminTopologyByManagerId[entry.ManagerZoneId] = new AdminTopologyEntry(entry.ManagerZoneId, entry.RuntimeZoneId, entry.Generation,
                            entry.ZoneName, entry.Ip, entry.Port, DateTimeOffset.FromUnixTimeMilliseconds(entry.ExpiresUnixTimeMs).UtcDateTime);
                    }
                    _nextAdminTopologyRefreshUtc = now + AdminTopologyRefreshInterval;
                }
                catch { _nextAdminTopologyRefreshUtc = now + TimeSpan.FromMilliseconds(500); }
                finally { _adminTopologyTask = null; }
            }
            if (_adminTopologyTask is null && now >= _nextAdminTopologyRefreshUtc)
            {
                try { _adminTopologyTask = _zoneManagerClient.GetRuntimeZoneTopologyAsync(new RuntimeZoneTopologyRequest(), now.AddSeconds(2)); }
                catch { _nextAdminTopologyRefreshUtc = now + TimeSpan.FromMilliseconds(500); }
            }
        }

        private static bool TryBeginTopologyTransfer(AdminRequestPacket packet, AdminTransferPlayerRequest request, NetPeer adminPeer, GatewaySession adminSession, GatewaySession targetSession, out string errorCode)
        {
            errorCode = "NotFound";
            if (!AdminContractValidation.IsIdentifier(packet.TargetZoneInstanceId) || !AdminTopologyByManagerId.TryGetValue(packet.TargetZoneInstanceId, out AdminTopologyEntry? topology) ||
                topology.ExpiresUtc <= DateTime.UtcNow || packet.TargetZoneName != topology.ZoneName || !string.IsNullOrEmpty(packet.TargetZoneBootLifecycleId) ||
                targetSession.ZonePeer is null || targetSession.IsTransferPending || PendingAdminTopologyTransfers.ContainsKey(targetSession.SessionId)) return false;
            if (!EnsureZoneConnection(topology.Ip, topology.Port, CapturePendingJoinFence(new PendingJoin(targetSession, false, request.SpawnX, request.SpawnY, request.SpawnZ,
                request.VelocityX, request.VelocityY, request.VelocityZ))))
            {
                errorCode = "ZoneUnavailable";
                return false;
            }
            targetSession.IsTransferPending = true;
            targetSession.TransferStartTimeTicks = Stopwatch.GetTimestamp();
            PendingAdminTopologyTransfers[targetSession.SessionId] = new PendingAdminTopologyTransfer
            {
                TargetSession = targetSession, AdminSession = adminSession, AdminPeer = adminPeer, RequestId = packet.RequestId, Expected = topology, DeadlineUtc = DateTime.UtcNow + AdminCommandTimeout,
                SpawnX = request.SpawnX, SpawnY = request.SpawnY, SpawnZ = request.SpawnZ,
                VelocityX = request.VelocityX, VelocityY = request.VelocityY, VelocityZ = request.VelocityZ,
            };
            return true;
        }

        private static bool TryAcceptPendingAdminTopologyTransfer(PendingJoin pending, ZoneConnection registered)
        {
            if (!PendingAdminTopologyTransfers.TryGetValue(pending.Session.SessionId, out PendingAdminTopologyTransfer? transfer)) return true;
            if (IsCurrentAdminTopologyTransfer(transfer) && registered.ZoneManagerId == transfer.Expected.ZoneManagerId && registered.ZoneName == transfer.Expected.ZoneName &&
                registered.ZoneGeneration == transfer.Expected.Generation)
                return true;
            PendingAdminTopologyTransfers.Remove(pending.Session.SessionId);
            transfer.TargetSession.IsTransferPending = false;
            if (IsCurrentAdminTopologyTransfer(transfer)) SendAdminResult(transfer.AdminPeer, transfer.RequestId, false, "StaleTarget", "The registering zone did not match the selected topology.");
            return false;
        }

        /// <summary>接続待ち転送を確定し、完了した時点だけ管理者へ terminal result を返します。</summary>
        private static void CompletePendingAdminTopologyTransfer(PendingJoin pending, bool succeeded, string errorCode = "", string message = "")
        {
            if (!PendingAdminTopologyTransfers.Remove(pending.Session.SessionId, out PendingAdminTopologyTransfer? transfer)) return;
            if (!IsCurrentAdminTopologyTransfer(transfer)) return;
            if (!succeeded) transfer.TargetSession.IsTransferPending = false;
            SendAdminResult(transfer.AdminPeer, transfer.RequestId, succeeded, errorCode, message);
        }

        private static bool IsCurrentAdminTopologyTransfer(PendingAdminTopologyTransfer pending) =>
            SessionsByClient.TryGetValue(pending.TargetSession.ClientPeer, out GatewaySession? session) && ReferenceEquals(session, pending.TargetSession) &&
            SessionsByClient.TryGetValue(pending.AdminPeer, out GatewaySession? admin) && ReferenceEquals(admin, pending.AdminSession);

        private static void OnAdminObjectState(AdminObjectStatePacket packet, NetPeer peer)
        {
            if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? source) || !IsCurrentZoneRegistration(source) ||
                packet.EntityId <= 0 || !AdminContractValidation.IsIdentifier(packet.ObjectId) || !AdminContractValidation.IsCatalogKey(packet.PrefabId) ||
                packet.WorldRevision < 0) return;
            byte[] payload = SerializeControlPacket(packet);
            foreach (GatewaySession recipient in SessionsByClient.Values)
                if (ReferenceEquals(recipient.ZonePeer, peer)) SendZoneFramePayload(recipient, payload);
        }

        private static bool IsCurrentAdminSession(PendingAdminCommand pending) =>
            SessionsByClient.TryGetValue(pending.ClientPeer, out GatewaySession? current) && ReferenceEquals(current, pending.Session) &&
            pending.Session.OwnershipFencingToken == pending.OwnershipFence && pending.Session.RemoteAttemptGeneration == pending.SessionGeneration;

        private static bool TryResolveTargetZone(AdminRequestPacket packet, GatewaySession adminSession, out ZoneConnection zone, out string errorCode)
        {
            zone = null!;
            errorCode = "NotFound";
            if (string.IsNullOrEmpty(packet.TargetZoneName) && string.IsNullOrEmpty(packet.TargetZoneInstanceId) && string.IsNullOrEmpty(packet.TargetZoneBootLifecycleId))
            {
                if (adminSession.ZonePeer is null || !ZonesByPeer.TryGetValue(adminSession.ZonePeer, out zone) || !IsCurrentZoneRegistration(zone)) return false;
                return true;
            }
            if (!AdminContractValidation.IsIdentifier(packet.TargetZoneInstanceId) || !AdminContractValidation.IsIdentifier(packet.TargetZoneBootLifecycleId) ||
                !ZonesByManagerId.TryGetValue(packet.TargetZoneInstanceId, out zone) || !IsCurrentZoneRegistration(zone)) return false;
            if (zone.ZoneName != packet.TargetZoneName || zone.BootLifecycleId != packet.TargetZoneBootLifecycleId) { errorCode = "StaleTarget"; return false; }
            return true;
        }

        private static bool RequiresExpectedRevision(AdminOperation operation) => operation is AdminOperation.SpawnNpc or AdminOperation.UpdateWorldObject or
            AdminOperation.DeleteWorldObject or AdminOperation.UpdateEnemyTuning or AdminOperation.SaveWorld;

        private static bool TryDeserialize<T>(string json, out T? value) where T : class
        {
            value = null;
            try { value = JsonSerializer.Deserialize<T>(json, AdminJson); return value is not null; }
            catch (JsonException) { return false; }
        }

        private static AdminRequestPacket Copy(AdminRequestPacket source) => new()
        {
            RequestId = source.RequestId, AdminUserId = source.AdminUserId, Operation = source.Operation, TargetZoneName = source.TargetZoneName,
            TargetZoneInstanceId = source.TargetZoneInstanceId, TargetZoneBootLifecycleId = source.TargetZoneBootLifecycleId,
            ExpectedRevision = source.ExpectedRevision, PayloadJson = source.PayloadJson,
        };

        private static void SendAdminResult(NetPeer peer, string requestId, bool succeeded, string errorCode = "", string message = "", string worldId = "", long worldRevision = -1, string payloadJson = "") =>
            SendControl(peer, new AdminResultPacket { RequestId = requestId ?? string.Empty, Succeeded = succeeded, ErrorCode = errorCode, Message = message, WorldId = worldId, WorldRevision = worldRevision, PayloadJson = payloadJson });

        private static AdminZoneDto[] ListAdminZones()
        {
            var zones = new Dictionary<string, AdminZoneDto>(StringComparer.Ordinal);
            foreach (ZoneConnection zone in ZonesByManagerId.Values.Where(IsCurrentZoneRegistration).Distinct())
                zones[zone.ZoneManagerId] = new AdminZoneDto { ZoneName = zone.ZoneName, ZoneInstanceId = zone.ZoneManagerId, BootLifecycleId = zone.BootLifecycleId, ZoneGeneration = zone.ZoneGeneration, ZoneId = zone.ZoneId };
            foreach (AdminTopologyEntry topology in AdminTopologyByManagerId.Values)
                if (topology.ExpiresUtc > DateTime.UtcNow && !zones.ContainsKey(topology.ZoneManagerId))
                    zones[topology.ZoneManagerId] = new AdminZoneDto { ZoneName = topology.ZoneName, ZoneInstanceId = topology.ZoneManagerId, ZoneGeneration = topology.Generation, ZoneId = topology.RuntimeZoneId };
            return zones.Values.OrderBy(zone => zone.ZoneInstanceId, StringComparer.Ordinal).ToArray();
        }
    }
}
