using System;
using System.IO;
using System.Net.Http;
using System.Text;
using Auth.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using UnityEditor;
using UnityEngine;

// 一時的な TLS 診断スクリプト。実コードと同じ gRPC-Web 経路で https://auth.mmo.lan へ接続し、
// 内部例外を末端まで出力する。診断が終わったら削除する。
public static class TlsDiagnosticCli
{
    private const string Url = "https://auth.mmo.lan";

    [MenuItem("SeamlessMMO/Diagnostics/TLS Diagnostic")]
    public static void RunFromMenu()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== isPlaying={Application.isPlaying} batch={Application.isBatchMode}");
        var worker = System.Threading.Tasks.Task.Run(() => RunCore(sb));
        bool finished = worker.Wait(TimeSpan.FromSeconds(60));
        if (!finished) sb.AppendLine("== TIMEOUT (60s)");
        string outPath = Path.Combine(Path.GetTempPath(), "tls-diag-editor.txt");
        File.WriteAllText(outPath, sb.ToString());
        Debug.Log("[TLS診断] " + outPath + Environment.NewLine + sb);
    }

    public static void Run()
    {
        var sb = new StringBuilder();
        // Unity の SynchronizationContext を捕まえないよう、スレッドプール上で同期的に回す。
        var worker = System.Threading.Tasks.Task.Run(() => RunCore(sb));
        bool finished = worker.Wait(TimeSpan.FromSeconds(120));
        if (!finished) sb.AppendLine("== TIMEOUT (120s)");
        string outPath = Path.Combine(Path.GetTempPath(), "tls-diag.txt");
        File.WriteAllText(outPath, sb.ToString());
        Debug.Log(sb.ToString());
        EditorApplication.Exit(0);
    }

    private static void RunCore(StringBuilder sb)
    {
        void L(string s) { lock (sb) sb.AppendLine(s); }
        string mode = Environment.GetEnvironmentVariable("DIAG_MODE") ?? "";
        L($"== DIAG_MODE={mode} thread={System.Threading.Thread.CurrentThread.ManagedThreadId} ");
        L($"== MONO_TLS_PROVIDER={Environment.GetEnvironmentVariable("MONO_TLS_PROVIDER")} MONO_ENV_OPTIONS={Environment.GetEnvironmentVariable("MONO_ENV_OPTIONS")}");
        L($"== SecurityProtocol={System.Net.ServicePointManager.SecurityProtocol} globalCb={(System.Net.ServicePointManager.ServerCertificateValidationCallback != null)}");
        try
        {
            var t = Type.GetType("Mono.Net.Security.MonoTlsProviderFactory, System");
            var m = t?.GetMethod("GetProvider", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, null, Type.EmptyTypes, null);
            var prov = m?.Invoke(null, null);
            L($"== TlsProvider={prov?.GetType().FullName}");
        }
        catch (Exception ex) { L($"== TlsProvider lookup failed: {ex.GetType().Name}: {ex.Message}"); }

        // A. 実コードそのまま
        try
        {
            var r = AuthClient.LoginAsync(Url, "diag_user", "diag_pass_123", autoRegister: false).GetAwaiter().GetResult();
            L($"A. AuthClient.LoginAsync success={r.Success} error={r.Error}");
        }
        catch (Exception ex) { L($"A. AuthClient FAIL:\n{ex}"); }

        // D. 実コード + ピン留めハッシュ（Inspector に入れている値と同じ）
        try
        {
            const string pinned = "0845e00d0b18651d3d5fc086a5e8a45821faf1348b53650a572f76a6a80ce0de";
            var r = AuthClient.LoginAsync(Url, "diag_user", "diag_pass_123", autoRegister: false, pinnedCertSha256: pinned).GetAwaiter().GetResult();
            L($"D. AuthClient.LoginAsync(pinned) success={r.Success} error={r.Error}");
        }
        catch (Exception ex) { L($"D. AuthClient(pinned) FAIL:\n{ex}"); }

        // B. 同じチャンネル構成を直接組み、RpcException の DebugException を末端まで辿る
        try
        {
            var httpHandler = new HttpClientHandler();
            var handler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, httpHandler);
            using var channel = GrpcChannel.ForAddress(Url, new GrpcChannelOptions
            {
                HttpHandler = handler,
                HttpVersion = System.Net.HttpVersion.Version11,
            });
            var client = new AuthService.AuthServiceClient(channel);
            var reply = client.LoginAsync(new LoginRequest { Username = "diag_user", Password = "diag_pass_123" }).GetAwaiter().GetResult();
            L($"B. gRPC-Web OK success={reply.Success} error={reply.Error}");
        }
        catch (RpcException ex)
        {
            L($"B. RpcException status={ex.StatusCode}");
            Exception e = ex.Status.DebugException;
            int depth = 0;
            while (e != null && depth < 10)
            {
                L($"   [{depth}] {e.GetType().FullName}: {e.Message}\n{e.StackTrace}");
                e = e.InnerException;
                depth++;
            }
        }
        catch (Exception ex) { L($"B. FAIL:\n{ex}"); }

        // C. 素の HttpClient で同じ URL へ POST（gRPC-Web の content-type 付き）
        try
        {
            using var hc = new HttpClient(new HttpClientHandler());
            var content = new ByteArrayContent(new byte[] { 0, 0, 0, 0, 0 });
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc-web");
            var resp = hc.PostAsync(Url + "/auth.v1.AuthService/Login", content).GetAwaiter().GetResult();
            L($"C. raw POST status={(int)resp.StatusCode}");
        }
        catch (Exception ex) { L($"C. raw POST FAIL:\n{ex}"); }
    }
}
