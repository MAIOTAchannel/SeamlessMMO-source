using LiteNetLib;
using Seamless.Progression;

namespace GatewayServer
{
    /// <summary>
    /// remote progress 成果物での冒険操作。Gateway は permit 照合と Zone 検証だけを担い、業務効果は
    /// 既存の canonical progress command（Gather / Craft / Equip / Unequip / AcceptQuest / ClaimQuestReward）として
    /// ProgressServer が一回限り実行する。完了は <see cref="RemoteProgressCommandBridge"/> の main-loop
    /// completion で受け取り、<see cref="AdventureOperationResultPacket"/> に写像して Client へ返す。
    /// 設計: docs/adventure-remote-integration-plan_20260915.md §2。
    /// </summary>
    internal partial class GateWayServer
    {
        /// <summary>remote permit epoch は Gateway プロセス内で単調。切断で revoke され、多 Gateway 間は SessionOwners の fencing で分離される。</summary>
        private static long _remoteAdventurePermitEpoch;

        /// <summary>session ごとに 1 件だけ持つ、canonical command 投入済みの冒険操作。</summary>
        private sealed record PendingRemoteAdventureOperation(
            string InteractionExecutionId,
            long OperationSequence,
            string Operation,
            long CommandEpoch,
            long Sequence,
            string SuccessCode);

        private static readonly Dictionary<GatewaySession, PendingRemoteAdventureOperation> PendingRemoteAdventureOperations = new();
        // Zone 検証の往復中だけ保持する Client 宣言 metadata。Zone 結果で canonical command を組み立てるときに使う。
        private static readonly Dictionary<GatewaySession, AdventureInteractionRequestPacket> PendingRemoteAdventureInteractions = new();

        private static bool IsRemoteProgressMode => _security?.ProgressMode == GatewayProgressMode.Remote;

        private static long NextRemoteAdventurePermitEpoch() => Interlocked.Increment(ref _remoteAdventurePermitEpoch);

        private static void ForgetRemoteAdventureOperations(GatewaySession session)
        {
            PendingRemoteAdventureOperations.Remove(session);
            PendingRemoteAdventureInteractions.Remove(session);
        }

        /// <summary>Zone 検証へ送る前に Client 宣言の command metadata を退避する。metadata が無効なら即時に InvalidInput で終端する。</summary>
        private static bool TryStageRemoteAdventureInteraction(GatewaySession session, AdventureInteractionRequestPacket packet)
        {
            if (!IsRemoteProgressMode)
                return true;
            if (!RemoteProgressCommandValidation.IsMetadataValid(packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision) ||
                !AdventureRemoteCommandMapper.IsRemoteAdventureOperation(packet.Operation))
            {
                SendRemoteAdventureInvalidInput(session, packet);
                SendAdventureOperationResult(session, packet, false, "InvalidInput", "Adventure interaction requires v2 command metadata.", false, false);
                return false;
            }
            if (PendingRemoteAdventureOperations.ContainsKey(session))
            {
                SendAdventureOperationResult(session, packet, false, "NotReady", "Previous adventure operation is still pending.", false, true);
                return false;
            }
            PendingRemoteAdventureInteractions[session] = Copy(packet);
            return true;
        }


        /// <summary>
        /// Zone が検証した固定地点操作を canonical command に写像して投入する。Zone が拒否した要求は
        /// sequence を消費せず再試行可能として返す（remote には終端 ledger が無い）。
        /// </summary>
        private static void ExecuteRemoteVerifiedAdventureInteraction(
            GatewaySession session, AdventureInteractionRequestPacket request, AdventureZoneInteractionResultPacket zoneResult)
        {
            if (!PendingRemoteAdventureInteractions.Remove(session, out AdventureInteractionRequestPacket? staged) ||
                !string.Equals(staged.InteractionExecutionId, request.InteractionExecutionId, StringComparison.Ordinal) ||
                staged.OperationSequence != request.OperationSequence)
            {
                SendAdventureOperationResult(session, request, false, "NotReady", "Interaction metadata was not staged.", false, true);
                return;
            }
            if (!zoneResult.Verified)
            {
                SendAdventureOperationResult(session, request, false, zoneResult.ResultCode, "Zone verification failed.", false, true);
                return;
            }
            if (!AdventureRemoteCommandMapper.TryMap(request.InteractionKind, request.NodeId, session.RemoteProgressSnapshot?.Quests, out NormalProgressCommand command, out string successCode, out string failureCode))
            {
                SendAdventureOperationResult(session, request, false, failureCode, "Node does not authorize this interaction.", false, false);
                return;
            }
            if (!string.Equals(command.Operation, staged.Operation, StringComparison.Ordinal))
            {
                // Client の宣言と Gateway の写像が食い違う（クエスト状態が変わった等）。Client 側の pending を
                // 宣言 operation の InvalidInput で確定させ、sequence は消費しない。
                SendRemoteAdventureInvalidInput(session, staged);
                SendAdventureOperationResult(session, request, false, "OperationMismatch", "Declared operation no longer matches the node state.", false, false);
                return;
            }
            BeginRemoteAdventureCommand(session, request, command, staged.ProtocolVersion, staged.CommandEpoch, staged.Sequence, staged.ExpectedProgressRevision, successCode);
        }

        /// <summary>冒険 Zone の装備操作を canonical Equip / Unequip として投入する。permit 照合は呼び出し側で済んでいる。</summary>
        private static void ExecuteRemoteAdventureEquipment(
            GatewaySession session, AdventureInteractionRequestPacket request, NormalProgressCommand command,
            int protocolVersion, long commandEpoch, long sequence, long expectedRevision, string successCode)
        {
            if (!RemoteProgressCommandValidation.IsMetadataValid(protocolVersion, commandEpoch, sequence, expectedRevision))
            {
                SendRemoteTerminal(session, new NormalProgressCommand { Operation = command.Operation, CommandEpoch = commandEpoch, Sequence = sequence, ExpectedProgressRevision = expectedRevision },
                    new NormalProgressResponse { Outcome = "InvalidInput", CommandEpoch = commandEpoch, NextSequence = sequence, ProgressRevision = expectedRevision });
                SendAdventureOperationResult(session, request, false, "InvalidInput", "Adventure equipment requires v2 command metadata.", false, false);
                return;
            }
            if (PendingRemoteAdventureOperations.ContainsKey(session))
            {
                SendAdventureOperationResult(session, request, false, "NotReady", "Previous adventure operation is still pending.", false, true);
                return;
            }
            BeginRemoteAdventureCommand(session, request, command, protocolVersion, commandEpoch, sequence, expectedRevision, successCode);
        }

        private static void BeginRemoteAdventureCommand(
            GatewaySession session, AdventureInteractionRequestPacket request, NormalProgressCommand command,
            int protocolVersion, long commandEpoch, long sequence, long expectedRevision, string successCode)
        {
            command.CommandEpoch = commandEpoch;
            command.Sequence = sequence;
            command.ExpectedProgressRevision = expectedRevision;
            if (session.RemoteProgressConsumer is null || session.ZonePeer is null ||
                session.RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None || session.RemoteBatchSequence == long.MaxValue ||
                !RemoteProgressCommandValidation.IsValid(command) || _remoteCommands is null)
            {
                SendAdventureOperationResult(session, request, false, "NotReady", "Remote progress is not ready for this session.", false, true);
                return;
            }
            var pending = new PendingRemoteAdventureOperation(
                request.InteractionExecutionId ?? string.Empty, request.OperationSequence, command.Operation, commandEpoch, sequence, successCode);
            PendingRemoteAdventureOperations[session] = pending;
            // 固定地点の採取は Zone が Node 権威を検証済みなので、通常 Zone の gather permit ledger を通さず bridge へ直接投入する。
            if (!_remoteCommands.TryBegin(session, command))
            {
                // 同一 command の in-flight は coalesce される。別 command は再番号付けせず、pending 応答として再試行させる。
                PendingRemoteAdventureOperations.Remove(session);
                SendAdventureOperationResult(session, request, false, "NotReady", "Remote command bridge is busy.", false, true);
            }
        }



        /// <summary>
        /// canonical command の完了を冒険操作結果に写像する。通常の terminal / state batch 送信は
        /// <see cref="ApplyRemoteCommandCompletion"/> が担うため、ここでは結果 packet だけを足す。
        /// </summary>
        private static void CompleteRemoteAdventureOperation(GatewaySession session, RemoteProgressCommandCompletion completion)
        {
            if (!PendingRemoteAdventureOperations.TryGetValue(session, out PendingRemoteAdventureOperation? pending) ||
                pending.CommandEpoch != completion.Command.CommandEpoch || pending.Sequence != completion.Command.Sequence ||
                !string.Equals(pending.Operation, completion.Command.Operation, StringComparison.Ordinal))
                return;

            PendingRemoteAdventureOperations.Remove(session);
            AdventureRemoteCommandMapper.OperationOutcome outcome = AdventureRemoteCommandMapper.MapCompletion(completion.Response, pending.SuccessCode);
            SendAdventureOperationResult(session, new AdventureInteractionRequestPacket
            {
                InteractionExecutionId = pending.InteractionExecutionId,
                OperationSequence = pending.OperationSequence,
            }, outcome.Succeeded, outcome.ResultCode, outcome.Message, outcome.SequenceConsumed, outcome.Retryable);
        }

        private static void SendRemoteAdventureInvalidInput(GatewaySession session, AdventureInteractionRequestPacket packet)
        {
            if (!RemoteProgressCommandValidation.IsMetadataValid(packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision) ||
                string.IsNullOrWhiteSpace(packet.Operation))
                return;
            SendRemoteTerminal(session,
                new NormalProgressCommand { Operation = packet.Operation, CommandEpoch = packet.CommandEpoch, Sequence = packet.Sequence, ExpectedProgressRevision = packet.ExpectedProgressRevision },
                new NormalProgressResponse { Outcome = "InvalidInput", CommandEpoch = packet.CommandEpoch, NextSequence = packet.Sequence, ProgressRevision = packet.ExpectedProgressRevision });
        }

        private static AdventureInteractionRequestPacket Copy(AdventureInteractionRequestPacket packet) => new()
        {
            NodeId = packet.NodeId, InteractionKind = packet.InteractionKind, InteractionExecutionId = packet.InteractionExecutionId,
            AdventureOperationPermit = packet.AdventureOperationPermit, OperationSequence = packet.OperationSequence,
            SessionId = packet.SessionId, ZoneInstanceId = packet.ZoneInstanceId, TransferGeneration = packet.TransferGeneration,
            Operation = packet.Operation, ProtocolVersion = packet.ProtocolVersion, CommandEpoch = packet.CommandEpoch,
            Sequence = packet.Sequence, ExpectedProgressRevision = packet.ExpectedProgressRevision,
        };
    }
}
