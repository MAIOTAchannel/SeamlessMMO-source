using System;
using System.Collections.Generic;
using System.Linq;

namespace GatewayServer;

/// <summary>
/// ギルド保存の進行中範囲と、その完了を待つセッションをギルド単位で追跡します。
/// packet 本体は GatewaySession の上限制御つきキューが保持し、この型は別ギルドを巻き込まず
/// いつ再 dispatch してよいかだけを決めます。
/// </summary>
internal sealed class GuildProgressGate
{
    private readonly HashSet<string> _inflightGuildIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _waitingGuildIdsBySessionId =
        new(StringComparer.Ordinal);

    public bool IsInFlight(string guildId) => _inflightGuildIds.Contains(guildId);

    public void Begin(string guildId, IEnumerable<string> relatedSessionIds)
    {
        if (string.IsNullOrEmpty(guildId))
            return;

        _inflightGuildIds.Add(guildId);
        foreach (string sessionId in relatedSessionIds.Where(id => !string.IsNullOrEmpty(id)))
            AddWait(sessionId, guildId);
    }

    /// <summary>対象ギルドが保存中なら、このセッションも完了待ちへ加えます。</summary>
    public bool TryWait(string guildId, string sessionId)
    {
        if (!_inflightGuildIds.Contains(guildId) || string.IsNullOrEmpty(sessionId))
            return false;

        AddWait(sessionId, guildId);
        return true;
    }

    /// <summary>完了したギルドを外し、他のギルド待ちが無くなったセッションだけ返します。</summary>
    public IReadOnlyList<string> Complete(IEnumerable<string> guildIds)
    {
        string[] completed = guildIds.Distinct(StringComparer.Ordinal).ToArray();
        foreach (string guildId in completed)
            _inflightGuildIds.Remove(guildId);

        var ready = new List<string>();
        foreach ((string sessionId, HashSet<string> waits) in _waitingGuildIdsBySessionId.ToArray())
        {
            waits.ExceptWith(completed);
            if (waits.Count != 0)
                continue;

            _waitingGuildIdsBySessionId.Remove(sessionId);
            ready.Add(sessionId);
        }
        return ready;
    }

    public bool HasWaits(string sessionId) => _waitingGuildIdsBySessionId.ContainsKey(sessionId);

    public void RemoveSession(string sessionId) => _waitingGuildIdsBySessionId.Remove(sessionId);

    private void AddWait(string sessionId, string guildId)
    {
        if (!_waitingGuildIdsBySessionId.TryGetValue(sessionId, out HashSet<string>? waits))
        {
            waits = new HashSet<string>(StringComparer.Ordinal);
            _waitingGuildIdsBySessionId[sessionId] = waits;
        }
        waits.Add(guildId);
    }
}
