using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace GatewayServer;

/// <summary>
/// クライアントセッションのルーティング情報を管理するストアインターフェース（#29 対応）。
/// 将来の複数 Gateway 構成（replicas > 1）での外部分散ストア（Redis 等）への移行を可能にします。
///
/// 扱うのは SessionId → セッションの索引だけです。Gateway はこれとは別に
/// NetPeer → セッションの索引も持っていますが、NetPeer はこのプロセス内の接続オブジェクトで
/// あって外部ストアへは出せないため、意図的にここへは含めていません。
/// </summary>
internal interface ISessionDirectory
{
    bool TryGetSession(string sessionId, [NotNullWhen(true)] out GatewaySession? session);
    void Register(GatewaySession session);
    bool Unregister(string sessionId);
    /// <summary>指定した参照が現在の登録値である場合だけ解除する。</summary>
    bool TryUnregister(string sessionId, GatewaySession expected);

    /// <summary>
    /// 現在のセッション全件。**複製を返す**ので、反復中に登録・解除しても壊れません
    /// （掃除処理はまさにそれをやる）。
    /// </summary>
    IEnumerable<GatewaySession> AllSessions { get; }
}

/// <summary>
/// 単一プロセス内でセッションを保持するインメモリ実装。
/// </summary>
internal sealed class InMemorySessionDirectory : ISessionDirectory
{
    private readonly Dictionary<string, GatewaySession> _sessions = new(System.StringComparer.Ordinal);
    private readonly object _gate = new();

    public bool TryGetSession(string sessionId, [NotNullWhen(true)] out GatewaySession? session)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out session);
        }
    }

    public void Register(GatewaySession session)
    {
        lock (_gate)
        {
            _sessions[session.SessionId] = session;
        }
    }

    public bool Unregister(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.Remove(sessionId);
        }
    }

    public bool TryUnregister(string sessionId, GatewaySession expected)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out GatewaySession? current) || !ReferenceEquals(current, expected))
                return false;
            return _sessions.Remove(sessionId);
        }
    }

    public IEnumerable<GatewaySession> AllSessions
    {
        get
        {
            lock (_gate)
            {
                return new List<GatewaySession>(_sessions.Values);
            }
        }
    }
}
