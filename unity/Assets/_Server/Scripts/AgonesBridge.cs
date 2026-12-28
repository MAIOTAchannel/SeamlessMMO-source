using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Agones 環境（Kubernetes 上の GameServer Pod）で動作しているときだけ、
/// サイドカーの Agones SDK サーバー（REST）へ Ready / Health / Shutdown を通知する。
/// Agones が注入する環境変数 AGONES_SDK_HTTP_PORT の有無で動作を判定するため、
/// ローカル実行や Docker 単体実行では何もしない（シーンへの配置も不要）。
/// </summary>
public class AgonesBridge : MonoBehaviour
{
    /// <summary>Health 通知の送信間隔（秒）。Agones 既定の periodSeconds=5, threshold=3 より十分短くする。</summary>
    private const float HealthIntervalSec = 2f;

    /// <summary>Ready 送信に失敗した場合の再試行間隔（秒）。</summary>
    private const float ReadyRetryIntervalSec = 2f;

    // Agones REST SDK の既定ポート。実際の値は Bootstrap で AGONES_SDK_HTTP_PORT から上書きされる。
    private string _sdkBaseUrl = "http://localhost:9358";

    /// <summary>
    /// サーバービルドかつ Agones サイドカーが存在する場合のみ、自動で常駐オブジェクトを生成する。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER
        var sdkPort = System.Environment.GetEnvironmentVariable("AGONES_SDK_HTTP_PORT");
        if (string.IsNullOrEmpty(sdkPort))
            return;

        var go = new GameObject(nameof(AgonesBridge));
        DontDestroyOnLoad(go);
        var bridge = go.AddComponent<AgonesBridge>();
        bridge._sdkBaseUrl = $"http://localhost:{sdkPort}";
        Debug.Log($"AgonesBridge: SDK detected at {bridge._sdkBaseUrl}");
#endif
    }

    /// <summary>
    /// Health の定期送信を開始し、ZoneManager への登録完了（または上限時間経過）後に Ready を送る。
    /// </summary>
    private void Start()
    {
        StartCoroutine(HealthLoop());
        StartCoroutine(ReadyWhenRegistered());
    }

    /// <summary>
    /// プロセス終了時に Agones へ Shutdown を通知し、GameServer リソースの回収を早める。
    /// </summary>
    private void OnApplicationQuit()
    {
        // 終了中はコルーチンを回せないため、同期的に投げて応答は待たない。
        var request = BuildPost("/shutdown");
        request.SendWebRequest();
    }

    /// <summary>
    /// ZoneManagerRegistrar の登録完了（ZoneId 払い出し）を待ってから Ready を送信する。
    /// 登録はレジストラ側がハートビート周期で成功するまで再試行するため、ここでは無期限に待つ
    /// （未登録のゾーンは Gateway から接続できず、Ready にする意味がないため）。
    /// </summary>
    private IEnumerator ReadyWhenRegistered()
    {
        var registrar = FindFirstObjectByType<ZoneManagerRegistrar>();
        if (registrar == null)
            Debug.LogWarning("AgonesBridge: ZoneManagerRegistrar not found. Sending Ready immediately.");
        else
            while (string.IsNullOrEmpty(registrar.ZoneId))
                yield return null;

        // サイドカー起動待ちなど一時的な失敗に備えて、成功するまで再試行する。
        var success = false;
        while (!success)
        {
            yield return Send("/ready", ok => success = ok);
            if (!success)
                yield return new WaitForSecondsRealtime(ReadyRetryIntervalSec);
        }

        Debug.Log("AgonesBridge: Ready sent.");
    }

    /// <summary>
    /// Agones のヘルスチェック（一定間隔での /health POST）を送り続ける。
    /// </summary>
    private IEnumerator HealthLoop()
    {
        var wait = new WaitForSecondsRealtime(HealthIntervalSec);
        while (true)
        {
            yield return Send("/health");
            yield return wait;
        }
    }

    /// <summary>
    /// SDK サーバーへ空の JSON を POST する。失敗はログに残すだけでここでは再試行しない
    /// （Health は次周期、Ready は呼び出し側のループで回復する）。
    /// </summary>
    /// <param name="path">SDK のエンドポイント（例: "/ready"）。</param>
    /// <param name="onDone">成否を受け取るコールバック（省略可）。</param>
    /// <returns>非同期処理を表すコルーチン。</returns>
    private IEnumerator Send(string path, System.Action<bool> onDone = null)
    {
        using var request = BuildPost(path);
        yield return request.SendWebRequest();

        var success = request.result == UnityWebRequest.Result.Success;
        if (!success)
            Debug.LogWarning($"AgonesBridge: POST {path} failed: {request.error}");

        onDone?.Invoke(success);
    }

    /// <summary>
    /// 空の JSON ボディを持つ POST リクエストを組み立てる。
    /// </summary>
    /// <param name="path">SDK のエンドポイント。</param>
    /// <returns>送信前の UnityWebRequest。</returns>
    private UnityWebRequest BuildPost(string path)
    {
        var request = new UnityWebRequest($"{_sdkBaseUrl}{path}", UnityWebRequest.kHttpVerbPOST)
        {
            uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes("{}")),
            downloadHandler = new DownloadHandlerBuffer(),
        };
        request.SetRequestHeader("Content-Type", "application/json");
        return request;
    }
}
