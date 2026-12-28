using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Zone;
using Seamless.Progression;

namespace GatewayServer
{
    /// <summary>
    /// Adventure (15 分の冒険) の Gateway 側操作。permit の発行・照合、固定地点操作の Zone 検証往復、
    /// 装備操作の一回限り確定を扱う。永続 ledger への確定は artifact hook
    /// (<see cref="CommitAdventureOperation"/> / <see cref="GetNextAdventurePermitEpoch"/>) 経由で行い、
    /// LegacyProof はローカル coordinator、remote 成果物は Progress サービスへ委ねる。
    /// </summary>
    internal partial class GateWayServer
    {
        private static readonly bool Vs00DevelopmentCommandsEnabled =
            string.Equals(Environment.GetEnvironmentVariable("GATEWAY_VS00_ENABLE_TEST_COMMANDS"), "true", StringComparison.OrdinalIgnoreCase);
        private static readonly AdventureOperationPermitAuthority AdventurePermits = new();
        // permit expiry recovery だけが使う送信 batch。全 packet の enqueue 成否を一つの fail-closed 判定へ集約する。
        private static bool _adventureRecoverySendBatchSucceeded;
        /// <summary>現在の Zone peer が権威を持つ player entity と session の照合表。</summary>
        private static readonly Dictionary<(NetPeer Peer, int EntityId), string> PlayerSessionsByZoneEntity = new();
        private const long AdventureGatherCooldownMilliseconds = 2_000;

        /// <summary>
        /// ゾーンから届いた撃破報告を、そのセッションのユーザーのクエスト進行へ反映します。
        /// 登録済みゾーン以外からの報告は、進行の偽装を防ぐため無視します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        /// <summary>
        /// ゾーンから届いた撃破報告を、そのセッションのユーザーのクエスト進行へ反映します。
        /// 登録済みゾーン以外からの報告は、進行の偽装を防ぐため無視します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        /// <summary>Zone が実際にスポーンした player entity を、現在の session/user に安全に結びます。</summary>
        private static void OnPlayerEntityBinding(PlayerEntityBindingPacket packet, NetPeer peer)
        {
            if (packet.EntityId < 0 || !ZonesByPeer.ContainsKey(peer) ||
                !Sessions.TryGetSession(packet.SessionId, out GatewaySession? session) || session is null)
            {
                return;
            }

            if (
                (session.ZonePeer != peer && session.PendingTransferZonePeer != peer && session.PrewarmZonePeer != peer) ||
                !string.Equals(session.UserId, packet.UserId, StringComparison.Ordinal))
            {
                return;
            }

            PlayerSessionsByZoneEntity[(peer, packet.EntityId)] = session.SessionId;
        }

        /// <summary>
        /// Adventure Zone の装備は固定 Node を要求しない一方、採取・合成と同じ permit/sequence
        /// 台帳で一度だけ確定する。旧 packet（permit 等が空）はここで拒否され、通常 Zone の
        /// 既存装備フローには影響しない。
        /// </summary>
        private static void HandleAdventureEquip(GatewaySession session, EquipmentEquipRequestPacket packet)
        {
            AdventureInteractionRequestPacket request = ToAdventureOperationRequest(packet);
                        if (!TryValidateAdventureOperation(session, request, out IssuedAdventureOperationPermit? permit))
                return;

            if (IsRemoteProgressMode)
            {
                ExecuteRemoteAdventureEquipment(session, request, new NormalProgressCommand { Operation = "Equip", SlotIndex = packet.SlotIndex },
                    packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision, "Equipped");
                return;
            }

            string fingerprint = $"equip:{packet.SlotIndex}:{request.InteractionExecutionId}";
            Persistence.AdventureOperationCommitResult commit = CommitAdventureOperation(
                session.UserId,
                new Persistence.AdventureOperationRequest(permit!.Epoch, request.OperationSequence, fingerprint),
                () => ExecuteAdventureEquip(session, packet.SlotIndex));
            CompleteAdventureEquipmentOperation(session, request, commit);
        }

        private static void HandleAdventureUnequip(GatewaySession session, EquipmentUnequipRequestPacket packet)
        {
            AdventureInteractionRequestPacket request = ToAdventureOperationRequest(packet);
                        if (!TryValidateAdventureOperation(session, request, out IssuedAdventureOperationPermit? permit))
                return;

            if (IsRemoteProgressMode)
            {
                ExecuteRemoteAdventureEquipment(session, request, new NormalProgressCommand { Operation = "Unequip", EquipmentSlot = packet.EquipSlot },
                    packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision, "Unequipped");
                return;
            }

            string fingerprint = $"unequip:{packet.EquipSlot}:{request.InteractionExecutionId}";
            Persistence.AdventureOperationCommitResult commit = CommitAdventureOperation(
                session.UserId,
                new Persistence.AdventureOperationRequest(permit!.Epoch, request.OperationSequence, fingerprint),
                () => ExecuteAdventureUnequip(session, packet.EquipSlot));
            CompleteAdventureEquipmentOperation(session, request, commit);
        }

        private static AdventureInteractionRequestPacket ToAdventureOperationRequest(EquipmentEquipRequestPacket packet)
            => new()
            {
                InteractionExecutionId = packet.InteractionExecutionId,
                AdventureOperationPermit = packet.AdventureOperationPermit,
                OperationSequence = packet.OperationSequence,
                SessionId = packet.SessionId,
                ZoneInstanceId = packet.ZoneInstanceId,
                TransferGeneration = packet.TransferGeneration,
            };

        private static AdventureInteractionRequestPacket ToAdventureOperationRequest(EquipmentUnequipRequestPacket packet)
            => new()
            {
                InteractionExecutionId = packet.InteractionExecutionId,
                AdventureOperationPermit = packet.AdventureOperationPermit,
                OperationSequence = packet.OperationSequence,
                SessionId = packet.SessionId,
                ZoneInstanceId = packet.ZoneInstanceId,
                TransferGeneration = packet.TransferGeneration,
            };

        private static bool TryValidateAdventureOperation(
            GatewaySession session,
            AdventureInteractionRequestPacket request,
            out IssuedAdventureOperationPermit? permit)
        {
            permit = null;
            DateTime now = DateTime.UtcNow;
            if (!AdventurePermitOwnershipLookup.TryLookup(
                    () => SessionOwners.Lookup(session.SessionId, Identity.Id, now), out SessionOwnershipLookup ownership))
            {
                SendAdventureOperationResult(session, request, false, "Rejected", "OwnershipUnavailable", false, true);
                return false;
            }

            AdventurePermitValidation validation = AdventurePermits.Validate(
                request, session, now, Identity.Id, ownership, out permit);
            if (validation != AdventurePermitValidation.Valid || permit == null)
            {
                SendAdventureOperationResult(session, request, false, "Rejected", validation.ToString(), false, true);
                return false;
            }

            if (session.IsTransferPending || !session.IsInitialZoneReady || session.ZonePeer == null ||
                request.TransferGeneration != session.CurrentTransferSequence ||
                !string.Equals(request.ZoneInstanceId, session.CurrentZoneManagerId, StringComparison.Ordinal))
            {
                SendAdventureOperationResult(session, request, false, "NotReady", "Current zone is not ready.", false, true);
                permit = null;
                return false;
            }

            return true;
        }

        private static Persistence.AdventureOperationTerminalResult ExecuteAdventureEquip(
            GatewaySession session,
            int slotIndex)
        {
            string equippedItemId = Inventories.GetSlotSnapshots(session.UserId)
                .FirstOrDefault(slot => slot.SlotIndex == slotIndex).ItemId;
            InventoryCommandResult result = Inventories.Equip(session.UserId, slotIndex);
            if (result != InventoryCommandResult.Changed)
                return new Persistence.AdventureOperationTerminalResult(false, result.ToString(), "Equip rejected.");

            // 成功した Inventory 変更だけがクエスト目的を進める。callback 全体は同じ snapshot に保存される。
            if (!string.IsNullOrEmpty(equippedItemId))
                QuestProgress.ApplyEquip(session.UserId, equippedItemId, succeeded: true);
            return new Persistence.AdventureOperationTerminalResult(true, "Equipped", "Equipment updated.");
        }

        private static Persistence.AdventureOperationTerminalResult ExecuteAdventureUnequip(
            GatewaySession session,
            int equipSlot)
        {
            InventoryCommandResult result = Inventories.Unequip(session.UserId, (EquipmentSlot)equipSlot);
            return result == InventoryCommandResult.Changed
                ? new Persistence.AdventureOperationTerminalResult(true, "Unequipped", "Equipment updated.")
                : new Persistence.AdventureOperationTerminalResult(false, result.ToString(), "Unequip rejected.");
        }

        private static void CompleteAdventureEquipmentOperation(
            GatewaySession session,
            AdventureInteractionRequestPacket request,
            Persistence.AdventureOperationCommitResult commit)
        {
            if (commit.Outcome is not (Persistence.AdventureOperationCommitOutcome.Committed or Persistence.AdventureOperationCommitOutcome.Replayed))
            {
                string failureReason = string.IsNullOrWhiteSpace(commit.FailureReason)
                    ? $"AdventureOperationDecision:{commit.Decision}"
                    : commit.FailureReason;
                SendAdventureOperationResult(session, request, false, "NotReady", failureReason, false, true);
                return;
            }

            Persistence.AdventureOperationTerminalResult terminal = commit.TerminalResult!;
            SendAdventureOperationResult(session, request, terminal.Succeeded, terminal.ResultCode, terminal.Message, true, false);
            if (!terminal.Succeeded)
                return;

            SendAllInventoryState(session);
            SendAllQuestStates(session);
            SyncPlayerCombatStatsToZone(session);
        }

        private static bool IsAdventureMode(GatewaySession session)
            => session != null && session.ZonePeer != null &&
               ZonesByPeer.TryGetValue(session.ZonePeer, out ZoneConnection? zone) && zone.IsAdventureMode;

        /// <summary>
        /// remote 成果物で AdventureTrail Zone に居る peer の session を返す。装備要求は通常の
        /// remote command queue ではなく permit 照合付きの adventure 経路で処理する必要がある。
        /// </summary>
        private static bool TryGetRemoteAdventureSession(NetPeer peer, out GatewaySession session)
        {
            session = null!;
            return IsRemoteProgressMode && SessionsByClient.TryGetValue(peer, out session!) && IsAdventureMode(session);
        }

        /// <summary>
        /// raw gameplay relay では送信者を Zone 側で識別できないため、VS-00 の危険な診断だけは
        /// Gateway の型付き control channel で受けます。client が指定した SessionId は捨て、
        /// 認証済み peer の現在 session と権威 Zone を使って新しい packet を組み立てます。
        /// </summary>
        private static void OnDevelopmentScenarioCommand(DevelopmentScenarioCommandRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session) ||
                !DevelopmentScenarioCommandGate.IsAllowed(
                    Vs00DevelopmentCommandsEnabled,
                    authenticatedClient: true,
                    hasCurrentZone: session.ZonePeer != null && !session.IsTransferPending,
                    packet.Command,
                    packet.EntityId))
                return;

            SendControl(session.ZonePeer!, new DevelopmentScenarioCommandPacket
            {
                SessionId = session.SessionId,
                EntityId = packet.EntityId,
                Command = packet.Command,
            });
        }

        /// <summary>
        /// VS-00 harness が認証済み Client 自身の Gateway 権威進行を読むための、明示有効時だけの read-only 応答です。
        /// </summary>
        private static void OnDevelopmentProgressProbe(DevelopmentProgressProbeRequestPacket packet, NetPeer peer)
        {
            if (!Vs00DevelopmentCommandsEnabled || !SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            if (IsRemoteProgressMode)
            {
                if (!DevelopmentProgressProbe.TryBuildRemote(session.RemoteProgressSnapshot, CurrentQuestCatalog, out DevelopmentProgressProbePacket remoteProbe))
                    return;

                SendControl(session.ClientPeer, remoteProbe);
                return;
            }

            if (!Inventories.IsEnabled || !QuestProgress.IsEnabled)
                return;
            SendControl(session.ClientPeer, DevelopmentProgressProbe.Build(Inventories, QuestProgress, session.UserId));
        }

        /// <summary>
        /// 固定地点操作の入口。Zone の Node/近接判定は後続コミットで接続するため、この段階では
        /// permit・owner・session・zone・転送世代・連番を照合し、業務結果は明示的 NotReady として
        /// 返す。未配線のため snapshot / watermark / terminal ledger は一切変更しない。
        /// </summary>
        private static void OnAdventureInteractionRequest(AdventureInteractionRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            DateTime now = DateTime.UtcNow;
            if (!AdventurePermitOwnershipLookup.TryLookup(
                    () => SessionOwners.Lookup(session.SessionId, Identity.Id, now), out SessionOwnershipLookup ownership))
            {
                Console.Error.WriteLine("[WARN] Adventure ownership lookup failed.");
                SendAdventureOperationResult(session, packet, false, "Rejected", "OwnershipUnavailable", false, true);
                return;
            }
            AdventurePermitValidation validation = AdventurePermits.Validate(packet, session, now, Identity.Id, ownership, out IssuedAdventureOperationPermit? permit);
            if (validation != AdventurePermitValidation.Valid || permit == null)
            {
                SendAdventureOperationResult(session, packet, false, "Rejected", validation.ToString(), false, true);
                return;
            }

            if (session.IsTransferPending || !session.IsInitialZoneReady || session.ZonePeer == null ||
                packet.TransferGeneration != session.CurrentTransferSequence ||
                !string.Equals(packet.ZoneInstanceId, session.CurrentZoneManagerId, StringComparison.Ordinal))
            {
                SendAdventureOperationResult(session, packet, false, "NotReady", "Current zone is not ready.", false, true);
                return;
            }
            // 固定 layout を持たない通常 Zone では、legacy/probe を終端消費せず従来どおり再試行可能にする。
            // AdventureTrail Zone だけが Node 権威検証を要求する。
            if (!IsAdventureMode(session))
            {
                SendAdventureOperationResult(session, packet, false, "NotReady", "Adventure interaction is unavailable in this zone.", false, true);
                return;
            }

            if (!TryStageRemoteAdventureInteraction(session, packet))
                return;

            if (!SendControl(session.ZonePeer, new AdventureZoneInteractionRequestPacket
            {
                NodeId = packet.NodeId,
                InteractionKind = packet.InteractionKind,
                InteractionExecutionId = packet.InteractionExecutionId,
                AdventureOperationPermit = packet.AdventureOperationPermit,
                OperationSequence = packet.OperationSequence,
                SessionId = session.SessionId,
                ZoneInstanceId = session.CurrentZoneManagerId,
                TransferGeneration = session.CurrentTransferSequence,
                UserId = session.UserId,
            }))
            {
                SendAdventureOperationResult(session, packet, false, "NotReady", "Current zone could not receive interaction.", false, true);
            }

        }

        private static void OnAdventureZoneInteractionResult(AdventureZoneInteractionResultPacket packet, NetPeer peer)
        {
            if (packet == null || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) ||
                !Sessions.TryGetSession(packet.SessionId, out GatewaySession? session) || session.ZonePeer != peer ||
                session.IsTransferPending || !string.Equals(packet.UserId, session.UserId, StringComparison.Ordinal) ||
                session.CurrentZoneId != zone.ZoneId ||
                !string.Equals(packet.ZoneInstanceId, session.CurrentZoneManagerId, StringComparison.Ordinal) ||
                packet.TransferGeneration != session.CurrentTransferSequence)
                return;

            var request = new AdventureInteractionRequestPacket
            {
                NodeId = packet.NodeId, InteractionKind = packet.InteractionKind,
                InteractionExecutionId = packet.InteractionExecutionId,
                AdventureOperationPermit = packet.AdventureOperationPermit,
                OperationSequence = packet.OperationSequence, SessionId = packet.SessionId,
                ZoneInstanceId = packet.ZoneInstanceId, TransferGeneration = packet.TransferGeneration,
            };
            DateTime now = DateTime.UtcNow;
            if (!AdventurePermitOwnershipLookup.TryLookup(() => SessionOwners.Lookup(session.SessionId, Identity.Id, now), out SessionOwnershipLookup ownership) ||
                AdventurePermits.Validate(request, session, now, Identity.Id, ownership, out IssuedAdventureOperationPermit? permit) != AdventurePermitValidation.Valid || permit == null)
            {
                SendAdventureOperationResult(session, request, false, "Rejected", "Permit no longer valid.", false, true);
                return;
            }
            if (IsRemoteProgressMode)
            {
                ExecuteRemoteVerifiedAdventureInteraction(session, request, packet);
                return;
            }
            if (!packet.Verified)
            {
                // Zone が明示的に拒否した要求は、同じ位置/transfer binding のまま成功へ変わらない。
                // 空の watermark だけを送るのではなく、拒否結果自体を terminal ledger に保存して
                // Client と Gateway の sequence を進め、次の正しい操作を可能にする。
                string rejectedFingerprint = $"{request.InteractionKind}:{request.NodeId}:{request.InteractionExecutionId}";
                Persistence.AdventureOperationCommitResult rejectedCommit = CommitAdventureOperation(
                    session.UserId,
                    new Persistence.AdventureOperationRequest(permit.Epoch, request.OperationSequence, rejectedFingerprint),
                    () => new Persistence.AdventureOperationTerminalResult(false, packet.ResultCode, "Zone verification failed."));
                if (rejectedCommit.Outcome is Persistence.AdventureOperationCommitOutcome.Committed or Persistence.AdventureOperationCommitOutcome.Replayed)
                {
                    Persistence.AdventureOperationTerminalResult terminal = rejectedCommit.TerminalResult!;
                    SendAdventureOperationResult(session, request, terminal.Succeeded, terminal.ResultCode, terminal.Message, true, false);
                }
                else
                {
                    SendAdventureOperationResult(session, request, false, "NotReady", rejectedCommit.FailureReason, false, true);
                }
                return;
            }

            string fingerprint = $"{request.InteractionKind}:{request.NodeId}:{request.InteractionExecutionId}";
            var commit = CommitAdventureOperation(session.UserId,
                new Persistence.AdventureOperationRequest(permit.Epoch, request.OperationSequence, fingerprint),
                context => ExecuteVerifiedAdventureInteraction(session, request, context));
            if (commit.Outcome is Persistence.AdventureOperationCommitOutcome.Committed or Persistence.AdventureOperationCommitOutcome.Replayed)
            {
                Persistence.AdventureOperationTerminalResult terminal = commit.TerminalResult!;
                SendAdventureOperationResult(session, request, terminal.Succeeded, terminal.ResultCode, terminal.Message, true, false);
                if (terminal.Succeeded)
                {
                    SendAllInventoryState(session);
                    SendAllQuestStates(session);
                    SendStatusState(session);
                    // NPC 報酬の EXP は Quest と同じ operation snapshot で確定する。
                    // レベルアップ時に解放された skill / combat stats も確定後にだけ再同期する。
                    SendAllSkillStates(session);
                    SyncPlayerCombatStatsToZone(session);
                }
                return;
            }
            SendAdventureOperationResult(session, request, false, "NotReady", commit.FailureReason, false, true);
        }

        private static Persistence.AdventureOperationTerminalResult ExecuteVerifiedAdventureInteraction(
            GatewaySession session,
            AdventureInteractionRequestPacket request,
            Persistence.AdventureOperationBusinessContext context)
        {
            if (request.InteractionKind == 3 && request.NodeId == "trail_grassland_iron_ore_01")
                return ExecuteAdventureGather(session, context, request.NodeId, "material_iron_ore");
            if (request.InteractionKind == 3 && request.NodeId == "trail_grassland_fiber_01")
                return ExecuteAdventureGather(session, context, request.NodeId, "material_fiber");
            if (request.InteractionKind == 2 && request.NodeId == "trail_village_crafting_station")
                return ToAdventureTerminal(Inventories.Craft(session.UserId, "recipe_trail_armor"), "Crafted", () => QuestProgress.ApplyCraft(session.UserId, "recipe_trail_armor", true));
            if (request.InteractionKind == 1 && request.NodeId == "trail_village_requester")
            {
                QuestSnapshot? preparation = QuestProgress.GetSnapshot(session.UserId, "q_trail_preparation");
                QuestSnapshot? guardian = QuestProgress.GetSnapshot(session.UserId, "q_trail_guardian");
                QuestCommandResult result;
                if (preparation?.Status == QuestStatus.Available)
                {
                    result = QuestProgress.Accept(session.UserId, preparation.QuestId, request.NodeId);
                    if (result == QuestCommandResult.Changed) ApplyTrailRecoveryForSession(session);
                }
                else if (preparation?.Status == QuestStatus.Completed)
                    result = ClaimAdventureQuest(session, preparation.QuestId, request.NodeId);
                else if (guardian?.Status == QuestStatus.Available && guardian.CanAccept) result = QuestProgress.Accept(session.UserId, guardian.QuestId, request.NodeId);
                else if (guardian?.Status == QuestStatus.Completed)
                    result = ClaimAdventureQuest(session, guardian.QuestId, request.NodeId);
                else return new Persistence.AdventureOperationTerminalResult(false, "InvalidState", "No quest action is available.");
                return result == QuestCommandResult.Changed
                    ? new Persistence.AdventureOperationTerminalResult(true, "QuestUpdated", "Quest updated.")
                    : new Persistence.AdventureOperationTerminalResult(false, result.ToString(), "Quest action rejected.");
            }
            return new Persistence.AdventureOperationTerminalResult(false, "InvalidNode", "Node does not authorize this interaction.");
        }

        private static Persistence.AdventureOperationTerminalResult ExecuteAdventureGather(
            GatewaySession session,
            Persistence.AdventureOperationBusinessContext context,
            string nodeId,
            string materialId)
        {
            long nowUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (context.TryGetPersonalCooldown(nodeId, out long availableAtUnixMilliseconds) &&
                nowUnixMilliseconds < availableAtUnixMilliseconds)
            {
                return new Persistence.AdventureOperationTerminalResult(false, "OnCooldown", "Gathering point is on cooldown.");
            }

            InventoryCommandResult result = Inventories.Grant(session.UserId, materialId, 1);
            if (result != InventoryCommandResult.Changed)
                return new Persistence.AdventureOperationTerminalResult(false, result.ToString(), "Inventory operation failed.");

            QuestProgress.ApplyGather(session.UserId, materialId, succeeded: true);
            // 成功を含む snapshot の保存候補にだけ CD を入れる。保存/CAS 失敗時は context も rollback される。
            context.SetPersonalCooldown(nodeId, nowUnixMilliseconds + AdventureGatherCooldownMilliseconds);
            return new Persistence.AdventureOperationTerminalResult(true, "Gathered", "Interaction completed.");
        }

        private static QuestCommandResult ClaimAdventureQuest(GatewaySession session, string questId, string requesterNodeId)
        {
            QuestCommandResult result = QuestProgress.Claim(
                session.UserId, questId, requesterNodeId, out int grantedExperience, out _);
            if (result == QuestCommandResult.Changed && grantedExperience > 0)
                Statuses.GrantExperience(session.UserId, grantedExperience);
            return result;
        }

        private static Persistence.AdventureOperationTerminalResult ToAdventureTerminal(InventoryCommandResult result,
            string successCode, Action onSuccess)
        {
            if (result != InventoryCommandResult.Changed)
                return new Persistence.AdventureOperationTerminalResult(false, result.ToString(), "Inventory operation failed.");
            onSuccess();
            return new Persistence.AdventureOperationTerminalResult(true, successCode, "Interaction completed.");
        }

        private static bool ApplyTrailRecoveryForSession(GatewaySession session)
        {
            QuestSnapshot? before = QuestProgress.GetSnapshot(session.UserId, "q_trail_preparation");
            bool equipped = Inventories.GetEquipmentSnapshots(session.UserId)
                .Any(slot => slot.Slot == EquipmentSlot.Body && slot.ItemId == "armor_trail");
            QuestProgress.ApplyTrailRecovery(session.UserId,
                Inventories.GetItemCount(session.UserId, "material_iron_ore"),
                Inventories.GetItemCount(session.UserId, "material_fiber"),
                Inventories.GetItemCount(session.UserId, "armor_trail") > 0 || equipped,
                equipped);
            QuestSnapshot? after = QuestProgress.GetSnapshot(session.UserId, "q_trail_preparation");
            return before != null && after != null &&
                   (!string.Equals(before.Status.ToString(), after.Status.ToString(), StringComparison.Ordinal) ||
                    !before.Objectives.SequenceEqual(after.Objectives));
        }

        private static void OnAdventureOperationPermitRefreshRequest(
            AdventureOperationPermitRefreshRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session) || session.IsTransferPending || !session.IsInitialZoneReady)
                return;

            DateTime now = DateTime.UtcNow;
            if (!AdventurePermitOwnershipLookup.TryLookup(
                    () => SessionOwners.Lookup(session.SessionId, Identity.Id, now), out SessionOwnershipLookup ownership))
            {
                Console.Error.WriteLine("[WARN] Adventure permit refresh ownership lookup failed.");
                return;
            }
            AdventurePermitValidation validation = AdventurePermits.ValidateRefresh(
                packet, session, now, Identity.Id, ownership, out IssuedAdventureOperationPermit? permit);
            if (validation != AdventurePermitValidation.Valid || permit == null)
            {
                // 期限掃除済みの permit は安全に再束縛できない。クライアントを明示的な再接続へ
                // 戻し、古い session/transfer のままの操作を継続させない。
                if (validation == AdventurePermitValidation.UnknownOrSuperseded || validation == AdventurePermitValidation.Expired)
                    RejectAdventurePermitSession(session, "Adventure permit refresh requires reconnect.");
                return;
            }

            // 応答喪失後に同じ refresh を再送したケースは、既に確定済みの replacement を
            // そのまま再送する。再発行して client を自己切断へ追い込まない。
            if (!string.Equals(permit.Value, packet.AdventureOperationPermit, StringComparison.Ordinal))
            {
                if (!SendAdventureOperationPermitPacket(session, permit))
                    RejectAdventurePermitSession(session, "Adventure permit refresh response could not be delivered.");
                return;
            }

            if (permit.ExpiresAtUtc <= now)
            {
                TryRecoverExpiredAdventurePermit(session, permit);
                return;
            }

            // 現 permit がまだ refresh window の外なら authority は no-op prepared を返す。
            // その場合も同じ packet を再送するだけで、期限や grace alias を更新しない。
            if (!TrySendRefreshedAdventureOperationPermit(session, permit.Epoch, now))
                RejectAdventurePermitSession(session, "Adventure permit refresh requires reconnect.");
        }

        private static bool TrySendRefreshedAdventureOperationPermit(GatewaySession session, long permitEpoch, DateTime now)
        {
            if (!AdventurePermits.TryPrepareRefreshReplacement(session, permitEpoch, now, Identity.Id,
                    out PreparedAdventureOperationPermitReplacement? prepared) || prepared == null)
                return false;
            if (!SendAdventureOperationPermitPacket(session, prepared.Permit))
                return false;
            return AdventurePermits.CommitReplacement(prepared, now);
        }

        private static bool TryRecoverExpiredAdventurePermit(
            GatewaySession session, IssuedAdventureOperationPermit expiredPermit)
        {
            if (session.ClientPeer.ConnectionState != ConnectionState.Connected)
                return false;
            if (!AdventurePermits.TryPrepareReplacement(
                    session, expiredPermit.Epoch, DateTime.UtcNow, Identity.Id,
                    out PreparedAdventureOperationPermitReplacement? prepared) || prepared == null)
            {
                AdventurePermits.RevokeSession(session.SessionId);
                RejectAdventurePermitSession(session, "Adventure permit recovery requires reconnect.");
                return false;
            }

            // 同期 4 packet と permit の 5 packet を成功した後だけ authority replacement を
            // 確定する。途中で一つでも失敗すれば staged permit は有効化せず、唯一の切断経路で
            // session 全体を cleanup する。
            _adventureRecoverySendBatchSucceeded = true;
            var recovery = new AdventureRecoveryCoordinator(
                [
                    () => HasCurrentAdventureOwnership(session) && SendAdventureRecoveryState(session, SendAllQuestStates),
                    () => SendAdventureRecoveryState(session, SendAllInventoryState),
                    () => SendAdventureRecoveryState(session, SendStatusState),
                    () => SendAdventureRecoveryState(session, static s => { _ = SendAllSkillStates(s); }),
                    () => HasCurrentAdventureOwnership(session) && SendAdventureOperationPermitPacket(session, prepared.Permit),
                ],
                () => CommitRecoveredAdventurePermit(session, prepared),
                () => AdventurePermits.RevokeSession(session.SessionId),
                () => RejectAdventurePermitSession(session, "Adventure permit recovery requires reconnect."));
            return recovery.Execute();
        }

        private static bool SendAdventureRecoveryState(GatewaySession session, Action<GatewaySession> send)
        {
            if (session.ClientPeer.ConnectionState != ConnectionState.Connected || !_adventureRecoverySendBatchSucceeded)
                return false;
            try
            {
                send(session);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WARN] Adventure recovery sync failed: {ex.GetType().Name}");
                _adventureRecoverySendBatchSucceeded = false;
            }
            return _adventureRecoverySendBatchSucceeded &&
                   session.ClientPeer.ConnectionState == ConnectionState.Connected;
        }

        private static bool CommitRecoveredAdventurePermit(
            GatewaySession session, PreparedAdventureOperationPermitReplacement prepared)
        {
            // permit 送信後も ownership/fence が不変であることを照合する。失われていれば
            // packet が部分到達していても replacement を確定せず切断 cleanup に倒す。
            if (!HasCurrentAdventureOwnership(session) ||
                !AdventurePermits.CommitReplacement(prepared, DateTime.UtcNow))
                return false;
            session.IsInitialFullSyncSent = true;
            return true;
        }

        private static bool HasCurrentAdventureOwnership(GatewaySession session)
        {
            DateTime now = DateTime.UtcNow;
            return AdventurePermitOwnershipLookup.TryLookup(
                       () => SessionOwners.Lookup(session.SessionId, Identity.Id, now),
                       out SessionOwnershipLookup ownership) &&
                   IsCurrentAdventureOwnership(session, ownership, Identity.Id, now);
        }

        private static bool IsCurrentAdventureOwnership(
            GatewaySession session, SessionOwnershipLookup ownership, string gatewayId, DateTime nowUtc)
            => ownership.Status == SessionOwnershipStatus.OwnedBySelf &&
               !ownership.Ownership.IsLeaseExpired(nowUtc) &&
               string.Equals(ownership.Ownership.SessionId, session.SessionId, StringComparison.Ordinal) &&
               string.Equals(ownership.Ownership.GatewayId, gatewayId, StringComparison.Ordinal) &&
               ownership.Ownership.ZoneId == session.CurrentZoneId &&
               ownership.Ownership.FencingToken == session.OwnershipFencingToken;

        private static void RejectAdventurePermitSession(GatewaySession session, string reason)
        {
            Console.WriteLine($"[DBG-DISCONNECT] RejectAdventurePermitSession session={session.SessionId} reason={reason}");
            // RemovePeer が ownership/zone leave/party/guild/chat/progress/permit を一度だけ
            // 片付ける唯一の切断経路。ここで索引を先に消すとその cleanup を迂回する。
            SendControl(session.ClientPeer, new SessionRejectedPacket { Reason = reason });
            if (session.ClientPeer.ConnectionState == ConnectionState.Connected)
                session.ClientPeer.Disconnect();
        }

        private static void SendAdventureOperationResult(
            GatewaySession session, AdventureInteractionRequestPacket request, bool succeeded, string resultCode, string message,
            bool sequenceConsumed = false, bool retryable = false)
        {
            SendControl(session.ClientPeer, new AdventureOperationResultPacket
            {
                InteractionExecutionId = request.InteractionExecutionId ?? string.Empty,
                OperationSequence = request.OperationSequence,
                Succeeded = succeeded,
                ResultCode = resultCode ?? string.Empty,
                Message = message ?? string.Empty,
                SequenceConsumed = sequenceConsumed,
                Retryable = retryable,
            });
        }

        private static IssuedAdventureOperationPermit? IssueAdventurePermit(GatewaySession session)
        {
            long epoch = GetNextAdventurePermitEpoch(session.UserId);
            if (epoch <= 0)
                return null;
            try { return AdventurePermits.Issue(session, epoch, DateTime.UtcNow, Identity.Id); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WARN] Adventure permit issue failed: {ex.GetType().Name}");
                return null;
            }
        }

        private static bool SendAdventureOperationPermit(GatewaySession session, long? existingEpoch = null)
        {
            if (!IsAdventureMode(session))
                return SendAdventureOperationDisabled(session);

            IssuedAdventureOperationPermit? permit;
            try
            {
                permit = existingEpoch is long epoch
                    ? AdventurePermits.Issue(session, epoch, DateTime.UtcNow, Identity.Id)
                    : IssueAdventurePermit(session);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WARN] Adventure permit renewal failed: {ex.GetType().Name}");
                return false;
            }
            if (permit == null)
                return false;

            return SendAdventureOperationPermitPacket(session, permit);
        }

        private static bool SendAdventureOperationPermitPacket(
            GatewaySession session, IssuedAdventureOperationPermit permit)
        {
            return SendControl(session.ClientPeer, new AdventureOperationPermitPacket
            {
                IsAdventureMode = true,
                AdventureOperationPermit = permit.Value,
                AdventurePermitEpoch = permit.Epoch,
                ExpiresAtUnixMilliseconds = new DateTimeOffset(permit.ExpiresAtUtc).ToUnixTimeMilliseconds(),
                SessionId = permit.SessionId,
                ZoneId = permit.ZoneId,
                ZoneInstanceId = permit.ZoneInstanceId,
                TransferGeneration = permit.TransferGeneration,
            });
        }

        private static void TrySendInitialAdventureOperationPermit(GatewaySession session)
        {
            if (session.IsInitialAdventurePermitIssued || !AdventurePermitIssueBoundary.CanIssueInitialPermit(
                    session.IsInitialZoneReady, session.IsInitialFullSyncSent))
                return;
            session.IsInitialAdventurePermitIssued = IsAdventureMode(session)
                ? SendAdventureOperationPermit(session)
                : SendAdventureOperationDisabled(session);
        }

        private static bool SendAdventureOperationDisabled(GatewaySession session)
        {
            return SendControl(session.ClientPeer, new AdventureOperationPermitPacket
            {
                IsAdventureMode = false,
                SessionId = session.SessionId,
                ZoneId = session.CurrentZoneId,
                ZoneInstanceId = session.CurrentZoneManagerId,
                TransferGeneration = session.CurrentTransferSequence,
            });
        }

        /// <summary>
        /// Guardian の撃破は Zone の durable outbox から重複再送され得るため、spawn 単位の業務キーで
        /// 一度だけ進行へ反映し、progress が確定できたときだけ ack を返す。remote 成果物では
        /// 5F の durable zone-event bridge が報酬を持つため、この経路には入らない。
        /// </summary>
        private static void HandleGuardianKillEvent(
            QuestKillEventPacket packet, NetPeer peer, ZoneConnection sourceZone, GatewaySession session)
        {
            if (!HasLegacyProgressPersistence() || session.ZonePeer != peer ||
                packet.EnemyEntityId < 0 || packet.KillerEntityId < 0 ||
                packet.SpawnGeneration <= 0 || packet.GuardianKillSequence <= 0 || packet.GuardianPlayerSequence <= 0 ||
                string.IsNullOrWhiteSpace(packet.ZoneInstanceId) ||
                string.IsNullOrWhiteSpace(packet.GuardianProducerId) || string.IsNullOrWhiteSpace(packet.GuardianPlayerStreamId) ||
                !string.Equals(packet.ZoneInstanceId, sourceZone.ZoneManagerId, StringComparison.Ordinal) ||
                !string.Equals(packet.GuardianProducerId,
                    string.Concat(sourceZone.ZoneName, ":", sourceZone.ZoneId.ToString()), StringComparison.Ordinal) ||
                !PlayerSessionsByZoneEntity.TryGetValue((peer, packet.KillerEntityId), out string? killerSessionId) ||
                !string.Equals(killerSessionId, session.SessionId, StringComparison.Ordinal))
            {
                return;
            }

            // progress watermark は user ごとに独立するため、同じ durable outbox で
            // player ごとに採番した sequence を使う。global sequence は ACK 専用である。
            string guardianOperationKey = string.Concat(
                packet.GuardianProducerId, "#", packet.GuardianPlayerStreamId,
                ":0:", packet.GuardianPlayerSequence.ToString());
            QuestService.GuardianKillAdmission admission = QuestProgress.GetGuardianKillAdmission(session.UserId, guardianOperationKey);
            if (admission == QuestService.GuardianKillAdmission.DeferredForGapCapacity ||
                admission == QuestService.GuardianKillAdmission.Invalid)
                return;

            if (admission == QuestService.GuardianKillAdmission.Accepted &&
                QuestProgress.TryApplyGuardianKillObjective(session.UserId, guardianOperationKey, out IReadOnlyList<string> updatedQuestIds))
            {
                MarkLegacyPlayerDirty(session.UserId);
                Compendium.RecordKill(session.UserId, "enemy_trail_guardian");
                int previousLevel = Statuses.GetSnapshot(session.UserId).Level;
                StatusSnapshot status = Statuses.GrantExperience(session.UserId, 30);
                SendQuestUpdates(session, updatedQuestIds);
                SendStatusState(session);
                SendAllSkillStates(session);
                if (status.Level != previousLevel)
                    SyncPlayerCombatStatsToZone(session);
                SendExperienceActivityLog(session, 30);
                SendCompendiumState(session);
            }

            // Zone はこの ack を受け取るまで同じ outbox entry を再送する。duplicate を含め、
            // 進行を保存候補に入れた後だけ返す。
            SendControl(peer, new GuardianKillAckPacket
            {
                ZoneInstanceId = packet.ZoneInstanceId,
                GuardianProducerId = packet.GuardianProducerId,
                GuardianKillSequence = packet.GuardianKillSequence,
            });
        }

        /// <summary>Zone peer が消えたら、その peer に束縛した player entity の照合表も捨てる。</summary>
        private static void ForgetZoneEntityBindings(NetPeer peer)
        {
            foreach (var key in RemoteGameplayBindings.Where(pair => ReferenceEquals(pair.Value.Admission.ZonePeer, peer)).Select(pair => pair.Key).ToArray())
                RemoteGameplayBindings.Remove(key);
            foreach ((NetPeer Peer, int EntityId) key in PlayerSessionsByZoneEntity.Keys
                         .Where(key => ReferenceEquals(key.Peer, peer)).ToArray())
                PlayerSessionsByZoneEntity.Remove(key);
        }
    }

    /// <summary>Adventure Trail の Zone 判定。ZoneManager が管理する固定名だけを冒険モードとして扱う。</summary>
    internal static class AdventureZoneNaming
    {
        public const string Prefix = "AdventureTrail";
        public static bool IsAdventureZone(string? zoneName)
            => !string.IsNullOrEmpty(zoneName) && zoneName.StartsWith(Prefix, StringComparison.Ordinal);
    }
}
