using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// デモ用に <see cref="BotClient"/>(偽 Player)を大量に生成するスポナー。
/// 空の GameObject にこのコンポーネントを 1 つ付けて再生するだけで、指定数のボットが
/// Gateway へ接続し、左右移動でゾーン境界を往復して実際のサーバー遷移を発生させ続けます。
///
/// 各ボットは独立した UDP 接続を張るため、Gateway 側の最大接続数(MaxConnections, 既定 100)と
/// Zone サーバーの処理負荷の範囲内で数を調整してください。
/// </summary>
public class BotSwarmSpawner : MonoBehaviour
{
    private const float ServerInputTimeoutSec = 0.2f;
    [Header("Swarm")]
    [Tooltip("生成する偽 Player の数。")]
    [SerializeField] private int botCount = 20;
    [Tooltip("接続集中を避けるための 1 体あたりの生成間隔(秒)。")]
    [SerializeField] private float spawnIntervalSec = 0.1f;

    [Header("Connection")]
    [SerializeField] private string gatewayHost = "192.168.0.71";
    [SerializeField] private int gatewayPort = 9050;
    [SerializeField] private string connectionKey = NetworkEndpointConfig.DevConnectionKey;
    [Tooltip("ユーザー ID の接頭辞。実際は \"Bot_0\", \"Bot_1\"... となります。")]
    [SerializeField] private string userIdPrefix = "Bot";
    [SerializeField] private int initialZoneId = 1;

    [Header("Patrol (world X ping-pong)")]
    [SerializeField] private float patrolMinX = -8f;
    [SerializeField] private float patrolMaxX = 8f;
    [Tooltip("各ボットの巡回範囲に与えるランダムなズレ(±この値)。0 で全員同じ範囲。")]
    [SerializeField] private float patrolRandomJitter = 1f;

    [Header("Spread (初期散開)")]
    [Tooltip("初期散開で Z 方向に移動する最大秒数。Bot ごとにランダムな秒数で +Z か -Z へ走り、散らばります。")]
    [SerializeField] private float spreadMaxSeconds = 1.5f;

    [Header("Logging")]
    [SerializeField] private bool enableVerboseBotLogging;

    [Header("Diagnostics")]
    [SerializeField] private bool enableDiagnostics;
    [Min(1f)]
    [SerializeField] private float diagnosticIntervalSec = 5f;

    private readonly List<BotClient> _bots = new();
    private float _frameTimeSum;
    private float _maxFrameTime;
    private float _lastDiagnosticTime;
    private int _frameCount;
    private int _inputTimeoutFrameCount;

    /// <summary>
    /// 指定間隔でボットを順次生成します。
    /// </summary>
    private IEnumerator Start()
    {
        // 接続先はスウォームを向ける環境ごとに変わるため、シーンではなく起動引数・環境変数で解決する
        // （docs/system-gap-analysis.md 4.1）。
        NetworkEndpointConfig.GatewayEndpoint gateway =
            NetworkEndpointConfig.ResolveGatewayEndpoint(gatewayHost, gatewayPort);
        gatewayHost = gateway.Host;
        gatewayPort = gateway.Port;
        connectionKey = NetworkEndpointConfig.ResolveConnectionKey(connectionKey);

        var wait = spawnIntervalSec > 0f ? new WaitForSeconds(spawnIntervalSec) : null;

        for (int i = 0; i < botCount; i++)
        {
            SpawnBot(i);
            if (wait != null)
                yield return wait;
        }

        Debug.Log($"[BotSwarmSpawner] Spawned {botCount} bots → {gatewayHost}:{gatewayPort}");
    }

    private void Update()
    {
        if (!enableDiagnostics)
            return;

        float frameTime = Time.unscaledDeltaTime;
        _frameTimeSum += frameTime;
        _maxFrameTime = Mathf.Max(_maxFrameTime, frameTime);
        _frameCount++;
        if (frameTime >= ServerInputTimeoutSec)
            _inputTimeoutFrameCount++;

        float now = Time.unscaledTime;
        if (now - _lastDiagnosticTime < diagnosticIntervalSec)
            return;

        int activeBotCount = 0;
        int readyBotCount = 0;
        int inputTimeoutRiskCount = 0;
        float maxInputSendGap = 0f;

        foreach (BotClient bot in _bots)
        {
            if (bot == null)
                continue;

            activeBotCount++;
            if (bot.IsReadyForMoveInput)
                readyBotCount++;

            bot.ConsumeMoveInputDiagnostics(out float maxSendGap, out int timeoutRiskCount);
            maxInputSendGap = Mathf.Max(maxInputSendGap, maxSendGap);
            inputTimeoutRiskCount += timeoutRiskCount;
        }

        float averageFrameTime = _frameCount > 0 ? _frameTimeSum / _frameCount : 0f;
        Debug.Log(
            $"[BotSwarmSpawner] diagnostics: bots={activeBotCount}, ready={readyBotCount}, " +
            $"avgFrameMs={averageFrameTime * 1000f:F1}, maxFrameMs={_maxFrameTime * 1000f:F1}, " +
            $"framesAtOrOver{ServerInputTimeoutSec * 1000f:F0}ms={_inputTimeoutFrameCount}, " +
            $"maxInputGapMs={maxInputSendGap * 1000f:F1}, " +
            $"inputTimeoutRisks={inputTimeoutRiskCount}");

        _lastDiagnosticTime = now;
        _frameTimeSum = 0f;
        _maxFrameTime = 0f;
        _frameCount = 0;
        _inputTimeoutFrameCount = 0;
    }

    /// <summary>
    /// 1 体分のボットを、Awake で接続が走る前に設定してから有効化します。
    /// </summary>
    /// <param name="index">ボットの連番。</param>
    private void SpawnBot(int index)
    {
        // BotClient.Awake() で即接続するため、設定を反映してから SetActive(true) で起動する。
        var go = new GameObject($"{userIdPrefix}_{index}");
        go.transform.SetParent(transform);
        go.SetActive(false);

        float jitter = patrolRandomJitter > 0f ? Random.Range(-patrolRandomJitter, patrolRandomJitter) : 0f;
        float spreadDir = Random.value < 0.5f ? -1f : 1f;
        float spreadSec = spreadMaxSeconds > 0f ? Random.Range(0f, spreadMaxSeconds) : 0f;

        var bot = go.AddComponent<BotClient>();
        _bots.Add(bot);
        bot.Configure(
            gatewayHost,
            gatewayPort,
            connectionKey,
            $"{userIdPrefix}_{index}",
            initialZoneId,
            patrolMinX - jitter,
            patrolMaxX + jitter,
            spreadDir,
            spreadSec,
            enableDiagnostics,
            enableVerboseBotLogging);

        go.SetActive(true);
    }
}
