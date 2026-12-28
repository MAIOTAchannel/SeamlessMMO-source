using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Seamless.ProgressTests;

/// <summary>破棄可能なDB試験だけで、CLIが確定する移行完了状態を構成する。</summary>
internal static class CanonicalCutoverFixture
{
    private static readonly ConcurrentDictionary<NormalSessionResponse, Consumer> Consumers = new();
    private static readonly ConcurrentDictionary<string, Consumer> Credentials = new(StringComparer.Ordinal);
    private static long _nextRoutingToken;

    internal static async Task<NormalSessionResponse> RegisterNormalAsync(NormalProgressService service, string userId, string identity, CancellationToken ct)
    {
        Consumer consumer = Consumer.For(userId, identity);
        NormalSessionResponse response = await service.RegisterSessionAsync(new()
        {
            ProtocolVersion = 2, UserId = userId, SessionId = string.Empty, AuthSessionId = consumer.Auth,
            ConsumerClaimId = consumer.Claim, GatewayInstanceId = consumer.Gateway, RoutingOwnerFencingToken = consumer.Token,
        }, ct);
        if (response.Outcome == "Ok") Consumers[response] = consumer;
        return response;
    }

    internal static NormalProgressCommandEnvelope Command(NormalSessionResponse session, string userId, NormalProgressCommand command)
    {
        Consumer consumer = Consumers[session];
        return new() { ProtocolVersion = 2, UserId = userId, SessionEpoch = session.SessionEpoch, AuthSessionId = consumer.Auth, ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = consumer.Claim, GatewayInstanceId = consumer.Gateway, RoutingOwnerFencingToken = consumer.Token, Command = command };
    }

    internal static PlayerQueryRequest Query(NormalSessionResponse session, string userId)
    {
        Consumer consumer = Consumers[session];
        return new() { ProtocolVersion = 2, UserId = userId, SessionEpoch = session.SessionEpoch, AuthSessionId = consumer.Auth, ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = consumer.Claim, GatewayInstanceId = consumer.Gateway, RoutingOwnerFencingToken = consumer.Token };
    }

    internal static ProgressInvalidationRequest Invalidation(NormalSessionResponse session, string userId, long revision = 0)
    {
        Consumer consumer = Consumers[session];
        return new() { ProtocolVersion = 2, UserId = userId, SessionEpoch = session.SessionEpoch, AckThroughRevision = revision, AuthSessionId = consumer.Auth, ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = consumer.Claim, GatewayInstanceId = consumer.Gateway, RoutingOwnerFencingToken = consumer.Token };
    }

    private sealed record Consumer(string Auth, string Claim, string Gateway, long Token)
    {
        internal static Consumer For(string userId, string identity) => Credentials.GetOrAdd(userId + "\n" + identity, static key =>
        {
            byte[] hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
            return new(new Guid(hash[..16]).ToString("D"), new Guid(hash[16..]).ToString("D"), "fixture-" + Convert.ToHexString(hash[..8]).ToLowerInvariant(), Interlocked.Increment(ref _nextRoutingToken));
        });
    }
    internal static async Task BootstrapAsync(ProgressDatabase database, string connectionString)
    {
        await using (var proof = new ProgressDatabase(connectionString, ProgressRuntimeMode.IsolatedProof))
            await proof.InitializeAsync(default);
        await ReadyAsync(database);
        await database.InitializeCanonicalAsync(EmptyCatalog(), default);
    }

    internal static GatewayServer.ItemCatalog EmptyCatalog()
    {
        if (!GatewayServer.ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[]}""", out var items, out var error))
            throw new InvalidOperationException(error);
        return items;
    }

    internal static async Task ReadyAsync(ProgressDatabase database)
    {
        await using NpgsqlConnection c = await database.OpenConnectionAsync(CancellationToken.None);
        bool hasMetadata;
        await using (var metadata = new NpgsqlCommand("SELECT to_regclass('trade_proof.progress_schema_state') IS NOT NULL;", c))
            hasMetadata = await metadata.ExecuteScalarAsync() is true;
        int? schemaVersion = null;
        if (hasMetadata)
            await using (var readVersion = new NpgsqlCommand("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;", c))
                if (await readVersion.ExecuteScalarAsync() is int value) schemaVersion = value;
        string schemaSql = !hasMetadata ? ProgressCanonicalSchema.V6.FullSql : schemaVersion == ProgressCanonicalSchema.V1.Version ? ProgressCanonicalSchema.V2.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V3.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V4.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V5.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V6.UpgradeFromPreviousSql! : schemaVersion == ProgressCanonicalSchema.V2.Version ? ProgressCanonicalSchema.V3.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V4.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V5.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V6.UpgradeFromPreviousSql! : schemaVersion == ProgressCanonicalSchema.V3.Version ? ProgressCanonicalSchema.V4.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V5.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V6.UpgradeFromPreviousSql! : schemaVersion == ProgressCanonicalSchema.V4.Version ? ProgressCanonicalSchema.V5.UpgradeFromPreviousSql! + ProgressCanonicalSchema.V6.UpgradeFromPreviousSql! : schemaVersion == ProgressCanonicalSchema.V5.Version ? ProgressCanonicalSchema.V6.UpgradeFromPreviousSql! : ProgressCutoverSchema.Sql;
        await using (var schema = new NpgsqlCommand(schemaSql, c))
            await schema.ExecuteNonQueryAsync();
        await using (var guild = new NpgsqlCommand("INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Pending') ON CONFLICT(id) DO NOTHING;", c))
            await guild.ExecuteNonQueryAsync();
        await using (var version = new NpgsqlCommand("INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,@version,@fingerprint,16) ON CONFLICT(id) DO UPDATE SET schema_version=excluded.schema_version,schema_fingerprint=excluded.schema_fingerprint,postgres_major=excluded.postgres_major;", c))
        {
            version.Parameters.AddWithValue("version", ProgressCanonicalSchema.V6.Version);
            version.Parameters.AddWithValue("fingerprint", ProgressCanonicalSchema.V6.ExpectedFingerprint);
            await version.ExecuteNonQueryAsync();
        }
        await using var ready = new NpgsqlCommand("""
            UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1;
            INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256)
            VALUES(1,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','Completed',repeat('c',64),repeat('a',64),repeat('d',64))
            ON CONFLICT(id) DO UPDATE SET phase='Completed',batch_manifest_sha256=excluded.batch_manifest_sha256;
            """, c);
        await ready.ExecuteNonQueryAsync();
    }
}
