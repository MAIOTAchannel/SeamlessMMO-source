using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Seamless.E2ETests;

/// <summary>
/// 起動したサーバーのポートを、別のプロセスが待ち受けていた。
/// テストが別のサーバーにつながったまま進むのを防ぐため、起動待ちがこの例外で止める。
/// </summary>
internal sealed class PortTakenException : InvalidOperationException
{
    public PortTakenException(string message) : base(message)
    {
    }
}

/// <summary>
/// ポートを別のプロセスに取られたと確かめられた場合に限り、番号を取り直してサーバーを起動し直す。
/// それ以外の失敗（起動時の例外、時間切れ、別の理由での終了）はやり直さず、そのまま投げる。
/// </summary>
internal static class PortRetry
{
    /// <summary>1 つのサーバーの起動を試みる回数の上限（最初の 1 回を含む）。</summary>
    internal const int MaxAttempts = 3;

    /// <param name="name">ログ用のサーバー名。</param>
    /// <param name="allowNewPort">番号を取り直してよいか。同じポートでの再起動を検証するテストでは false。</param>
    /// <param name="currentPort">今の番号。</param>
    /// <param name="assignPort">取り直した番号を設定する。</param>
    /// <param name="startAndWait">起動して待ち受けを待つ。</param>
    /// <param name="stop">起動したプロセスを止める。</param>
    /// <param name="notes">やり直したことの記録先（失敗時の診断に出す）。</param>
    /// <param name="choosePort">クラスタ内で未割り当ての TCP ポートを選ぶ処理。</param>
    internal static void Start(string name, bool allowNewPort, Func<int> currentPort, Action<int> assignPort,
        Action startAndWait, Action stop, List<string> notes, Func<int> choosePort)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                startAndWait();
                return;
            }
            catch (PortTakenException error) when (allowNewPort && attempt < MaxAttempts)
            {
                stop();
                int taken = currentPort();
                int next = choosePort();
                assignPort(next);
                string note = $"[E2E] {name}: TCP {taken} was taken by another process; restarting on {next} "
                    + $"(attempt {attempt + 1} of {MaxAttempts}). {FirstLine(error.Message)}";
                notes.Add(note);
                Console.WriteLine(note);
            }
        }
    }

    private static string FirstLine(string message)
    {
        int end = message.IndexOfAny(['\r', '\n']);
        return end < 0 ? message : message[..end];
    }
}

/// <summary>
/// TCP の待ち受け（LISTEN）と、それを持つプロセスの PID を OS から読む。
/// Windows だけ対応する（iphlpapi の GetExtendedTcpTable）。それ以外では <c>null</c> を返す。
/// </summary>
internal static class TcpListenerOwners
{
    internal readonly record struct Listener(IPAddress Address, int Port, int ProcessId);

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const uint ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    /// <summary>指定ポートを待ち受けている端点と PID。OS から読めない場合は <c>null</c>。</summary>
    internal static IReadOnlyList<Listener>? OnPort(int port)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var result = new List<Listener>();
        if (!Read(AfInet, port, result) || !Read(AfInet6, port, result))
            return null;
        return result;
    }

    private static bool Read(int family, int port, List<Listener> result)
    {
        int size = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(Math.Max(size, 4));
            try
            {
                uint status = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0);
                if (status == ErrorInsufficientBuffer)
                    continue; // 表が伸びた。size は必要な大きさに更新されている。
                if (status != 0)
                    return false;

                int count = Marshal.ReadInt32(buffer);
                int rowSize = family == AfInet ? 24 : 56;
                for (int index = 0; index < count; index++)
                {
                    IntPtr row = buffer + 4 + index * rowSize;
                    IPAddress address;
                    int rawPort;
                    int processId;
                    if (family == AfInet)
                    {
                        // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, owningPid
                        address = new IPAddress(unchecked((uint)Marshal.ReadInt32(row, 4)));
                        rawPort = Marshal.ReadInt32(row, 8);
                        processId = Marshal.ReadInt32(row, 20);
                    }
                    else
                    {
                        // MIB_TCP6ROW_OWNER_PID: localAddr[16], localScopeId, localPort, remoteAddr[16], remoteScopeId, remotePort, state, owningPid
                        byte[] bytes = new byte[16];
                        Marshal.Copy(row, bytes, 0, 16);
                        address = new IPAddress(bytes);
                        rawPort = Marshal.ReadInt32(row, 20);
                        processId = Marshal.ReadInt32(row, 52);
                    }

                    // ポートは下位 2 バイトにネットワークバイト順で入っている。
                    int listenerPort = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF);
                    if (listenerPort == port)
                        result.Add(new Listener(address, listenerPort, processId));
                }

                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return false;
    }
}

/// <summary>
/// テスト用の「別のサーバー」。127.0.0.1 の指定ポートで待ち受け、どの HTTP 要求にも 404 を返す。
/// gRPC のクライアントは 404 を Unimplemented として扱うので、ZoneManager のポートを別の HTTP サーバーに
/// 取られた状況を作れる。
/// </summary>
internal sealed class NotFoundHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private int _requests;

    private NotFoundHttpServer(TcpListener listener)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>HTTP の要求行まで届いた接続の数。TCP がつながっただけの接続は数えない。</summary>
    public int Requests => Volatile.Read(ref _requests);

    public static NotFoundHttpServer Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new NotFoundHttpServer(listener);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                stream.ReadTimeout = 2000;
                byte[] buffer = new byte[8192];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(total), _stop.Token).ConfigureAwait(false);
                    if (read == 0)
                        return; // 要求を送らずに閉じた（起動待ちの接続確認）。
                    total += read;
                    if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }

                Interlocked.Increment(ref _requests);
                byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
