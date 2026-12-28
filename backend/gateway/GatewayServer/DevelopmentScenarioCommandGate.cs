namespace GatewayServer;

/// <summary>VS-00 の危険な診断コマンドを、Gateway で fail-closed にする純粋な判定です。</summary>
internal static class DevelopmentScenarioCommandGate
{
    internal const int SelfDeath = 1;
    internal const int Probe = 2;

    internal static bool IsAllowed(bool explicitlyEnabled, bool authenticatedClient, bool hasCurrentZone,
        int command, int entityId)
        => explicitlyEnabled && authenticatedClient && hasCurrentZone && entityId > 0 &&
           (command == SelfDeath || command == Probe);
}
