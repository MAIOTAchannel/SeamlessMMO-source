namespace StarterTown.RemoteLoad;

/// <summary>
/// 一致済みの terminal に、対応する command batch が要るかを決める。
/// 失敗コードを返す。null は受理。
/// </summary>
internal static class CommandTerminalRule
{
    /// <param name="terminal">pending と一致済みの terminal。</param>
    /// <param name="expectedProgressRevision">command を出した時点の revision。</param>
    /// <param name="observedProgressRevision">この terminal を確定する前に観測済みの revision。</param>
    /// <param name="completed">end まで届き、まだ消費していない batch。</param>
    /// <param name="batchOpen">begin だけ届いた batch があるか。</param>
    /// <param name="observedClass">最後に観測した class。</param>
    /// <param name="targetClass">command が指定した class。</param>
    internal static string? Evaluate(ProgressTerminalPacket terminal, string operation, long expectedProgressRevision, long observedProgressRevision,
        ProgressStateBatchEndPacket? completed, bool batchOpen, int observedClass, int targetClass)
    {
        if (!IsSuccessful(terminal, expectedProgressRevision)) return null;
        // 製品クライアント（unity/Assets/_Client/Scripts/Client.cs の OnProgressTerminal）と同じ判定。
        // replay: 定期更新（kind 3）がこの revision を先に届けた。Client.cs:1870。
        bool replay = terminal.ProgressRevision <= observedProgressRevision;
        // Client.cs:1871〜1873。
        bool hasMatchingBatch = completed != null && completed.Kind == 2 && completed.CommandEpoch == terminal.CommandEpoch &&
            completed.RequestedSequence == terminal.RequestedSequence && completed.Operation == operation && completed.ProgressRevision == terminal.ProgressRevision;
        // Client.cs:1874。replay でない成功には、一致する command batch が要る。
        if (!replay && !hasMatchingBatch) return "CommandBatchTerminalMismatch";
        // Client.cs:1879。replay には batch が付かない。完了済みや開いたままの batch があれば拒否する。
        if (replay && (completed != null || batchOpen)) return "CommandBatchTerminalMismatch";
        // bot だけの条件（クライアントより厳しい）: 成功なら、最後に観測した class が指定の class と一致する。
        if (observedClass != targetClass) return "CommandBatchTerminalMismatch";
        return null;
    }

    internal static bool IsSuccessful(ProgressTerminalPacket terminal, long expectedProgressRevision)
        => terminal.Recorded && terminal.Outcome == "Ok" && terminal.ProgressRevision > expectedProgressRevision;
}
