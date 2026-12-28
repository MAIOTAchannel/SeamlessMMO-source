using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

/// <summary>Projects a completed server combat event into each authenticated player's history.</summary>
public static class CombatAuditProjection
{
    [ThreadStatic] private static Origin _origin;

    public sealed class AttackOrigin
    {
        public readonly int EntityId;
        public readonly string PlayerId;
        internal AttackOrigin(int entityId, string playerId) { EntityId = entityId; PlayerId = playerId; }
    }

    /// <summary>Frozen origins awaiting a health instance's exact generation completion.</summary>
    public sealed class DeferredOrigins
    {
        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
        private readonly Dictionary<object, (long Generation, AttackOrigin Origin)> _pending =
            new Dictionary<object, (long Generation, AttackOrigin Origin)>(new ReferenceComparer());
        public void Capture(object target, long generation, int attacker)
        {
            Remove(target);
            var origin = CaptureVerifiedAttack(attacker);
            if (target != null && origin != null) _pending[target] = (generation, origin);
        }
        public AttackOrigin Get(object target, long generation, int attacker)
            => target != null && _pending.TryGetValue(target, out var pending) &&
                pending.Generation == generation && pending.Origin.EntityId == attacker ? pending.Origin : null;
        public void Remove(object target) { if (target != null) _pending.Remove(target); }
    }

    public static AttackOrigin CaptureVerifiedAttack(int attacker)
        => _origin != null && _origin.EntityId == attacker && _origin.PlayerId != null
            ? new AttackOrigin(attacker, _origin.PlayerId) : null;

    public static IDisposable BeginVerifiedAttack(AttackOrigin origin)
        => new Origin(origin == null ? -1 : origin.EntityId, origin?.PlayerId);

    private sealed class Origin : IDisposable
    {
        internal readonly int EntityId;
        internal readonly string PlayerId;
        private readonly Origin _previous;
        internal Origin(int entityId, string playerId)
        { EntityId = entityId; PlayerId = playerId; _previous = _origin; _origin = this; }
        public void Dispose() { _origin = _previous; }
    }

    /// <summary>Scope only the immediate application of an attack with a verified origin.
    /// Delayed callbacks without this scope cannot elevate a recycled entity ID to a player.</summary>
    public static IDisposable BeginVerifiedAttack(int entityId, string playerId)
        => new Origin(entityId, string.IsNullOrWhiteSpace(playerId) ? null : playerId);

    public sealed class Entry
    {
        public string Operation, OperationId, PlayerId, SubjectPlayerId, Outcome;
        public int EntityId, Amount, RemainingHealth, MaximumHealth;
    }

    public static void Damage(int attacker, int target, int amount, int remaining, int maximum,
        Func<int, string> authenticatedPlayer, Action<Entry> append)
    {
        if (amount <= 0 || target < 0) return;
        Capture("Combat.Damage", attacker, target, amount, remaining, maximum, "dealt", "received", authenticatedPlayer, append);
    }

    public static void Death(int killer, int target, Func<int, string> authenticatedPlayer, Action<Entry> append)
    {
        if (target < 0) return;
        Capture("Combat.Death", killer, target, 0, 0, 0, "killed", "died", authenticatedPlayer, append);
    }

    private static void Capture(string operation, int actor, int target, int amount, int remaining, int maximum,
        string actorOutcome, string targetOutcome, Func<int, string> resolve, Action<Entry> append)
    {
        // Entity IDs can be recycled while projectiles or durable death completion wait.
        // A current entity lookup proves the victim, but cannot prove the attack origin.
        string actorPlayer = _origin != null && _origin.EntityId == actor ? _origin.PlayerId : null;
        string targetPlayer = Resolve(target, resolve);
        string operationId = Guid.NewGuid().ToString("D");
        if (actorPlayer != null && actorPlayer != targetPlayer)
            Append(actorPlayer, targetPlayer, actorOutcome, target);
        if (targetPlayer != null)
            Append(targetPlayer, actorPlayer, targetOutcome, target);

        void Append(string player, string subject, string outcome, int entity)
        {
            // This hook observes an already completed game event. Audit failure must not
            // interrupt its remaining gameplay subscribers or publication.
            try { append?.Invoke(new Entry { Operation = operation, OperationId = operationId,
                PlayerId = player, SubjectPlayerId = subject, Outcome = outcome, EntityId = entity,
                Amount = amount, RemainingHealth = remaining, MaximumHealth = maximum }); }
            catch (Exception) { /* Delivery/recording availability is exposed by the audit bridge. */ }
        }
    }

    private static string Resolve(int entity, Func<int, string> resolve)
    {
        if (entity < 0 || resolve == null) return null;
        try { string player = resolve(entity); return string.IsNullOrWhiteSpace(player) ? null : player; }
        catch (Exception) { return null; }
    }
}
