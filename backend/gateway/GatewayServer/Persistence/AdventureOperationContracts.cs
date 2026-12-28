namespace GatewayServer.Persistence
{
    /// <summary>
    /// Adventure operation の commit 結果。Legacy coordinator と remote Progress の双方が同じ語彙で返す。
    /// </summary>
    internal enum AdventureOperationCommitOutcome
    {
        Committed,
        Replayed,
        Rejected,
        PersistenceFailure,
    }

    internal sealed record AdventureOperationCommitResult(
        AdventureOperationCommitOutcome Outcome,
        AdventureOperationDecisionKind Decision,
        AdventureOperationTerminalResult? TerminalResult,
        string FailureReason);
}
