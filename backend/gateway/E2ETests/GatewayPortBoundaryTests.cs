using LiteNetLib;
using LiteNetLib.Utils;

namespace Seamless.E2ETests;

/// <summary>
/// クライアント用ポートとゾーン用ポートの境界（docs/system-gap-analysis.md 3.1）。
///
/// Gateway は公開する UDP ポート（クライアント用）と、ゾーンサーバーへ発信する
/// 内部 UDP ポートを分けている。ここでは「片方の口でもう片方の役をやろうとしても通らない」
/// ことを、シークレットと接続キーを正しく知っている相手で確かめる。
/// </summary>
public sealed class GatewayPortBoundaryTests : IDisposable
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(15));

    /// <summary>GatewayServer.NetChannels と同じ値。</summary>
    private const byte ControlChannel = 1;
    private const byte ChannelCount = 3;

    private readonly TestCluster _cluster;

    public GatewayPortBoundaryTests()
    {
        _cluster = TestCluster.Start();
    }

    public void Dispose() => _cluster.Dispose();

    [Fact]
    public void TheGatewayListensOnSeparatePortsForClientsAndZones()
    {
        _cluster.Gateway.WaitForOutput(
            $"Gateway listening on UDP {_cluster.GatewayUdpPort} (clients) / UDP {_cluster.GatewayZoneUdpPort} (zones)",
            Timeout);

        Assert.NotEqual(_cluster.GatewayUdpPort, _cluster.GatewayZoneUdpPort);
    }

    /// <summary>
    /// 正しい接続キーとサーバー間シークレットを持っていても、クライアント用ポートからは
    /// ゾーンを名乗れない。シークレットが漏れたときの被害を口の分離で抑えるための境界。
    /// </summary>
    [Fact]
    public void ZoneRegistrationOnTheClientPortIsRefused()
    {
        using var impostor = new RawPeer(ChannelCount);
        Assert.True(impostor.Connect("127.0.0.1", _cluster.GatewayUdpPort, _cluster.ConnectionKey, Timeout),
            $"クライアント用ポートへ接続できませんでした。{Environment.NewLine}{_cluster.DumpAll()}");

        impostor.Send(new ZoneRegister4Packet
        {
            ZoneId = 99,
            ZoneManagerId = "impostor",
            ZoneName = "Zone_Default",
            ServerSecret = _cluster.ServerSecret,   // 正しいシークレットでも通らないことを見る
        });

        Assert.True(impostor.WaitForDisconnect(Timeout),
            $"クライアント用ポートからのゾーン登録が切断されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
        Assert.False(impostor.ReceivedAcceptedZoneRegistration,
            "クライアント用ポートからのゾーン登録が受理されました。");

        _cluster.Gateway.WaitForOutput("Rejected zone registration on the client port", Timeout);
    }

    /// <summary>
    /// ゾーン用ポートは Gateway からの発信専用。接続キーを知っていても着信は受けない。
    /// </summary>
    [Fact]
    public void InboundConnectionsToTheZonePortAreRefused()
    {
        using var impostor = new RawPeer(ChannelCount);

        Assert.False(
            impostor.Connect("127.0.0.1", _cluster.GatewayZoneUdpPort, _cluster.ConnectionKey, TestTimeouts.Scaled(TimeSpan.FromSeconds(5))),
            $"ゾーン用ポートへの着信が受理されました。{Environment.NewLine}{_cluster.DumpAll()}");
        Assert.True(impostor.WaitForDisconnectReason(DisconnectReason.ConnectionRejected, Timeout),
            $"ゾーン用ポートへの着信が明示的な LiteNetLib 接続拒否として返されませんでした。実際の理由={impostor.DisconnectReason}.{Environment.NewLine}{_cluster.DumpAll()}");
    }

    /// <summary>
    /// 制御パケットを自前で組み立てて送るだけの、役を持たない peer。
    /// FakeZoneServer / TestGameClient はそれぞれの役を演じるが、こちらは境界の検証専用。
    /// </summary>
    private sealed class RawPeer : IDisposable
    {
        private readonly NetManager _net;
        private readonly NetPacketProcessor _processor = new();
        private readonly NetDataWriter _writer = new();
        private readonly CancellationTokenSource _pumpCancellation = new();
        private readonly Task _pump;

        private volatile NetPeer? _peer;
        private volatile bool _disconnected;
        private int _disconnectReason = -1;

        public RawPeer(byte channelCount)
        {
            var listener = new EventBasedNetListener();
            _net = new NetManager(listener) { ChannelsCount = channelCount };

            _processor.SubscribeReusable<ZoneRegisterAckPacket, NetPeer>((packet, _) =>
            {
                if (packet.Accepted)
                    ReceivedAcceptedZoneRegistration = true;
            });

            listener.PeerConnectedEvent += peer => _peer = peer;
            listener.PeerDisconnectedEvent += (_, disconnectInfo) =>
            {
                _peer = null;
                _disconnected = true;
                Volatile.Write(ref _disconnectReason, (int)disconnectInfo.Reason);
            };
            listener.NetworkReceiveEvent += (fromPeer, reader, channel, _) =>
            {
                try
                {
                    if (channel == ControlChannel)
                        _processor.ReadAllPackets(reader, fromPeer);
                }
                catch (Exception)
                {
                    // 購読していないパケットは無視する。
                }
                finally
                {
                    reader.Recycle();
                }
            };

            TestPaths.StartNetManager(_net);
            _pump = Task.Run(PumpAsync);
        }

        /// <summary>ゾーン登録が受理された応答を受け取ったか。</summary>
        public bool ReceivedAcceptedZoneRegistration { get; private set; }

        /// <summary>接続を試み、確立したかを返します。</summary>
        /// <param name="host">接続先ホスト。</param>
        /// <param name="port">接続先ポート。</param>
        /// <param name="connectionKey">接続キー。</param>
        /// <param name="timeout">上限時間。</param>
        /// <returns>確立したら <c>true</c>。</returns>
        public bool Connect(string host, int port, string connectionKey, TimeSpan timeout)
        {
            _net.Connect(host, port, connectionKey);
            return TestGameClient.WaitFor(() => _peer != null, timeout);
        }

        /// <summary>制御チャンネルへパケットを送ります。</summary>
        /// <typeparam name="T">パケット型。</typeparam>
        /// <param name="packet">送るパケット。</param>
        public void Send<T>(T packet) where T : class, new()
        {
            NetPeer peer = _peer ?? throw new InvalidOperationException("接続していません。");
            _writer.Reset();
            _processor.Write(_writer, packet);
            peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>相手から切断されるまで待ちます。</summary>
        /// <param name="timeout">上限時間。</param>
        /// <returns>切断されたら <c>true</c>。</returns>
        public bool WaitForDisconnect(TimeSpan timeout)
            => TestGameClient.WaitFor(() => _disconnected, timeout);

        public bool WaitForDisconnectReason(DisconnectReason reason, TimeSpan timeout)
            => TestGameClient.WaitFor(() => Volatile.Read(ref _disconnectReason) == (int)reason, timeout);

        public int DisconnectReason => Volatile.Read(ref _disconnectReason);

        public void Dispose()
        {
            _pumpCancellation.Cancel();
            try
            {
                _pump.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // 停止時の競合は無視する。
            }

            _net.Stop();
            _pumpCancellation.Dispose();
        }

        private async Task PumpAsync()
        {
            while (!_pumpCancellation.IsCancellationRequested)
            {
                _net.PollEvents();
                try
                {
                    await Task.Delay(10, _pumpCancellation.Token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
            }
        }
    }
}
