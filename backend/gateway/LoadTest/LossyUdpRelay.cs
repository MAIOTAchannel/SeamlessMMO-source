using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;

namespace Seamless.LoadTest;

/// <summary>
/// Bot と Gateway の間に挟む UDP 中継。データグラム単位で「落とす」「遅らせる」を行い、
/// 同一ホスト完結の構成では絶対に起きない損失と伝送遅延を作る。
///
/// なぜ必要か: LiteNetLib 自身の `SimulatePacketLoss` は DEBUG ビルド（または SIMULATE_NETWORK
/// 定義）でしか効かず、NuGet で配られている Release アセンブリでは何もしない。かといって
/// アプリ層で受信後に捨てても、トランスポートは「届いた」と認識しているので再送は起きない。
/// head-of-line blocking を再現するには、**送られた後・届く前**に落とす必要がある。
/// UDP の生データグラムを中継するこのクラスなら、LiteNetLib から見て本物の損失になり、
/// ReliableOrdered の再送と順序待ちが実際に発生する。
///
/// 制約: 遅延はデータグラムごとに個別の待ちを入れるため、`--net-latency-ms` を使うと
/// 順序が前後しうる（UDP なので仕様上は問題ないが、遅延ゼロのときより順序が乱れる）。
/// </summary>
internal sealed class LossyUdpRelay : IDisposable
{
    private readonly UdpClient _front;
    private readonly IPEndPoint _target;
    private readonly double _lossRatio;
    private readonly int _oneWayLatencyMs;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ConcurrentDictionary<IPEndPoint, UdpClient> _backSockets = new();

    // 後段ソケットの作成と作り直しは別スレッドから来る（前者は中継ループ、後者は障害注入）。
    // 同じ Bot に 2 本できて片方が誰にも読まれなくなるのを防ぐ。
    private readonly object _backSocketGate = new();
    private long _forwarded;
    private long _dropped;

    private LossyUdpRelay(UdpClient front, IPEndPoint target, double lossRatio, int oneWayLatencyMs)
    {
        _front = front;
        _target = target;
        _lossRatio = lossRatio;
        _oneWayLatencyMs = oneWayLatencyMs;
    }

    /// <summary>Bot が接続する側のポート。</summary>
    public int Port { get; private init; }

    /// <summary>中継したデータグラム数。</summary>
    public long Forwarded => Interlocked.Read(ref _forwarded);

    /// <summary>意図的に落としたデータグラム数。</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// 中継を開始します。
    /// </summary>
    /// <param name="targetPort">転送先（Gateway）の UDP ポート。</param>
    /// <param name="lossPercent">片方向あたりの損失率（%）。</param>
    /// <param name="oneWayLatencyMs">片方向あたりの追加遅延（ミリ秒）。</param>
    /// <returns>開始した中継。</returns>
    public static LossyUdpRelay Start(int targetPort, double lossPercent, int oneWayLatencyMs)
        => Start(listenPort: 0, targetPort, lossPercent, oneWayLatencyMs);

    /// <summary>指定 port で待受する relay を開始します。外部の実 Client harness が接続先を固定できるようにします。</summary>
    internal static LossyUdpRelay Start(int listenPort, int targetPort, double lossPercent, int oneWayLatencyMs)
    {
        if (listenPort < 0 || listenPort > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(listenPort));
        if (targetPort <= 0 || targetPort > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(targetPort));
        if (lossPercent < 0 || lossPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(lossPercent));
        if (oneWayLatencyMs < 0)
            throw new ArgumentOutOfRangeException(nameof(oneWayLatencyMs));

        var front = new UdpClient(new IPEndPoint(IPAddress.Loopback, listenPort));
        var relay = new LossyUdpRelay(
            front,
            new IPEndPoint(IPAddress.Loopback, targetPort),
            lossPercent / 100.0,
            oneWayLatencyMs)
        {
            Port = ((IPEndPoint)front.Client.LocalEndPoint!).Port,
        };

        _ = relay.PumpFrontAsync();
        return relay;
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _front.Dispose();
        foreach (UdpClient back in _backSockets.Values)
            back.Dispose();

        _cancellation.Dispose();
    }

    /// <summary>Bot → Gateway の向きを中継します。</summary>
    /// <returns>停止まで走る Task。</returns>
    private async Task PumpFrontAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _front.ReceiveAsync(_cancellation.Token);
            }
            catch (Exception)
            {
                return;
            }

            // Bot ごとに後段ソケットを 1 本持つ。Gateway から見た送信元が Bot ごとに
            // 別ポートになるので、Gateway 側は「別のクライアント」として正しく扱える。
            UdpClient back;
            lock (_backSocketGate)
                back = _backSockets.GetOrAdd(received.RemoteEndPoint, CreateBackSocket);

            _ = ForwardAsync(back, _target, received.Buffer);
        }
    }

    /// <summary>
    /// すべての Bot の後段ソケットを作り直します。Gateway から見ると、同じ接続のパケットが
    /// 突然別の送信元アドレスから届くことになる — NAT のマッピングが更新されたとき
    /// （携帯回線と Wi-Fi の切り替えなど）に実際に起きることと同じ形。
    ///
    /// Gateway 側が <c>AllowPeerAddressChange</c> でこれを同じクライアントだと見分けられれば
    /// セッションは続き、見分けられなければタイムアウトで切れる。
    /// </summary>
    /// <returns>作り直した本数。</returns>
    public int RebindClientSockets()
    {
        int rebound = 0;
        lock (_backSocketGate)
        {
            foreach (IPEndPoint clientEndPoint in _backSockets.Keys.ToArray())
            {
                if (!_backSockets.TryRemove(clientEndPoint, out UdpClient? previous))
                    continue;

                // 先に捨てる。PumpBackAsync はここで例外を受けて終わる。
                previous.Dispose();
                _backSockets[clientEndPoint] = CreateBackSocket(clientEndPoint);
                rebound++;
            }
        }

        return rebound;
    }

    /// <summary>Bot 1 体分の後段ソケットを作り、戻り方向の中継を始めます。</summary>
    /// <param name="clientEndPoint">Bot の endpoint。</param>
    /// <returns>後段ソケット。</returns>
    private UdpClient CreateBackSocket(IPEndPoint clientEndPoint)
    {
        var back = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = PumpBackAsync(back, clientEndPoint);
        return back;
    }

    /// <summary>Gateway → Bot の向きを中継します。</summary>
    /// <param name="back">後段ソケット。</param>
    /// <param name="clientEndPoint">戻し先の Bot。</param>
    /// <returns>停止まで走る Task。</returns>
    private async Task PumpBackAsync(UdpClient back, IPEndPoint clientEndPoint)
    {
        while (!_cancellation.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await back.ReceiveAsync(_cancellation.Token);
            }
            catch (Exception)
            {
                return;
            }

            _ = ForwardAsync(_front, clientEndPoint, received.Buffer);
        }
    }

    /// <summary>損失と遅延を適用して 1 データグラムを転送します。</summary>
    /// <param name="socket">送信に使うソケット。</param>
    /// <param name="destination">宛先。</param>
    /// <param name="datagram">中身。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task ForwardAsync(UdpClient socket, IPEndPoint destination, byte[] datagram)
    {
        if (_lossRatio > 0 && Random.Shared.NextDouble() < _lossRatio)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        try
        {
            if (_oneWayLatencyMs > 0)
                await Task.Delay(_oneWayLatencyMs, _cancellation.Token);

            await socket.SendAsync(datagram, destination, _cancellation.Token);
            Interlocked.Increment(ref _forwarded);
        }
        catch (Exception)
        {
            // 停止時とソケット閉塞時。測定の失敗として数える必要はない
            // （中継が止まる = 全 Bot が切断されるので、他の指標で必ず現れる）。
        }
    }
}
