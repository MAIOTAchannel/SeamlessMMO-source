using Npgsql;
using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class StackIdentityPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await _database.InitializeAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task DuplicateStackIdentityAcrossInventoryAndEquipmentIsRejectedAtCommit()
    {
        await AddPlayerAsync("alice");
        Guid stackId = Guid.NewGuid();

        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        await InsertInventoryAsync(connection, transaction, stackId, "alice", 0);
        await InsertEquipmentAsync(connection, transaction, stackId, "alice", 0);

        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(async () => await transaction.CommitAsync(CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        Assert.Equal(0, await CountStackReferencesAsync(stackId));
    }

    [Fact]
    public async Task InventoryToEquipmentMoveWithinOneTransactionIsAllowed()
    {
        await AddPlayerAsync("alice");
        Guid stackId = Guid.NewGuid();
        await InsertInventoryAsync(stackId, "alice", 0);

        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        await ExecuteAsync(connection, transaction, "DELETE FROM trade_proof.inventory_stack WHERE stack_id=@stackId;", ("stackId", stackId));
        await InsertEquipmentAsync(connection, transaction, stackId, "alice", 0);
        await transaction.CommitAsync(CancellationToken.None);

        Assert.Equal(1, await CountStackReferencesAsync(stackId));
        Assert.Equal(0, await CountInventoryReferencesAsync(stackId));
    }

    [Fact]
    public async Task ConcurrentConnectionsWithSameStackIdentityAllowAtMostOneCommit()
    {
        await AddPlayerAsync("alice");
        Guid stackId = Guid.NewGuid();
        await using NpgsqlConnection firstConnection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlConnection secondConnection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlTransaction firstTransaction = await firstConnection.BeginTransactionAsync(CancellationToken.None);
        await using NpgsqlTransaction secondTransaction = await secondConnection.BeginTransactionAsync(CancellationToken.None);
        await InsertInventoryAsync(firstConnection, firstTransaction, stackId, "alice", 0);

        Task secondInsert = InsertEquipmentAsync(secondConnection, secondTransaction, stackId, "alice", 0);
        Task completed = await Task.WhenAny(secondInsert, Task.Delay(TimeSpan.FromMilliseconds(250)));
        Assert.NotSame(secondInsert, completed);

        await firstTransaction.CommitAsync(CancellationToken.None);
        await secondInsert;
        await Assert.ThrowsAsync<PostgresException>(async () => await secondTransaction.CommitAsync(CancellationToken.None));

        Assert.Equal(1, await CountStackReferencesAsync(stackId));
        Assert.Equal(1, await CountInventoryReferencesAsync(stackId));
    }

    private async Task AddPlayerAsync(string userId)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var command = new NpgsqlCommand("INSERT INTO trade_proof.player_root(user_id) VALUES(@userId);", connection);
        command.Parameters.AddWithValue("userId", userId);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task InsertInventoryAsync(Guid stackId, string userId, int slot)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        await InsertInventoryAsync(connection, transaction, stackId, userId, slot);
        await transaction.CommitAsync(CancellationToken.None);
    }

    private static Task InsertInventoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid stackId, string userId, int slot) =>
        ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@stackId,@userId,@slot,'test-item',1,1);", ("stackId", stackId), ("userId", userId), ("slot", slot));

    private static Task InsertEquipmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid stackId, string userId, int slot) =>
        ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_equipment(user_id,equipment_slot,stack_id,item_definition_id,definition_version) VALUES(@userId,@slot,@stackId,'test-item',1);", ("stackId", stackId), ("userId", userId), ("slot", slot));

    private async Task<int> CountStackReferencesAsync(Guid stackId)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var command = new NpgsqlCommand("SELECT (SELECT count(*) FROM trade_proof.inventory_stack WHERE stack_id=@stackId) + (SELECT count(*) FROM trade_proof.player_equipment WHERE stack_id=@stackId);", connection);
        command.Parameters.AddWithValue("stackId", stackId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<int> CountInventoryReferencesAsync(Guid stackId)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM trade_proof.inventory_stack WHERE stack_id=@stackId;", connection);
        command.Parameters.AddWithValue("stackId", stackId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach ((string name, object value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
