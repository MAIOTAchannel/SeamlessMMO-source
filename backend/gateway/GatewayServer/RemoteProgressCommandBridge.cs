using System.Collections.Concurrent;
using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Moves one frozen normal-progress command across the worker/main-loop boundary.</summary>
internal sealed class RemoteProgressCommandBridge : IDisposable
{
    internal const int MaximumMainLoopCompletions = 32;
    private readonly RemoteProgressCoordinator _coordinator;
    private readonly object _gate = new();
    private readonly Dictionary<GatewaySession, Pending> _pending = [];
    private readonly ConcurrentQueue<RemoteProgressCommandCompletion> _completions = new();
    private int _callbacks;
    private int _disposed;

    private sealed record Pending(GatewaySession Session, NetPeerIdentity Peer, long AttemptGeneration,
        long OwnershipFencingToken, RemoteProgressConsumer Consumer, NormalProgressCommand Command);

    internal RemoteProgressCommandBridge(RemoteProgressCoordinator coordinator) => _coordinator = coordinator;
    internal int OutstandingCompletionPermits => Volatile.Read(ref _callbacks);

    internal bool TryBegin(GatewaySession session, NormalProgressCommand command)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(command);
        if (Volatile.Read(ref _disposed) != 0 || session.RemoteProgressConsumer is not RemoteProgressConsumer consumer || !RemoteProgressCommandValidation.IsValid(command))
            return false;

        Pending pending = new(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration,
            session.OwnershipFencingToken, consumer, RemoteProgressCommandValidation.Freeze(command));
        lock (_gate)
        {
            if (_pending.TryGetValue(session, out Pending? current))
                return RemoteProgressCommandValidation.ExactlyEqual(current.Command, pending.Command);
            if (_callbacks >= MaximumMainLoopCompletions) return false;
            _pending.Add(session, pending);
            _callbacks++;
        }
        _ = CollectAsync(pending);
        return true;
    }

    internal bool TryDequeue(out RemoteProgressCommandCompletion? completion) => _completions.TryDequeue(out completion);

    internal void Cancel(GatewaySession session)
    {
        // The same GatewaySession stays blocked through completion disposal. A reconnect uses a distinct
        // GatewaySession and may start B; A's reference-checked release cannot remove that new pending entry.
    }

    private async Task CollectAsync(Pending pending)
    {
        NormalProgressResponse response;
        try { response = await _coordinator.ExecuteAsync(new RemoteProgressCommandRequest(pending.Consumer, pending.Command), CancellationToken.None).ConfigureAwait(false); }
        catch { response = new NormalProgressResponse { Outcome = "Unavailable" }; }
        var completion = new RemoteProgressCommandCompletion(pending.Session, pending.Peer, pending.AttemptGeneration,
            pending.OwnershipFencingToken, pending.Consumer, pending.Command, response, () => Release(pending));
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _completions.Enqueue(completion);
                return;
            }
        }
        completion.Dispose();
    }

    private void Release(Pending pending)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(pending.Session, out Pending? current) && ReferenceEquals(current, pending))
                _pending.Remove(pending.Session);
            Interlocked.Decrement(ref _callbacks);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var queued = new List<RemoteProgressCommandCompletion>();
        lock (_gate)
            while (_completions.TryDequeue(out RemoteProgressCommandCompletion? completion)) queued.Add(completion);
        foreach (RemoteProgressCommandCompletion completion in queued) completion.Dispose();
    }
}

internal sealed class RemoteProgressCommandCompletion : IDisposable
{
    private Action? _release;
    internal RemoteProgressCommandCompletion(GatewaySession session, NetPeerIdentity peer, long generation, long ownership,
        RemoteProgressConsumer consumer, NormalProgressCommand command, NormalProgressResponse response, Action release)
    { Session = session; Peer = peer; AttemptGeneration = generation; OwnershipFencingToken = ownership; Consumer = consumer; Command = command; Response = response; _release = release; }
    internal GatewaySession Session { get; }
    internal NetPeerIdentity Peer { get; }
    internal long AttemptGeneration { get; }
    internal long OwnershipFencingToken { get; }
    internal RemoteProgressConsumer Consumer { get; }
    internal NormalProgressCommand Command { get; }
    internal NormalProgressResponse Response { get; }
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

internal readonly record struct NetPeerIdentity(LiteNetLib.NetPeer Peer)
{
    internal bool Matches(LiteNetLib.NetPeer peer) => ReferenceEquals(Peer, peer);
}

internal static class RemoteProgressCommandValidation
{
    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    { "UseItem", "DiscardItem", "Craft", "Gather", "Equip", "Unequip", "Buy", "Sell", "SetCharacterClass", "AcceptQuest", "AbandonQuest", "ClaimQuestReward", "UnlockSkill", "AssignSkillLoadout" };

    internal static bool IsValid(NormalProgressCommand c) => c.CommandEpoch > 0 && c.Sequence is > 0 and < long.MaxValue &&
        c.ExpectedProgressRevision >= 0 && Operations.Contains(c.Operation) && Text(c.ItemId) && Text(c.RecipeId) && Text(c.QuestId) && Text(c.SkillId) && Text(c.GatherNodeId);
    internal static bool IsMetadataValid(int protocol, long epoch, long sequence, long revision) => protocol == 2 && epoch > 0 && sequence is > 0 and < long.MaxValue && revision >= 0;
    internal static NormalProgressCommand Freeze(NormalProgressCommand c) => new() { CommandEpoch = c.CommandEpoch, Sequence = c.Sequence, ExpectedProgressRevision = c.ExpectedProgressRevision, Operation = c.Operation, SlotIndex = c.SlotIndex, Count = c.Count, ItemId = c.ItemId, RecipeId = c.RecipeId, EquipmentSlot = c.EquipmentSlot, QuestId = c.QuestId, SkillId = c.SkillId, LoadoutSlot = c.LoadoutSlot, CharacterClass = c.CharacterClass, GatherNodeId = c.GatherNodeId };
    internal static bool ExactlyEqual(NormalProgressCommand a, NormalProgressCommand b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
    // Must match NormalProgressClient.TextValue exactly. A locally invalid payload must never become a
    // transport Unknown fence just because its UTF-16 length happened to look small enough here.
    private static bool Text(string? value) => NormalProgressClient.TextValue(value);
}
