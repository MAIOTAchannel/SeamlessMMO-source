using System;

namespace GatewayServer;

/// <summary>
/// Gateway の起動順序を一か所に固定する小さな composition boundary。
/// 本番とテストの両方で remote/legacy の選択後に network、listen、最初の main-loop tick を同順で通す。
/// </summary>
internal static class GatewayRunCore
{
    internal static bool Start(
        GatewayProgressStartupPath progressStartup,
        Action initializeRemote,
        Action initializeLegacy,
        Action initializeNetwork,
        Action listen,
        Action tick)
    {
        if (progressStartup == GatewayProgressStartupPath.Reject)
            return false;

        if (progressStartup == GatewayProgressStartupPath.Remote)
            initializeRemote();
        else
            initializeLegacy();

        initializeNetwork();
        listen();
        tick();
        return true;
    }
}
