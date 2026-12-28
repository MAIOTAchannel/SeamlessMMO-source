using System.Net.Http;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using LiteNetLib;
using LiteNetLib.Utils;
using Zone.ZoneManager.V1;

namespace Seamless.E2ETests;

/// <summary>
/// 正しい接続キーで繋がりながら、ゾーン登録では別のシークレットを出す偽ゾーン
/// （docs/system-gap-analysis.md 3.1 の「不正な Zone 登録を拒否する」検証用）。
///
/// Gateway 側は否認応答を返したうえで接続を切るはずなので、そのどちらかを観測できれば通る。
/// </summary>
internal sealed class MismatchedZone : IDisposable
{
    /// <summary>GatewayServer.NetChannels と同じ値。</summary>
    private const byte ControlChannel = 1;
    private const byte ChannelCount = 3;

    private readonly NetManager _net;
    private readonly NetPacketProcessor _processor = new();
    private readonly NetDataWriter _writer = new();
    private readonly CancellationTokenSource _pumpCancellation = new();
    private readonly Task _pump;

    private volatile bool _rejected;
    private volatile bool _disconnected;
    private volatile bool _everConnected;

    private MismatchedZone(NetManager net)
    {
        _net = net;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>
    /// 偽ゾーンを起動し、ZoneManager へ登録します。
    /// </summary>
    /// <param name="cluster">対象クラスタ。</param>
    /// <returns>起動した偽ゾーン。</returns>
    public static MismatchedZone Start(TestCluster cluster)
    {
        var listener = new EventBasedNetListener();
        var net = new NetManager(listener) { ChannelsCount = ChannelCount };

        int port = TestPaths.StartNetManagerOnFreeUdpPort(net);

        var zone = new MismatchedZone(net);
        string zoneManagerId = RegisterWithZoneManager(cluster.ZoneManagerAddress, port);

        zone._processor.SubscribeReusable<GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            // 接続キーは正しいので繋がるが、登録には通らないシークレットを出す。
            zone.Send(peer, new ZoneRegister4Packet
            {
                ZoneId = 200,
                ZoneManagerId = zoneManagerId,
                ZoneName = "Zone_Default",
                ServerSecret = "definitely-not-the-server-secret",
            });
        });
        zone._processor.SubscribeReusable<ZoneRegisterAckPacket, NetPeer>((packet, _) =>
        {
            if (!packet.Accepted)
                zone._rejected = true;
        });

        listener.ConnectionRequestEvent += request => request.AcceptIfKey(cluster.ConnectionKey);
        listener.PeerConnectedEvent += _ => zone._everConnected = true;
        listener.PeerDisconnectedEvent += (_, _) => zone._disconnected = true;
        listener.NetworkReceiveEvent += (fromPeer, reader, channel, _) =>
        {
            try
            {
                if (channel == ControlChannel)
                    zone._processor.ReadAllPackets(reader, fromPeer);
            }
            catch (Exception)
            {
                // 未知のパケットは無視する。
            }
            finally
            {
                reader.Recycle();
            }
        };

        return zone;
    }

    /// <summary>
    /// 否認応答または切断のどちらかを観測するまで待ちます。
    /// </summary>
    /// <param name="timeout">上限時間。</param>
    /// <returns>観測できたら <c>true</c>。</returns>
    public bool WaitForRejectionOrDisconnect(TimeSpan timeout)
        => TestGameClient.WaitFor(() => _rejected || (_everConnected && _disconnected), timeout);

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

    private static string RegisterWithZoneManager(string zoneManagerAddress, int port)
    {
        using GrpcChannel channel = GrpcChannel.ForAddress(zoneManagerAddress, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
        });

        var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(channel);
        RegisterReply reply = client.Register(new RegisterRequest { ZoneName = "Zone_Default", Port = port, RuntimeZoneId = 200 });
        if (!reply.Success)
            throw new InvalidOperationException("ZoneManager へのゾーン登録に失敗しました。");

        return reply.ZoneId;
    }

    private void Send<T>(NetPeer peer, T packet) where T : class, new()
    {
        _writer.Reset();
        _processor.Write(_writer, packet);
        peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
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
