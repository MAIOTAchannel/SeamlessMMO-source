using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Seamless.E2ETests;

/// <summary>
/// UDP の送信元フローを一度選んだ Gateway へ固定して中継する最小のテスト用プロキシ。
///
/// UDP には接続という概念がないため、単一の上流ソケットで複数クライアントを中継すると Gateway
/// からの返答を元のクライアントへ戻せません。ここではクライアント endpoint ごとに上流ソケットを
/// 1 本作り、そのソケットに結び付いた返答だけを元 endpoint へ返します。これにより NAT / LB の
/// flow stickiness を、OS や外部ロードバランサーへ依存せず実プロセスE2Eで再現できます。
/// </summary>
internal sealed class StickyUdpProxy : IDisposable
{
    private sealed class Flow : IDisposable
    {
        public Flow(IPEndPoint clientEndpoint, int gatewayIndex, Socket upstream)
        {
            ClientEndpoint = clientEndpoint;
            GatewayIndex = gatewayIndex;
            Upstream = upstream;
        }

        public IPEndPoint ClientEndpoint { get; }
        public int GatewayIndex { get; }
        public Socket Upstream { get; }

        public void Dispose() => Upstream.Dispose();
    }

    private readonly Socket _listener;
    private readonly IPEndPoint[] _gatewayEndpoints;
    private readonly Func<IPEndPoint, int> _gatewaySelector;
    private readonly ConcurrentDictionary<string, Flow> _flows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _upstreamPumps = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _listenerPump;
    private int _disposeState;

    private StickyUdpProxy(IPEndPoint[] gatewayEndpoints, Func<IPEndPoint, int> gatewaySelector)
    {
        _gatewayEndpoints = gatewayEndpoints;
        _gatewaySelector = gatewaySelector;
        _listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        _listenerPump = Task.Run(ListenAsync);
    }

    public int Port { get; }

    /// <summary>クライアント endpoint ごとに固定された Gateway 番号のスナップショット。</summary>
    public IReadOnlyDictionary<string, int> FlowGatewayIndices
        => _flows.ToDictionary(pair => pair.Key, pair => pair.Value.GatewayIndex, StringComparer.Ordinal);

    public int FlowCount => _flows.Count;

    public static StickyUdpProxy Start(IReadOnlyList<int> gatewayPorts, Func<IPEndPoint, int>? gatewaySelector = null)
    {
        if (gatewayPorts.Count == 0)
            throw new ArgumentException("中継先 Gateway がありません。", nameof(gatewayPorts));

        IPEndPoint[] endpoints = gatewayPorts
            .Select(port => new IPEndPoint(IPAddress.Loopback, port))
            .ToArray();
        int nextGateway = -1;
        Func<IPEndPoint, int> selector = gatewaySelector
            ?? (_ => Interlocked.Increment(ref nextGateway) % endpoints.Length);
        return new StickyUdpProxy(endpoints, selector);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        _cancellation.Cancel();
        _listener.Dispose();
        foreach (Flow flow in _flows.Values)
            flow.Dispose();

        try
        {
            Task.WaitAll(_upstreamPumps.Values.Append(_listenerPump).ToArray(), TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Socket を閉じて停止するための ObjectDisposedException は期待どおり。
        }
        finally
        {
            _cancellation.Dispose();
        }
    }

    private async Task ListenAsync()
    {
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                byte[] bytes = new byte[65_535];
                SocketReceiveFromResult received = await _listener.ReceiveFromAsync(bytes, SocketFlags.None, any, _cancellation.Token);
                if (received.RemoteEndPoint is not IPEndPoint remote)
                    continue;

                IPEndPoint client = new IPEndPoint(remote.Address, remote.Port);
                string key = EndpointKey(client);
                Flow flow = _flows.GetOrAdd(key, _ => CreateFlow(client));
                await flow.Upstream.SendAsync(bytes.AsMemory(0, received.ReceivedBytes), SocketFlags.None, _cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose による停止。
        }
        catch (ObjectDisposedException) when (_cancellation.IsCancellationRequested)
        {
            // Dispose による停止。
        }
    }

    private Flow CreateFlow(IPEndPoint client)
    {
        int index = _gatewaySelector(client);
        if ((uint)index >= (uint)_gatewayEndpoints.Length)
            throw new InvalidOperationException($"Gateway selector が範囲外の index={index} を返しました。");

        var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        upstream.Connect(_gatewayEndpoints[index]);
        var flow = new Flow(client, index, upstream);
        string key = EndpointKey(client);
        _upstreamPumps[key] = Task.Run(() => PumpUpstreamAsync(flow));
        return flow;
    }

    private async Task PumpUpstreamAsync(Flow flow)
    {
        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                byte[] bytes = new byte[65_535];
                int length = await flow.Upstream.ReceiveAsync(bytes, SocketFlags.None, _cancellation.Token);
                await _listener.SendToAsync(bytes.AsMemory(0, length), SocketFlags.None, flow.ClientEndpoint, _cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose による停止。
        }
        catch (ObjectDisposedException) when (_cancellation.IsCancellationRequested)
        {
            // Dispose による停止。
        }
        catch (SocketException) when (_cancellation.IsCancellationRequested)
        {
            // Dispose による停止。
        }
    }

    private static string EndpointKey(IPEndPoint endpoint) => endpoint.Address + ":" + endpoint.Port;
}
