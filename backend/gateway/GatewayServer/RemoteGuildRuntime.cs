using System.Net.Http;

namespace GatewayServer;

/// <summary>Composition-owned remote guild HTTP client and the two B1 bridges.</summary>
internal sealed class RemoteGuildRuntime : IDisposable
{
    private readonly GuildProgressClient _client;

    private RemoteGuildRuntime(GuildProgressClient client, RemoteGuildCoordinator coordinator,
        RemoteGuildGatewayBridge mutations, RemoteGuildReadBridge reads)
        => (_client, Coordinator, Mutations, Reads) = (client, coordinator, mutations, reads);

    internal RemoteGuildCoordinator Coordinator { get; }
    internal RemoteGuildGatewayBridge Mutations { get; }
    internal RemoteGuildReadBridge Reads { get; }

    internal static RemoteGuildRuntime Create(GatewaySecurityOptions security, GatewayComposition composition,
        HttpMessageHandler? handler = null)
    {
        if (security is null || composition is null || security.ProgressMode != GatewayProgressMode.Remote ||
            security.ProgressServiceAddress is null || string.IsNullOrWhiteSpace(security.ProgressServiceSecret) ||
            composition.RealtimeStoreKind != RealtimeStoreKind.Redis)
            throw new InvalidOperationException("Remote guild requires validated Redis and Progress credentials.");

        // The normal-progress client owns the supplied startup handler.  This wrapper gives the guild client an
        // independent HttpClient lifetime without disposing the common test/transport handler first.
        HttpMessageHandler? guildHandler = handler is null ? null : new NonOwningHttpMessageHandler(handler);
        var client = new GuildProgressClient(security.ProgressServiceAddress, security.ProgressServiceSecret, guildHandler);
        var coordinator = new RemoteGuildCoordinator(client);
        var budget = new RemoteGuildOperationBudget(RemoteGuildGatewayBridge.MaximumMainLoopCompletions);
        return new RemoteGuildRuntime(client, coordinator,
            new RemoteGuildGatewayBridge(coordinator, composition.GuildInviteStore, budget),
            new RemoteGuildReadBridge(coordinator, composition.GuildInviteStore, budget));
    }

    public void Dispose()
    {
        // Disposing bridges first drains queued callback permits before the HTTP client disappears.
        Mutations.Dispose();
        Reads.Dispose();
        _client.Dispose();
    }

    private sealed class NonOwningHttpMessageHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing) { }
    }
}
