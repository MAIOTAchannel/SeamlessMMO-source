using System;
using System.Collections;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// ゾーンサーバーの計画的終了（drain）を司るコンポーネント。Server と同じ GameObject にアタッチする。
///
/// drain の契機は 2 系統あり、どちらも同じ退避処理（<see cref="GatewayConnector.BeginDrain"/>）に合流する:
///   1. 運用者/自動化が ZoneManager の drain API を叩く → 本コンポーネントがポーリングで検知
///   2. k8s/Agones が Pod を終了（SIGTERM）→ Unity の <see cref="Application.wantsToQuit"/> を veto して drain
///
/// 退避先は「同じゾーン名の別インスタンス」。ZoneManager が drain 中の自分を GetZone の候補から
/// 除外するため、在席プレイヤーは既存のシームレス移送機構でそのまま別サーバーへ移り替わる。
/// 在席プレイヤーが 0 になる（または猶予超過）と、プロセスを終了する
/// （終了時に <see cref="AgonesBridge"/> が Agones へ /shutdown を送る）。
/// </summary>
[RequireComponent(typeof(GatewayConnector))]
[RequireComponent(typeof(ZoneManagerRegistrar))]
public class ZoneDrainController : MonoBehaviour
{
    [Tooltip("ZoneManager の drain 状態を確認するポーリング間隔（秒）。")]
    [Min(0.5f)]
    [SerializeField] private float pollIntervalSec = 3f;

    [Tooltip("drain 開始からこの秒数を超えても在席プレイヤーが残っている場合、" +
        "最終手段として残りを切断してプロセスを終了する。")]
    [Min(5f)]
    [SerializeField] private float drainDeadlineSec = 60f;

    /// <summary>ZoneManager の drain API 用 HTTP クライアント。ソケット枯渇を避けるためプロセスで共有する。</summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private GatewayConnector      _gatewayConnector;
    private ZoneManagerRegistrar  _registrar;

    private bool  _draining;
    private bool  _quitApproved;
    private float _drainStartTime;
    private bool  _pollInFlight;
    private bool _outboxShutdownStarted;
    private float _outboxShutdownStartedAt;
    private const float OutboxShutdownGraceSeconds = 5f;

    /// <summary>
    /// 進行中の drain を undrain で取り消せるか。運用者が ZoneManager 経由で指定した drain だけが対象。
    /// Pod 終了（SIGTERM）に伴う drain は、保留しても k8s の猶予が切れれば SIGKILL されるため取り消せない。
    /// </summary>
    private bool _drainCancellable;

    /// <summary>
    /// 依存コンポーネントを取得し、SIGTERM（正常終了要求）で drain を挟み込めるようフックを張ります。
    /// </summary>
    private void Awake()
    {
        _gatewayConnector = GetComponent<GatewayConnector>();
        _registrar        = GetComponent<ZoneManagerRegistrar>();
        Application.wantsToQuit += OnWantsToQuit;
    }

    /// <summary>
    /// drain 状態のポーリングを開始します。
    /// </summary>
    private void Start()
    {
        StartCoroutine(PollDrainStatus());
    }

    /// <summary>
    /// シーン破棄後にフックが残らないよう購読を解除します。
    /// </summary>
    private void OnDestroy()
    {
        Application.wantsToQuit -= OnWantsToQuit;
        _gatewayConnector?.BeginOutboxShutdown();
    }

    /// <summary>
    /// drain 中は退避完了（在席 0）または猶予超過を監視し、条件成立でプロセス終了を確定させます。
    /// </summary>
    private void Update()
    {
        if (!_draining || _quitApproved)
            return;

        int remaining = _gatewayConnector != null ? _gatewayConnector.ActivePlayerCount : 0;
        bool complete = remaining <= 0;
        bool deadlineExceeded = Time.unscaledTime - _drainStartTime > drainDeadlineSec;

        if (!complete && !deadlineExceeded)
            return;

        if (!_outboxShutdownStarted)
        {
            if (deadlineExceeded && !complete)
                Debug.LogWarning($"[ZoneDrainController] Drain deadline exceeded with {remaining} player(s) still present. " +
                                 "Shutting down and disconnecting remaining players (last resort).");
            else
                Debug.Log("[ZoneDrainController] Drain complete: all players evacuated. Shutting down.");
            _outboxShutdownStarted = true;
            _outboxShutdownStartedAt = Time.unscaledTime;
            _gatewayConnector?.BeginOutboxShutdown();
        }
        bool outboxReady = _gatewayConnector == null || _gatewayConnector.PumpOutboxShutdown();
        if (!outboxReady && IsWithinOutboxShutdownGrace(_outboxShutdownStartedAt, Time.unscaledTime))
            return;
        // 再度の wantsToQuit で true を返せるようにしてから Quit する（SIGTERM 経路・ポーリング経路とも共通）。
        _quitApproved = true;
        Application.Quit();
    }

    private static bool IsWithinOutboxShutdownGrace(float startedAt, float now)
        => now - startedAt < OutboxShutdownGraceSeconds;

    /// <summary>
    /// 正常終了要求（SIGTERM 等）を捕捉します。まだ drain していなければ drain を開始し、
    /// 退避が終わるまで終了を保留（false）します。退避完了後（_quitApproved）は終了を許可します。
    /// </summary>
    /// <returns>終了してよい場合は <c>true</c>、保留する場合は <c>false</c>。</returns>
    private bool OnWantsToQuit()
    {
        if (_quitApproved)
            return true;

        // Pod 終了に伴う drain。ZoneManager に自分を drain 申告して GetZone から除外させる。
        // 猶予が切れれば SIGKILL される以上、undrain では取り消せない drain として扱う。
        EnsureDraining(selfReport: true, cancellable: false);
        Debug.Log("[ZoneDrainController] Quit requested; draining players before shutdown.");
        return false;
    }

    /// <summary>
    /// drain をまだ開始していなければ開始します。<paramref name="selfReport"/> が true の場合、
    /// ZoneManager へ自分の drain を申告して割当候補から外します（SIGTERM 経路で使用）。
    /// ポーリング経路では既に ZoneManager 側が drain 指定済みのため申告は不要です。
    /// </summary>
    /// <param name="selfReport">ZoneManager へ自己申告する場合は <c>true</c>。</param>
    /// <param name="cancellable">undrain で取り消せる drain の場合は <c>true</c>（運用者起因）。</param>
    private void EnsureDraining(bool selfReport, bool cancellable)
    {
        if (_draining)
        {
            // 取り消し可能な drain の最中に Pod 終了要求が来たら、以後は取り消せないものへ格上げする。
            if (!cancellable)
                _drainCancellable = false;
            return;
        }

        _draining = true;
        _drainCancellable = cancellable;
        _drainStartTime = Time.unscaledTime;
        if (_gatewayConnector != null)
            _gatewayConnector.BeginDrain();

        if (selfReport)
            StartCoroutine(SelfReportDrain());
    }

    /// <summary>
    /// 運用者が undrain で取り消した drain を中止し、通常運用へ戻します。
    /// 退避（転送要求の再発行）と終了判定を止め、以後の drain 指定を再び検知できるようにします。
    /// </summary>
    private void CancelDrain()
    {
        _draining = false;
        _drainCancellable = false;
        if (_gatewayConnector != null)
            _gatewayConnector.EndDrain();

        Debug.Log("[ZoneDrainController] Drain cancelled via ZoneManager (undrain). Resuming normal operation.");
    }

    /// <summary>
    /// ZoneManager の drain 状態を周期的に取得し、drain 指定を検知したら退避を開始します。
    /// </summary>
    /// <returns>非同期処理を表すコルーチン。</returns>
    private IEnumerator PollDrainStatus()
    {
        var wait = new WaitForSecondsRealtime(pollIntervalSec);
        while (true)
        {
            yield return wait;

            if (_registrar == null)
                continue;

            // 取り消せない drain（Pod 終了起因）の最中は、状態を見に行っても打てる手が無い。
            if (_draining && !_drainCancellable)
                continue;

            string zoneId = _registrar.ZoneId;
            if (string.IsNullOrEmpty(zoneId) || _pollInFlight)
                continue;

            _pollInFlight = true;
            Task<string> get = GetAsync(DrainStatusUrl(zoneId));
            while (!get.IsCompleted)
                yield return null;
            _pollInFlight = false;

            string body = get.Status == TaskStatus.RanToCompletion ? get.Result : null;
            if (body == null)
                continue;

            DrainStatus status = ParseDrainStatus(body);
            if (status == null)
                continue;

            if (status.draining && !_draining)
            {
                Debug.Log($"[ZoneDrainController] Drain requested via ZoneManager (zoneId={zoneId}). Evacuating players.");
                // 運用者指定の drain。誤操作を undrain で戻せるようにする。
                EnsureDraining(selfReport: false, cancellable: true);
            }
            else if (!status.draining && _draining && _drainCancellable)
            {
                CancelDrain();
            }
        }
    }

    /// <summary>
    /// ZoneManager へ自分の drain を申告します（SIGTERM 経路で GetZone 除外を確実にするため）。
    /// 失敗しても退避自体は進むため、成功するまで数回だけ再試行します。
    /// </summary>
    /// <returns>非同期処理を表すコルーチン。</returns>
    private IEnumerator SelfReportDrain()
    {
        string zoneId = _registrar != null ? _registrar.ZoneId : null;
        if (string.IsNullOrEmpty(zoneId))
            yield break;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            Task<bool> post = PostEmptyJsonAsync(DrainStatusUrl(zoneId));
            while (!post.IsCompleted)
                yield return null;

            if (post.Status == TaskStatus.RanToCompletion && post.Result)
                yield break;

            yield return new WaitForSecondsRealtime(1f);
        }

        Debug.LogWarning("[ZoneDrainController] Failed to self-report drain to ZoneManager; proceeding with local evacuation anyway.");
    }

    /// <summary>
    /// drain 状態を GET します。ZoneManager はクラスタ内サービスで平文 HTTP のため、
    /// <see cref="UnityEngine.Networking.UnityWebRequest"/> ではなく <see cref="HttpClient"/> を使います
    /// （UnityWebRequest は PlayerSettings の insecureHttpOption により localhost 以外の平文 HTTP を拒否し、
    /// コンテナ/K8s 配備で drain 連携が成立しなくなるため。ZoneManagerRegistrar も同じ HttpClient 系を使用）。
    /// 失敗は例外を投げずに null を返します（呼び出し元のコルーチンを絶対に落とさないため）。
    /// </summary>
    /// <param name="url">取得先 URL。</param>
    /// <returns>レスポンス本文。失敗時は <c>null</c>。</returns>
    private static async Task<string> GetAsync(string url)
    {
        try
        {
            using HttpResponseMessage response = await Http.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[ZoneDrainController] Drain status request failed ({url}): {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// 空 JSON ボディの POST を送ります。失敗は例外を投げずに false を返します。
    /// </summary>
    /// <param name="url">送信先 URL。</param>
    /// <returns>成功した場合は <c>true</c>。</returns>
    private static async Task<bool> PostEmptyJsonAsync(string url)
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Http.PostAsync(url, content).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[ZoneDrainController] Drain self-report failed ({url}): {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// 対象ゾーンの drain 状態エンドポイント URL を組み立てます（GET/POST 共通）。
    /// </summary>
    /// <param name="zoneId">対象ゾーンの GUID。</param>
    /// <returns>drain エンドポイントの URL。</returns>
    private string DrainStatusUrl(string zoneId)
    {
        string baseUrl = (_registrar != null ? _registrar.ZoneManagerAddress : "http://localhost:7060")
            .TrimEnd('/');
        return $"{baseUrl}/api/zones/{zoneId}/drain";
    }

    /// <summary>
    /// drain 状態 JSON を解析します。解析できない場合は null。
    /// </summary>
    /// <param name="json">ZoneManager が返した JSON。</param>
    /// <returns>解析結果。失敗時は null。</returns>
    private static DrainStatus ParseDrainStatus(string json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonUtility.FromJson<DrainStatus>(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ZoneManager の drain 状態レスポンス（JsonUtility 用のフラットな DTO）。</summary>
    [System.Serializable]
    private class DrainStatus
    {
        public string zoneId;
        public string zoneName;
        public bool draining;
        public int playerCount;
        public bool online;
    }
}
