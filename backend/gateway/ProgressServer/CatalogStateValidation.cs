using System.Data;
using GatewayServer;
using Npgsql;

namespace Seamless.Progress;

internal static class CatalogStateValidation
{
    internal static bool IsValidStack(ItemCatalog catalog, string itemId, int version, long quantity, int slot)
        => slot is >= 0 and < ProgressOptions.InventorySlots && quantity > 0 &&
            catalog.TryGet(itemId, out ItemDefinition definition) &&
            definition.DefinitionVersion == version && quantity <= definition.MaxStack;

    internal static async Task<bool> CheckAsync(ProgressDatabase database, ItemCatalog catalog, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection connection = await database.OpenConnectionAsync(ct);
            // Inventory-to-equipment moves must be observed from one committed snapshot.
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            if (!await CheckRowsAsync(connection, transaction, catalog, null, ct))
                return Invalid(database);
            await transaction.CommitAsync(ct);
            database.MarkCatalogValidated();
            return database.IsCatalogValidated;
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    internal static async Task RequireUserAsync(ProgressDatabase database, NpgsqlConnection connection,
        NpgsqlTransaction transaction, ItemCatalog catalog, string user, CancellationToken ct)
    {
        if (!await CheckRowsAsync(connection, transaction, catalog, user, ct))
        {
            database.MarkCatalogInvalid();
            throw new NpgsqlException("Player assets do not match the catalog.");
        }
    }

    internal static async Task<bool> CheckRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ItemCatalog catalog, string? user, CancellationToken ct)
    {
        NpgsqlCommand Query(string sql)
        {
            var command = new NpgsqlCommand(sql + (user is null ? ";" : " WHERE user_id=@u;"), connection, transaction);
            if (user is not null) command.Parameters.AddWithValue("u", user);
            return command;
        }
        await using (NpgsqlCommand query = Query("SELECT item_definition_id,definition_version,quantity,slot_no FROM trade_proof.inventory_stack"))
        await using (NpgsqlDataReader reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                if (!IsValidStack(catalog, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3)))
                    return false;
        }
        await using (NpgsqlCommand query = Query("SELECT item_definition_id,definition_version,equipment_slot FROM trade_proof.player_equipment"))
        await using (NpgsqlDataReader reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (!catalog.TryGet(reader.GetString(0), out ItemDefinition definition) ||
                    definition.DefinitionVersion != reader.GetInt32(1) ||
                    definition.Category != ItemCategory.Equipment || definition.EquipSlot is null ||
                    (int)definition.EquipSlot.Value != reader.GetInt16(2))
                    return false;
            }
        }
        await using (NpgsqlCommand query = Query("SELECT item_definition_id,definition_version FROM trade_proof.player_discovered_item"))
        await using (NpgsqlDataReader reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                if (!catalog.TryGet(reader.GetString(0), out ItemDefinition definition) ||
                    definition.DefinitionVersion != reader.GetInt32(1))
                    return false;
        }
        // The deferred DB constraint prevents cross-table duplicates after startup.
        if (user is null)
        {
            await using NpgsqlCommand query = new("SELECT EXISTS(SELECT 1 FROM trade_proof.inventory_stack i JOIN trade_proof.player_equipment e USING(stack_id));", connection, transaction);
            if (await query.ExecuteScalarAsync(ct) is true) return false;
        }
        return true;
    }

    private static bool Invalid(ProgressDatabase database)
    {
        database.MarkCatalogInvalid();
        return false;
    }
}
