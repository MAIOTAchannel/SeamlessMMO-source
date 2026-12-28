using System;
using System.Collections.Generic;

namespace GatewayServer;

/// <summary>permit 復旧の送信を全成功または単一 cleanup に畳む小さいトランザクション。</summary>
internal sealed class AdventureRecoveryCoordinator
{
    private readonly IReadOnlyList<Func<bool>> _sends;
    private readonly Func<bool> _commitReplacement;
    private readonly Action _revoke;
    private readonly Action _disconnectCleanup;

    public AdventureRecoveryCoordinator(IReadOnlyList<Func<bool>> sends, Func<bool> commitReplacement,
        Action revoke, Action disconnectCleanup)
    {
        _sends = sends;
        _commitReplacement = commitReplacement;
        _revoke = revoke;
        _disconnectCleanup = disconnectCleanup;
    }

    public bool Execute()
    {
        foreach (Func<bool> send in _sends)
        {
            if (!send())
                return Fail();
        }

        if (!_commitReplacement())
            return Fail();
        return true;
    }

    private bool Fail()
    {
        _revoke();
        _disconnectCleanup();
        return false;
    }
}
