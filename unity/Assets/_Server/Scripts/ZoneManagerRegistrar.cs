using System.Collections;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using UnityEngine;
using Zone.ZoneManager.V1;

/// <summary>
/// 起動時に自サーバーをZoneManagerServerへgRPCで登録し、
/// 定期的にプレイヤー数などのステータスを送信する。
/// Server と同じGameObjectにアタッチして使う。
/// </summary>
public class ZoneManagerRegistrar : MonoBehaviour
{
    [SerializeField] private string zoneManagerAddress = "http://localhost:7060";
    [SerializeField] private string zoneName           = "Zone_Default";
    [SerializeField] private int    listenPort         = 10000;
    [SerializeField] private float  statusIntervalSec  = 5f;

    // NAT / SSH トンネル越しに ZoneManager へ登録する場合、gRPC の接続元 IP（トンネル終端の
    // 内部アドレスなど）は Gateway から到達できないことがある。その場合はここで
    // Gateway から到達可能な公開アドレスを明示申告する。空なら従来通り ZoneManager が
    // 接続元 IP をそのまま使う。
    private string _advertiseHost = "";

    /// <summary>ZoneManagerから払い出されたゾーンID。登録成功後に設定される。</summary>
    public string ZoneId { get; private set; }
    /// <summary>ZoneManager が登録ごとに発行する、durable outbox の fencing 用世代。</summary>
    public long ZoneGeneration { get; private set; }
    public string ZoneName => zoneName;

    /// <summary>
    /// 解決済みの ZoneManager 接続先（環境変数・起動引数の上書き後）。
    /// ZoneDrainController が drain 状態 HTTP をポーリングする際に参照する。
    /// Start での上書き適用後に確定する。
    /// </summary>
    public string ZoneManagerAddress => zoneManagerAddress;

    private Server _server;
    private GatewayConnector _gatewayConnector;

    // ハートビートは前回の RPC 完了を待たずに発火するため、
    // 応答遅延時に登録・状態送信が多重実行されないようガードする。
    private bool _rpcInFlight;
    private long _nextSnapshotSequence;
    private readonly List<string> _activeSessionIds = new();

    /// <summary>
    /// 起動引数で公開ポートとゾーン名を確定し、登録成功後だけ定期ハートビートを開始します。
    /// </summary>
    private async void Start()
    {
        _server = GetComponent<Server>();
        _gatewayConnector = GetComponent<GatewayConnector>();

        // 同一ホストで複数ゾーンを動かせるよう、起動引数でポート / ゾーン名を上書きできる。
        listenPort = LaunchArgs.GetInt("-zonePort", listenPort);
        zoneName   = LaunchArgs.GetString("-zoneName", zoneName);

        // コンテナ運用（Docker / Kubernetes）向け：環境変数 → 起動引数の順で ZoneManager の接続先を上書きできる。
        var envAddress = System.Environment.GetEnvironmentVariable("ZONEMANAGER_ADDRESS");
        if (!string.IsNullOrEmpty(envAddress))
            zoneManagerAddress = envAddress;
        zoneManagerAddress = LaunchArgs.GetString("-zoneManagerAddress", zoneManagerAddress);

        // 同じく環境変数 → 起動引数の順で、Gateway から到達可能な公開アドレスを上書きできる。
        var envAdvertiseHost = System.Environment.GetEnvironmentVariable("ZONE_ADVERTISE_HOST");
        if (!string.IsNullOrEmpty(envAdvertiseHost))
            _advertiseHost = envAdvertiseHost;
        _advertiseHost = LaunchArgs.GetString("-zoneAdvertiseHost", _advertiseHost);

        await RegisterAsync(zoneName, listenPort);

        // 登録の成否に関わらずハートビートを開始する。
        // 未登録（ZoneManager 未起動・再起動による登録消失）の間は、ハートビート周期で再登録を試みる。
        StartCoroutine(StatusHeartbeatCoroutine());
    }

    /// <summary>
    /// gRPC-Web チャンネルを作成する。
    /// </summary>
    /// <param name="address">address。</param>
    /// <returns>処理結果。</returns>
    private static GrpcChannel CreateChannel(string address)
    {
        // GrpcChannel は既定でリクエストを HTTP/2 にするため、HTTP/1.1 に上書きして gRPC-Web で接続する。
        var handler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler());
        return GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = handler,
            HttpVersion = System.Net.HttpVersion.Version11,
        });
    }

    /// <summary>
    /// ZoneManager へ公開名とポートを申告し、成功時に後続の状態更新で使うゾーン ID を保存します。
    /// </summary>
    /// <param name="name">name。</param>
    /// <param name="port">port。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task RegisterAsync(string name, int port)
    {
        int runtimeZoneId = _gatewayConnector != null ? _gatewayConnector.ZoneIntId : 0;
        if (runtimeZoneId is < 1 or > 255)
        {
            Debug.LogError($"[ZoneManagerRegistrar] Resolved runtime ZoneId is invalid: {runtimeZoneId}.");
            return;
        }

        try
        {
            using var channel = CreateChannel(zoneManagerAddress);
            var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(channel);

            var request = new RegisterRequest { ZoneName = name, Port = port, RuntimeZoneId = runtimeZoneId };
            if (!string.IsNullOrEmpty(_advertiseHost))
                request.AdvertiseHost = _advertiseHost;

            // 接続先が落ちている場合に RPC が滞留しないよう deadline を切る。
            var reply = await client.RegisterAsync(request, deadline: System.DateTime.UtcNow.AddSeconds(10));

            if (ApplyRegistration(reply))
            {
                Debug.Log($"[ZoneManagerRegistrar] Registered: zoneId={ZoneId}, runtimeZoneId={runtimeZoneId}, zoneName={name}, port={port}"
                    + (string.IsNullOrEmpty(_advertiseHost) ? "" : $", advertiseHost={_advertiseHost}"));
            }
            else
            {
                if (reply.Success) Debug.LogError("[ZoneManagerRegistrar] Registration reply omitted a valid zone generation.");
                else Debug.LogWarning("[ZoneManagerRegistrar] Registration rejected by ZoneManager.");
            }
        }
        catch (System.Exception ex)
        {
            Debug.LogError($"[ZoneManagerRegistrar] gRPC Register failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 設定間隔ごとに非同期状態送信を起動し、ゲームループを停止させずに生存通知を継続します。
    /// </summary>
    /// <returns>処理結果。</returns>
    private IEnumerator StatusHeartbeatCoroutine()
    {
        while (true)
        {
            yield return new WaitForSeconds(statusIntervalSec);
            _ = SendStatusAsync();
        }
    }

    /// <summary>
    /// プレウォームを除いた実プレイヤー数を zone-id メタデータ付きで送信し、登録済みインスタンスを一意に更新します。
    /// </summary>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task SendStatusAsync()
    {
        // 前回の登録 / 状態送信がまだ完了していなければ多重実行しない。
        if (_rpcInFlight) return;
        _rpcInFlight = true;

        try
        {
            // 未登録なら状態送信の代わりに登録を試みる（起動競合や ZoneManager 再起動からの回復経路）。
            if (string.IsNullOrEmpty(ZoneId))
            {
                await RegisterAsync(zoneName, listenPort);
                return;
            }

            // 人数と同一瞬間のセッション集合を送る。これにより、別プレイヤーによる人数増加を
            // admission の席消費へ誤帰属せず、20 人上限を保てる。
            _activeSessionIds.Clear();
            _gatewayConnector?.CopyActiveSessionIdsTo(_activeSessionIds);
            int playerCount = _activeSessionIds.Count;

            using var channel = CreateChannel(zoneManagerAddress);
            var client = new ZoneAndZoneManager.ZoneAndZoneManagerClient(channel);

            // 同一ホストで複数ゾーンを動かしても正しく識別されるよう、zone-id をメタデータで送る。
            var headers = new Grpc.Core.Metadata { { "zone-id", ZoneId } };
            var reply = await client.UpdateStatusAsync(BuildStatusRequest(playerCount), headers,
                deadline: System.DateTime.UtcNow.AddSeconds(5));

            // ZoneManager 側で登録が消えている（再起動など）と拒否されるため、
            // 次のハートビートで再登録できるよう ZoneId を破棄する。
            if (!reply.Accepted)
            {
                Debug.LogWarning("[ZoneManagerRegistrar] UpdateStatus rejected. Re-registering on next heartbeat.");
                ClearRegistration();
            }
        }
        catch (System.Exception ex)
        {
            Debug.LogWarning($"[ZoneManagerRegistrar] UpdateStatus failed: {ex.Message}");
        }
        finally
        {
            _rpcInFlight = false;
        }
    }

    private UpdateStatusRequest BuildStatusRequest(int playerCount)
    {
        // 状態 snapshot 番号は登録ごとに 0 から単調増加し、実体として数えた session をそのまま同梱する。
        var request = new UpdateStatusRequest
        {
            PlayerCount = playerCount,
            ZoneGeneration = ZoneGeneration,
            SnapshotSequence = ++_nextSnapshotSequence,
        };
        request.ActiveSessionIds.Add(_activeSessionIds);
        return request;
    }

    private bool ApplyRegistration(RegisterReply reply)
    {
        if (reply == null || !reply.Success || string.IsNullOrWhiteSpace(reply.ZoneId) || reply.ZoneGeneration <= 0)
        {
            if (reply != null && reply.Success) ClearRegistration();
            return false;
        }
        ZoneId = reply.ZoneId;
        ZoneGeneration = reply.ZoneGeneration;
        _nextSnapshotSequence = 0;
        return true;
    }

    private void ClearRegistration()
    {
        ZoneId = null;
        ZoneGeneration = 0;
        _nextSnapshotSequence = 0;
    }
}
