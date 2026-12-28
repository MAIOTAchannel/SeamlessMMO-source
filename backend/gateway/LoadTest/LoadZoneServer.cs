using System.Net.Http;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using LiteNetLib;
using LiteNetLib.Utils;
using Zone.ZoneManager.V1;

namespace Seamless.LoadTest;

/// <summary>
/// 負荷試験用のゾーンサーバー代役。
///
/// E2ETests の FakeZoneServer と同じ登録手順を踏んだうえで、ゲームプレイチャンネルに
/// 届いた計測用パケットを送信元セッションへそのまま返す。これにより
/// Client → Gateway → Zone → Gateway → Client の往復（8.5 の relay RTT）を実測できる。
///
/// Unity のゾーンサーバーは x86_64 専用ビルドで、シミュレーション負荷も別物である。
/// ここで測れるのは Gateway の中継性能であって、ゾーンの tick 性能ではない。
/// </summary>
internal sealed class LoadZoneServer : IDisposable
{
    /// <summary>GatewayServer.NetChannels と同じ値。</summary>
    private const byte GameplayChannel = 0;
    private const byte ControlChannel = 1;
    private const byte MovementSnapshotChannel = 2;
    private const byte ChannelCount = 3;

    private readonly NetManager _net;
    private readonly NetPacketProcessor _processor = new();
    private readonly NetDataWriter _writer = new();
    private readonly object _writerGate = new();
    private readonly string _connectionKey;
    private readonly string _serverSecret;
    private readonly CancellationTokenSource _pumpCancellation = new();
    private readonly Task _pump;
    private GrpcChannel? _zoneManagerChannel;
    private Task? _heartbeat;

    // このゾーンが権威を持っているセッション。ClientJoin で入り、ClientLeave で出る。
    // 転送を要求できるのは権威ゾーンだけ（Gateway が session.ZonePeer で検査する）なので、
    // 転送シナリオではここから対象を選ぶ。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _sessions = new();
    private LoadTransferTracker? _transferTracker;

    private volatile NetPeer? _gatewayPeer;
    private int _joinCount;
    private int _leaveCount;
    private long _echoedPackets;
    private long _echoedBytes;

    private LoadZoneServer(NetManager net, string connectionKey, string serverSecret, int zoneIntId, string zoneName)
    {
        _net = net;
        _connectionKey = connectionKey;
        _serverSecret = serverSecret;
        ZoneIntId = zoneIntId;
        ZoneName = zoneName;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>待ち受けている UDP ポート。</summary>
    public int Port { get; private init; }

    /// <summary>Gateway へ名乗る整数ゾーン ID。</summary>
    public int ZoneIntId { get; }

    /// <summary>ゾーン名。</summary>
    public string ZoneName { get; }

    /// <summary>ZoneManager が発行したゾーン ID。</summary>
    public string ZoneManagerId { get; private set; } = string.Empty;

    /// <summary>Gateway から通知された参加数。</summary>
    public int JoinCount => Volatile.Read(ref _joinCount);

    /// <summary>Gateway から通知された離脱数。</summary>
    public int LeaveCount => Volatile.Read(ref _leaveCount);

    /// <summary>このゾーンが権威を持っているセッション数。</summary>
    public int SessionCount => _sessions.Count;

    /// <summary>
    /// ゾーン転送の追跡先を設定します。設定されている間だけ、転送の完了（ClientLeave）を記録します。
    /// </summary>
    /// <param name="tracker">追跡先。</param>
    public void AttachTransferTracker(LoadTransferTracker tracker) => _transferTracker = tracker;

    /// <summary>
    /// このゾーンにいるセッションのうち何件かを、指定ゾーンへ転送するよう Gateway へ要求します。
    /// 本物のゾーンが境界通過を検出して送るのと同じパケットを使う。
    /// </summary>
    /// <param name="maxCount">1 回に要求する上限。</param>
    /// <param name="targetZoneName">転送先のゾーン名。</param>
    /// <returns>実際に要求した件数。</returns>
    public int RequestTransfers(int maxCount, string targetZoneName)
    {
        NetPeer? gateway = _gatewayPeer;
        LoadTransferTracker? tracker = _transferTracker;
        if (gateway == null || tracker == null || maxCount <= 0)
            return 0;

        var requested = 0;
        foreach (string sessionId in _sessions.Keys)
        {
            if (requested >= maxCount)
                break;

            if (!tracker.TryBegin(sessionId))
                continue;

            Send(gateway, new ZoneTransferRequestPacket
            {
                SessionId = sessionId,
                TargetZoneName = targetZoneName,
            });
            requested++;
        }

        return requested;
    }

    /// <summary>折り返したゲームプレイパケット数。</summary>
    public long EchoedPackets => Interlocked.Read(ref _echoedPackets);

    /// <summary>折り返したゲームプレイパケットの累計バイト数（ペイロードのみ）。</summary>
    public long EchoedBytes => Interlocked.Read(ref _echoedBytes);

    /// <summary>
    /// ゾーン代役を起動し、ZoneManager へ登録します。
    /// </summary>
    /// <param name="zoneManagerAddress">ZoneManager の HTTP アドレス。</param>
    /// <param name="connectionKey">LiteNetLib の接続キー。</param>
    /// <param name="serverSecret">Gateway と共有するサーバー間シークレット。</param>
    /// <param name="zoneName">ゾーン名。</param>
    /// <param name="zoneIntId">整数ゾーン ID。ゾーン間で一意にする。</param>
    /// <returns>起動したゾーン代役。</returns>
    public static LoadZoneServer Start(
        string zoneManagerAddress,
        string connectionKey,
        string serverSecret,
        string zoneName,
        int zoneIntId)
    {
        var listener = new EventBasedNetListener();
        var net = new NetManager(listener)
        {
            ChannelsCount = ChannelCount,

            // 負荷時に受信キューが詰まると測定値が歪むため、既定より広く取る。
            UpdateTime = 1,
        };

        int port = Seamless.E2ETests.TestPaths.FreeUdpPort();
        if (!net.Start(port))
            throw new InvalidOperationException($"ゾーン代役が UDP {port} を開けませんでした。");

        var zone = new LoadZoneServer(net, connectionKey, serverSecret, zoneIntId, zoneName) { Port = port };
        zone.Wire(listener);
        zone.RegisterWithZoneManager(zoneManagerAddress);

        // 登録しただけでは TTL（既定 15 秒）で候補から外れ、以降のログインが
        // "No available zone." で弾かれる。本物のゾーンと同じ 5 秒周期で生存を送り続ける。
        zone._heartbeat = Task.Run(zone.SendHeartbeatsAsync);
        return zone;
    }

    public void Dispose()
    {
        _pumpCancellation.Cancel();
        try
        {
            _pump.Wait(TimeSpan.FromSeconds(2));
            _heartbeat?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 停止時の競合は測定結果に影響しない。
        }

        _net.Stop();
        _zoneManagerChannel?.Dispose();
        _pumpCancellation.Dispose();
    }

    /// <summary>
    /// ZoneManager へ生存と人数を送り続けます。人数は Gateway から通知された参加数から離脱数を引いた値。
    /// </summary>
    /// <returns>停止まで走る Task。</returns>
    private async Task SendHeartbeatsAsync()
    {
        if (_zoneManagerChannel == null)
            return;

        var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(_zoneManagerChannel);

        while (!_pumpCancellation.IsCancellationRequested)
        {
            try
            {
                // ZoneManager が再起動すると registry は空になり、こちらの zone-id は未知になる。
                // その場合 UpdateStatus は Accepted=false を返す（ZoneManagerServer.cs の
                // 「Re-registration required」）。本物の ZoneServer は ZoneId を捨てて次の周期で
                // 登録し直す（ZoneManagerRegistrar.SendStatusAsync）。代役も同じ挙動にしないと、
                // 古い ID で送り続けて永久に登録が戻らず、--fault zonemanager-restart が
                // 「復旧」ではなく「registry が空のまま続く様子」を測ることになる。
                //
                // metadata はループの中で組む。再登録で ZoneManagerId が変わるため、
                // ループ外で 1 回だけ作ると古い ID を送り続けてしまう。
                if (ZoneManagerId.Length == 0)
                {
                    RegisterWithZoneManager();
                }
                else
                {
                    UpdateStatusReply reply = await client.UpdateStatusAsync(
                        new UpdateStatusRequest { PlayerCount = Math.Max(0, JoinCount - LeaveCount) },
                        new Metadata { { "zone-id", ZoneManagerId } },
                        cancellationToken: _pumpCancellation.Token);

                    if (!reply.Accepted)
                    {
                        Console.WriteLine(
                            $"  [ゾーン代役 {ZoneName}] UpdateStatus が拒否されました。次の周期で登録し直します。");
                        ZoneManagerId = string.Empty;
                    }
                }
            }
            catch (Exception)
            {
                // 一時的な失敗で負荷試験を止めない。次の周期で送り直す。
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _pumpCancellation.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>受信ハンドラを結線します。</summary>
    /// <param name="listener">対象リスナー。</param>
    private void Wire(EventBasedNetListener listener)
    {
        _processor.SubscribeReusable<GatewayHelloPacket, NetPeer>(OnGatewayHello);
        _processor.SubscribeReusable<ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        _processor.SubscribeReusable<ClientJoinPacket, NetPeer>((packet, peer) =>
        {
            Interlocked.Increment(ref _joinCount);

            // プレウォームはまだ権威ではないので在席には数えない（転送要求の対象にもしない）。
            if (!packet.IsPrewarm)
                _sessions[packet.SessionId] = packet.TransferSequence;

            // 本物のゾーンと同じく、転送時は受け入れ準備完了を返す。
            if (packet.IsZoneTransfer && !packet.IsPrewarm)
            {
                Send(peer, new TransferReadyPacket
                {
                    SessionId = packet.SessionId,
                    TransferSequence = packet.TransferSequence,
                });
            }
        });
        _processor.SubscribeReusable<ClientLeavePacket, NetPeer>((packet, _) =>
        {
            Interlocked.Increment(ref _leaveCount);
            _sessions.TryRemove(packet.SessionId, out int _);

            // 転送の完了点。Gateway はリレー先を新ゾーンへ切り替えた "後" に、
            // 転送元へ IsZoneTransfer 付きの離脱通知を送る。
            if (packet.IsZoneTransfer)
                _transferTracker?.Complete(packet.SessionId);
        });

        listener.ConnectionRequestEvent += request => request.AcceptIfKey(_connectionKey);
        listener.PeerConnectedEvent += peer => _gatewayPeer = peer;
        listener.PeerDisconnectedEvent += (peer, _) =>
        {
            if (_gatewayPeer == peer)
                _gatewayPeer = null;
        };
        listener.NetworkReceiveEvent += (fromPeer, reader, channel, _) =>
        {
            try
            {
                if (channel == ControlChannel)
                    _processor.ReadAllPackets(reader, fromPeer);
                else if (channel == MovementSnapshotChannel)
                    EchoProbe(fromPeer, reader);
            }
            catch (Exception)
            {
                // 想定外のパケットで測定を止めない。
            }
            finally
            {
                reader.Recycle();
            }
        };
    }

    /// <summary>
    /// 計測用パケットを送信元セッションへ折り返します。
    /// Gateway は TargetedMovementSnapshotPacket の SessionId で宛先を決めるため、Bot が自分で書いた
    /// セッション ID をそのまま読み返して使う。
    /// </summary>
    /// <param name="fromPeer">送信元（Gateway）。</param>
    /// <param name="reader">受信データ。</param>
    private void EchoProbe(NetPeer fromPeer, NetPacketReader reader)
    {
        byte[] payload = reader.GetRemainingBytes();
        if (payload.Length == 0 || payload[0] != LoadProbe.Marker)
            return;

        if (!LoadProbe.TryReadSessionId(payload, out string sessionId))
            return;

        if (!_sessions.TryGetValue(sessionId, out int transferSequence))
            return;

        SendMovementSnapshot(fromPeer, new TargetedMovementSnapshotPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            Payload = payload,
        });
        Interlocked.Increment(ref _echoedPackets);
        Interlocked.Add(ref _echoedBytes, payload.Length);
    }

    /// <summary>Gateway の名乗りに登録で応答します。</summary>
    /// <param name="packet">受け取った名乗り。</param>
    /// <param name="peer">Gateway の peer。</param>
    private void OnGatewayHello(GatewayHelloPacket packet, NetPeer peer)
    {
        if (!string.Equals(packet.ServerSecret, _serverSecret, StringComparison.Ordinal))
            return;

        Send(peer, new ZoneRegisterPacket
        {
            ZoneId = ZoneIntId,
            ZoneManagerId = ZoneManagerId,
            ZoneName = ZoneName,
            ServerSecret = _serverSecret,
        });
    }

    /// <summary>ZoneManager へ自己登録します。</summary>
    /// <param name="zoneManagerAddress">ZoneManager の HTTP アドレス。</param>
    private void RegisterWithZoneManager(string zoneManagerAddress)
    {
        GrpcChannel channel = GrpcChannel.ForAddress(zoneManagerAddress, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        });

        // heartbeat で使い回すため、ここで閉じない。破棄は Dispose に任せる。
        _zoneManagerChannel = channel;
        RegisterWithZoneManager();
    }

    /// <summary>
    /// 既存の channel で登録し直します。ZoneManager 再起動後の復帰に使います。
    /// </summary>
    private void RegisterWithZoneManager()
    {
        if (_zoneManagerChannel == null)
            return;

        var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(_zoneManagerChannel);
        RegisterReply reply = client.Register(new RegisterRequest { ZoneName = ZoneName, Port = Port });
        if (!reply.Success)
            throw new InvalidOperationException($"ZoneManager へのゾーン登録に失敗しました: {ZoneName}");

        ZoneManagerId = reply.ZoneId;
    }

    /// <summary>制御チャンネルへパケットを送ります。</summary>
    /// <typeparam name="T">パケット型。</typeparam>
    /// <param name="peer">送信先。</param>
    /// <param name="packet">送るパケット。</param>
    private void Send<T>(NetPeer peer, T packet) where T : class, new()
    {
        // 折り返しは受信スレッドから呼ばれるため、writer は共有しない。
        lock (_writerGate)
        {
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
        }
    }

    /// <summary>movement snapshot ラッパーを専用チャンネルへ Sequenced（非信頼・最新値優先）で送ります。</summary>
    private void SendMovementSnapshot(NetPeer peer, TargetedMovementSnapshotPacket packet)
    {
        lock (_writerGate)
        {
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, MovementSnapshotChannel, DeliveryMethod.Sequenced);
        }
    }

    /// <summary>受信ループ。</summary>
    /// <returns>停止まで走る Task。</returns>
    private async Task PumpAsync()
    {
        while (!_pumpCancellation.IsCancellationRequested)
        {
            _net.PollEvents();
            try
            {
                // 5ms 間隔だと、測定装置由来の遅延が relay RTT へ最大 5ms 乗る。
                // p95 は 120ms しきい値の ±3ms で判定が反転するため無視できない。
                // LoadBot 側の受信ループと同じ 1ms に合わせる。
                // OS のタイマー粒度より細かくはならないので、残る粒度は README の
                // 「このハーネスで測れないもの」に記載してある。
                await Task.Delay(1, _pumpCancellation.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }
}
