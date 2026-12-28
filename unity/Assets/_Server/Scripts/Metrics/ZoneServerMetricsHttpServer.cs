using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// ZoneServer プロセス内で動作する軽量 HTTP メトリクスサーバー。
/// バックグラウンドスレッドで Prometheus (/metrics) スクレイピングに応答します。
/// </summary>
public sealed class ZoneServerMetricsHttpServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _listenTask;
    private readonly int _port;

    public int Port => _port;
    public bool IsRunning => _listener.IsListening;

    public ZoneServerMetricsHttpServer(int port)
    {
        _port = port;
        _listener = new HttpListener();

        // 外部（Prometheus）からのスクレイピングに対応するためワイルドカードプレフィックスを使用
        string prefix = $"http://*:{port}/";
        try
        {
            _listener.Prefixes.Add(prefix);
            _listener.Start();
        }
        catch (HttpListenerException)
        {
            // 管理者権限等でワイルドカードが使えない場合は localhost へフォールバック
            _listener.Prefixes.Clear();
            prefix = $"http://localhost:{port}/";
            _listener.Prefixes.Add(prefix);
            _listener.Start();
        }

        _listenTask = Task.Run(ListenLoopAsync);
        Debug.Log($"[ZoneServerMetrics] Prometheus metrics listener started on {prefix}metrics");
    }

    private async Task ListenLoopAsync()
    {
        while (!_cts.Token.IsCancellationRequested && _listener.IsListening)
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleRequest(context));
            }
            catch (HttpListenerException)
            {
                break; // リスナー停止時
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_cts.Token.IsCancellationRequested)
                    break;
                Debug.LogWarning($"[ZoneServerMetrics] Error accepting request: {ex.Message}");
            }
        }
    }

    private static void HandleRequest(HttpListenerContext context)
    {
        try
        {
            HttpListenerRequest request = context.Request;
            HttpListenerResponse response = context.Response;

            string path = request.Url?.AbsolutePath ?? "/";
            if (string.Equals(path, "/metrics", StringComparison.OrdinalIgnoreCase))
            {
                string text = ZoneServerMetrics.GetPrometheusText();
                byte[] buffer = Encoding.UTF8.GetBytes(text);

                response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                response.ContentLength64 = buffer.Length;
                response.StatusCode = (int)HttpStatusCode.OK;

                using Stream output = response.OutputStream;
                output.Write(buffer, 0, buffer.Length);
            }
            else if (string.Equals(path, "/healthz", StringComparison.OrdinalIgnoreCase) || string.Equals(path, "/", StringComparison.Ordinal))
            {
                byte[] buffer = Encoding.UTF8.GetBytes("OK\n");
                response.ContentType = "text/plain; charset=utf-8";
                response.ContentLength64 = buffer.Length;
                response.StatusCode = (int)HttpStatusCode.OK;

                using Stream output = response.OutputStream;
                output.Write(buffer, 0, buffer.Length);
            }
            else
            {
                response.StatusCode = (int)HttpStatusCode.NotFound;
                response.Close();
            }
        }
        catch (Exception)
        {
            // クライアント切断等の例外は無視
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            if (_listener.IsListening)
                _listener.Stop();
            _listener.Close();
        }
        catch (Exception)
        {
        }
        _cts.Dispose();
    }
}
