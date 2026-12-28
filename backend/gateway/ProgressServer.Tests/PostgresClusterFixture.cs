using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Seamless.ProgressTests;

/// <summary>
/// テストクラス単位で 1 つの PostgreSQL コンテナを共有する xUnit class fixture。
/// xUnit はテストごとにテストクラスを作り直すため、コンテナをフィールドに置くとテスト 1 件ごとに
/// コンテナが起動する。代わりに各テストの開始時にクラスタを起動直後と同じ状態
/// （空の <c>postgres</c> database だけがある状態）へ戻す。同じクラスのテストは直列に実行されるため、
/// クラスタ全体を見るクエリ（pg_locks / pg_stat_activity）に他のテストの接続は混ざらない。
/// </summary>
public sealed class PostgresClusterFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private bool _used;

    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>テスト 1 件が使う接続先を返す。</summary>
    public PostgresTestCluster NewTestCluster() => new(this);

    internal string ConnectionString => _container.GetConnectionString();

    internal async Task PrepareForTestAsync()
    {
        if (!_used)
        {
            _used = true;
            return;
        }
        await ResetAsync();
    }

    private async Task ResetAsync()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "template1", Pooling = false };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            var databases = new List<string>();
            await using (var list = new NpgsqlCommand("SELECT datname FROM pg_catalog.pg_database WHERE NOT datistemplate;", admin))
            await using (var reader = await list.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync()) databases.Add(reader.GetString(0));
            }
            foreach (string database in databases)
                await ExecuteAsync(admin, "DROP DATABASE \"" + database.Replace("\"", "\"\"") + "\" WITH (FORCE);");
            await ExecuteAsync(admin, "CREATE DATABASE postgres;");
        }
        // 前のテストの接続は DROP ... WITH (FORCE) で切断済み。プールに残ると次のテストで再利用されて失敗する。
        NpgsqlConnection.ClearAllPools();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// テスト 1 件分の PostgreSQL 接続先。<see cref="PostgreSqlContainer"/> と同じ呼び出し方で使える。
/// コンテナの破棄は <see cref="PostgresClusterFixture"/> が行う。
/// </summary>
public sealed class PostgresTestCluster(PostgresClusterFixture fixture) : IAsyncDisposable
{
    public Task StartAsync() => fixture.PrepareForTestAsync();
    public string GetConnectionString() => fixture.ConnectionString;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
