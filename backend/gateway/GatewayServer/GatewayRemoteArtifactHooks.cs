using LiteNetLib;
using LiteNetLib.Utils;
using System.Diagnostics;

namespace GatewayServer;

/// <summary>
/// Remote production artifact policy.  This file deliberately has no local
/// progress-store type in its compile closure; the matching legacy hooks are
/// compiled only into GatewayLegacyProofServer.
/// </summary>
internal static class GatewayArtifactStartupPolicy
{
    private static readonly string[] ForbiddenLegacyVariables =
    {
        "PROGRESS_STORE",
        "PROGRESS_DB_PATH",
        "PROGRESS_POSTGRES_CONNECTION_STRING",
    };

    internal static bool TryValidate(GatewaySecurityOptions security, out string reason)
    {
        if (security.ProgressMode != GatewayProgressMode.Remote)
        {
            reason = "GatewayServer requires GATEWAY_PROGRESS_MODE=remote.";
            return false;
        }

        foreach (string name in ForbiddenLegacyVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is not null)
            {
                reason = $"GatewayServer rejects legacy database configuration ({name}).";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }
}

internal partial class GateWayServer
{
    private static void ResetArtifactControlTransactionState() { }
    private static void MarkArtifactDeferredGuildHandler() { }
    private static void MarkArtifactPartyControlHandler() { }
    private static void MarkArtifactProgressControlHandler() { }
    private static bool IsArtifactGuildMembershipRefreshActive() => false;
    private static bool HasLegacyProgressPersistence() => false;
    private static void UpdateArtifactPendingProgressSaves() => GatewayMetrics.PendingProgressSaves.Set(0);
    private static void QueueArtifactGuildMembershipRefresh(IReadOnlyList<GatewaySession> sessions) { }
    private static void MarkLegacyGuildDirty(string guildId) { }

    // Remote adventure operations run as canonical progress commands (GatewayAdventureRemoteOperations).
    // The permit epoch only fences the Gateway-local permit ledger, so a process-local monotonic value is enough.
    // The local ledger commit stays rejected: it must never be reached on this artifact.
    private static long GetNextAdventurePermitEpoch(string userId) => NextRemoteAdventurePermitEpoch();
    private static Persistence.AdventureOperationCommitResult CommitAdventureOperation(
        string userId,
        Persistence.AdventureOperationRequest request,
        Func<Persistence.AdventureOperationBusinessContext, Persistence.AdventureOperationTerminalResult> executePureBusiness)
        => new(Persistence.AdventureOperationCommitOutcome.Rejected, Persistence.AdventureOperationDecisionKind.InvalidRequest, null, "AdventureUnavailable");
    private static Persistence.AdventureOperationCommitResult CommitAdventureOperation(
        string userId,
        Persistence.AdventureOperationRequest request,
        Func<Persistence.AdventureOperationTerminalResult> executePureBusiness)
        => new(Persistence.AdventureOperationCommitOutcome.Rejected, Persistence.AdventureOperationDecisionKind.InvalidRequest, null, "AdventureUnavailable");
    private static void MarkLegacyPlayerDirty(string userId) { }
    private static bool LoadLegacyPlayer(string userId) => false;
    private static void UnloadLegacyPlayer(string userId) { }
    private static void InitializeProgressPersistence() => throw new InvalidOperationException("Remote Gateway cannot initialize legacy persistence.");
    private static void DrainLegacyProgressPersistence() { }

    private static bool TryDeferArtifactControlSend(NetPeer peer, NetDataWriter writer, GatewayPacketTypeRecorder recorder, GatewayMetricSocket socket) => false;
    private static bool TryBeginArtifactControlReceive(NetPeer peer, NetDataReader reader) => false;
    private static void CompleteArtifactControlTransaction(NetPeer peer) => FlushDeferredControlSends();
    private static void AbortArtifactControlTransaction() { }

    private static void EnqueueProgressSave(NetPeer? fromPeer, GatewaySession? session) => FlushDeferredControlSends();
    private static void ProcessCompletedProgressSaves() { }
    private static void QueueLegacyGuildRefresh(string guildId, long revisionHint) { }
    private static bool StartPendingLegacyGuildRefresh(string guildId) => false;
}
