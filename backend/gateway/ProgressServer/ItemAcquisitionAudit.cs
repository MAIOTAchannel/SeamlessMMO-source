using System;
using System.Collections.Generic;
using Npgsql;
using Seamless.Shared;

namespace Seamless.Progress;

/// <summary>
/// Emits <c>Inventory.ItemAcquired</c> (<c>seamless.v1</c>) stdout events after DB commit succeeds (D7).
/// </summary>
internal sealed class ItemAcquisitionAudit
{
    private static readonly string ProgressLogServerId =
        StructuredEventLog.ResolveServerId("progress", "POD_NAME");

    private readonly Action<string>? _sink;

    internal ItemAcquisitionAudit(Action<string>? sink = null)
    {
        _sink = sink;
    }

    internal static Task MigrateAsync(string connectionString, string expectedDatabase, CancellationToken ct) =>
        ProgressItemAuditSchemaMigration.MigrateAsync(connectionString, expectedDatabase, ct);

    internal sealed record Acquisition(string ItemId, int DefinitionVersion, long Quantity);

    internal static IReadOnlyDictionary<(string ItemId, int Version), long> Totals(CanonicalProgressState state)
    {
        Dictionary<(string, int), long> totals = [];
        foreach (var item in state.Inventory)
            totals[(item.ItemId, item.DefinitionVersion)] = checked(totals.GetValueOrDefault((item.ItemId, item.DefinitionVersion)) + item.Quantity);
        // Moving an item to or from an equipment slot is not an acquisition.
        foreach (var item in state.Equipment.Values)
            totals[(item.ItemId, item.DefinitionVersion)] = checked(totals.GetValueOrDefault((item.ItemId, item.DefinitionVersion)) + 1);
        return totals;
    }

    // Called before commit. A logging-only calculation must never reject or roll back the command,
    // so a failure only skips the post-commit event.
    internal static IReadOnlyDictionary<(string ItemId, int Version), long>? TryTotals(CanonicalProgressState state)
    {
        try { return Totals(state); }
        catch { return null; }
    }

    internal static IReadOnlyList<Acquisition> PositiveChanges(IReadOnlyDictionary<(string ItemId, int Version), long> previous, CanonicalProgressState current)
    {
        IReadOnlyDictionary<(string ItemId, int Version), long> now = Totals(current);
        List<Acquisition> acquired = [];
        foreach (((string itemId, int version), long total) in now.OrderBy(static x => x.Key.ItemId, StringComparer.Ordinal).ThenBy(static x => x.Key.Version))
        {
            long delta = total - previous.GetValueOrDefault((itemId, version));
            if (delta > 0) acquired.Add(new(itemId, version, delta));
        }
        return acquired;
    }

    internal void WriteNormalCommand(
        string userId,
        long epoch,
        long sequence,
        long progressRevision,
        IReadOnlyDictionary<(string ItemId, int Version), long> previousItems,
        CanonicalProgressState currentState)
    {
        try
        {
            IReadOnlyList<Acquisition> items = PositiveChanges(previousItems, currentState);
            if (items.Count == 0) return;
            Emit("normal_command", userId, $"{epoch}:{sequence}", progressRevision, items, extraFields: writer =>
            {
                StructuredEventLog.WriteSafeNumber(writer, "commandEpoch", epoch);
                StructuredEventLog.WriteSafeNumber(writer, "commandSequence", sequence);
            });
        }
        catch
        {
            // Post-commit stdout logging must never mask an already-committed DB transaction.
        }
    }

    internal void WriteServerEvent(string userId, Guid eventId, long eventSequence, long progressRevision, IReadOnlyList<Acquisition> items)
    {
        if (items.Count == 0) return;
        Emit("server_event", userId, eventId.ToString("D"), progressRevision, items, extraFields: writer =>
        {
            StructuredEventLog.WriteSafeNumber(writer, "eventSequence", eventSequence);
        });
    }

    private void Emit(
        string trigger,
        string userId,
        string operationId,
        long progressRevision,
        IReadOnlyList<Acquisition> items,
        Action<System.Text.Json.Utf8JsonWriter>? extraFields = null)
    {
        try
        {
            StructuredEventLog.WriteNormal(
                source: "progress",
                serverId: ProgressLogServerId,
                eventName: "Inventory.ItemAcquired",
                outcome: "committed",
                playerId: userId,
                operationId: operationId,
                writeExtraFields: writer =>
                {
                    StructuredEventLog.WriteSafeString(writer, "trigger", trigger);
                    StructuredEventLog.WriteSafeNumber(writer, "progressRevision", progressRevision);
                    extraFields?.Invoke(writer);
                    writer.WriteStartArray("items");
                    foreach (Acquisition item in items)
                    {
                        writer.WriteStartObject();
                        StructuredEventLog.WriteSafeString(writer, "itemId", item.ItemId);
                        StructuredEventLog.WriteSafeNumber(writer, "definitionVersion", item.DefinitionVersion);
                        StructuredEventLog.WriteSafeNumber(writer, "quantity", item.Quantity);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                },
                sink: _sink);
        }
        catch
        {
            // Post-commit stdout logging must never mask an already-committed DB transaction.
        }
    }
}
