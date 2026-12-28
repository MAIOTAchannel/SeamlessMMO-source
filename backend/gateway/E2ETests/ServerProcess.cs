using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using LiteNetLib;

namespace Seamless.E2ETests;

/// <summary>
/// テスト用に 1 サーバープロセスを起動・監視・停止します。
///
/// 実プロセスを立てるのは、設定の読み取り・待ち受け・プロセス境界をまたぐ検証を
/// 通しで確かめるため（docs/system-gap-analysis.md 5.2）。
/// 標準出力と標準エラーは全部ためておき、テストが落ちたときの診断に使う。
/// </summary>
internal sealed class ServerProcess : IDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();
    private readonly string _name;

    private ServerProcess(string name, Process process)
    {
        _name = name;
        _process = process;
    }

    /// <summary>これまでに観測した標準出力・標準エラーの全行。</summary>
    public IReadOnlyList<string> Output => _output.ToArray();

    /// <summary>プロセスが既に終了しているか。</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>OS が割り当てたプロセス ID。再起動が新しい実プロセスを起動したことの検証に使う。</summary>
    public int ProcessId => _process.Id;

    /// <summary>終了コード。まだ動いている場合は <c>null</c>。</summary>
    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    /// <summary>
    /// サービスに指定された実行ファイル、または従来の dotnet ホストでサーバーを起動します。
    /// </summary>
    /// <param name="name">ログ用の名前。</param>
    /// <param name="serverDllKey">サービスの DLL を指すメタデータキー。</param>
    /// <param name="environment">追加の環境変数。</param>
    /// <returns>起動したプロセス。</returns>
    public static ServerProcess Start(
        string name,
        string serverDllKey,
        IReadOnlyDictionary<string, string> environment,
        string? workingDirectory = null)
    {
        string overrideVariable = serverDllKey switch
        {
            "AuthServerDll" => "SEAMLESS_E2E_AUTH_EXE",
            "ZoneManagerServerDll" => "SEAMLESS_E2E_ZONEMANAGER_EXE",
            "ProgressServerDll" => "SEAMLESS_E2E_PROGRESS_EXE",
            "GatewayRemoteServerDll" => "SEAMLESS_E2E_GATEWAY_EXE",
            _ => throw new ArgumentException($"不明なサーバーキー: {serverDllKey}", nameof(serverDllKey)),
        };
        string? overridePath = Environment.GetEnvironmentVariable(overrideVariable);
        bool useNative = !string.IsNullOrEmpty(overridePath);
        string serverPath = useNative ? Path.GetFullPath(overridePath!) : TestPaths.ResolveServerDll(serverDllKey);
        if (!File.Exists(serverPath))
        {
            throw new FileNotFoundException(useNative
                ? $"{name}: {overrideVariable} に指定された実行ファイルが見つかりません: {serverPath}"
                : $"{name} の dll が見つかりません。先にビルドしてください。", serverPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = useNative ? serverPath : ResolveDotnetHost(),
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(serverPath)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!useNative)
        {
            startInfo.ArgumentList.Add("exec");
            startInfo.ArgumentList.Add(serverPath);
        }

        foreach ((string key, string value) in environment)
            startInfo.Environment[key] = value;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var server = new ServerProcess(name, process);

        process.OutputDataReceived += (_, args) => server.Capture(args.Data);
        process.ErrorDataReceived += (_, args) => server.Capture(args.Data);

        if (!process.Start())
            throw new InvalidOperationException($"{name} を起動できませんでした。");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return server;
    }

    /// <summary>
    /// 指定した TCP ポートを、このプロセス自身が待ち受けて接続を受け付けるまで待ちます。
    ///
    /// 「TCP でつながる」だけでは足りない。ポートの番号は起動より前に選ぶので、その間に別のプロセスが
    /// 同じ番号で待ち受けることがある。Windows では 0.0.0.0 の待ち受けと 127.0.0.1 の待ち受けが同じ番号で
    /// 共存でき、その場合このプロセスは起動に成功したまま、127.0.0.1 宛ての接続は別のプロセスへ届く。
    /// そのため、つながった後に、そのポートの待ち受けの持ち主を OS から読んで確かめる（Windows のみ）。
    /// </summary>
    /// <param name="port">待ち受けポート。</param>
    /// <param name="timeout">上限時間。</param>
    /// <exception cref="PortTakenException">
    /// 別のプロセスがそのポートの loopback か全アドレスで待ち受けている場合、または
    /// このプロセスが「address already in use」で終了した場合。
    /// </exception>
    /// <exception cref="TimeoutException">時間内に開かなかった場合。</exception>
    public void WaitForTcpPort(int port, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        bool connectedWithoutOwnListener = false;
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited)
            {
                string exited = $"{_name} が起動直後に終了しました（exit={_process.ExitCode}）。";
                // Kestrel の文言は「Failed to bind to address http://<host>:<port>: address already in use.」。
                // 同じ行にこのポートの番号があるときだけ、このポートを取られたとみなす（別のポートの失敗と取り違えない）。
                if (_output.Any(line => line.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                        && System.Text.RegularExpressions.Regex.IsMatch(line, $@":{port}(?!\d)")))
                {
                    throw new PortTakenException(
                        exited + $" TCP {port} は別のプロセスに取られていました。" + Environment.NewLine + DumpOutput());
                }

                throw new InvalidOperationException(exited + Environment.NewLine + DumpOutput());
            }

            try
            {
                using (var client = new TcpClient())
                    client.Connect(IPAddress.Loopback, port);
            }
            catch (SocketException)
            {
                Thread.Sleep(50);
                continue;
            }

            // つながった。応えたのがこのプロセスかを確かめる。
            IReadOnlyList<TcpListenerOwners.Listener>? listeners = TcpListenerOwners.OnPort(port);
            if (listeners is null)
            {
                // 持ち主を読めない（Windows 以外、または OS の表を読めなかった）。従来どおり、つながったことだけで通す。
                // 確認できなかったことは出力に残す。
                Capture($"[E2E] {_name}: listener ownership on TCP {port} could not be verified (the OS listener table was not readable); accepted on TCP connect only.");
                return;
            }

            TcpListenerOwners.Listener[] foreign = listeners
                .Where(listener => listener.ProcessId != _process.Id && ReachableFromLoopback(listener.Address))
                .ToArray();
            if (foreign.Length > 0)
            {
                throw new PortTakenException(
                    $"{_name}（pid={_process.Id}）の TCP {port} を、別のプロセスが待ち受けています: "
                    + string.Join(", ", foreign.Select(listener => $"{listener.Address}:{listener.Port} pid={listener.ProcessId}"))
                    + "。127.0.0.1 宛ての接続が別のサーバーに届くので、このポートでは続けられません。"
                    + Environment.NewLine + DumpOutput());
            }

            if (listeners.Any(listener => listener.ProcessId == _process.Id))
                return;

            // つながったのに、このプロセスの待ち受けが表にまだない。表の更新を待つ。
            connectedWithoutOwnListener = true;
            Thread.Sleep(50);
        }

        throw new TimeoutException(
            (connectedWithoutOwnListener
                ? $"{_name}（pid={_process.Id}）の TCP {port} はつながりましたが、このプロセスの待ち受けを確認できませんでした。"
                : $"{_name} が TCP {port} を開きませんでした。")
            + Environment.NewLine + DumpOutput());
    }

    /// <summary>
    /// 127.0.0.1 宛ての接続を受け取りうる待ち受けか。IPv4 の loopback と全アドレス、IPv6 の全アドレス
    /// （dual-mode なら IPv4 も受ける）。<c>[::1]</c> は 127.0.0.1 宛ての接続を受け取れないので数えない。
    /// </summary>
    private static bool ReachableFromLoopback(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4(); // ::ffff:127.0.0.1 のような射影アドレスは IPv4 として判定する。
        return (address.AddressFamily == AddressFamily.InterNetwork && (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)))
               || address.Equals(IPAddress.IPv6Any);
    }

    /// <summary>
    /// 出力に指定文字列を含む行が現れるまで待ちます。
    /// </summary>
    /// <param name="fragment">探す文字列。</param>
    /// <param name="timeout">上限時間。</param>
    /// <returns>見つかった行。</returns>
    public string WaitForOutput(string fragment, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            string? found = Find(fragment);
            if (found != null)
                return found;

            if (_process.HasExited)
            {
                // 終了直後は読み残しがありうるので、一度だけ猶予を置いてから確定させる。
                Thread.Sleep(200);
                found = Find(fragment);
                if (found != null)
                    return found;

                throw new InvalidOperationException(
                    $"{_name} が終了しました（exit={_process.ExitCode}）。'{fragment}' は現れませんでした。"
                    + Environment.NewLine + DumpOutput());
            }

            Thread.Sleep(50);
        }

        throw new TimeoutException(
            $"{_name} の出力に '{fragment}' が現れませんでした。" + Environment.NewLine + DumpOutput());
    }

    /// <summary>プロセスの終了を待ちます。</summary>
    /// <param name="timeout">上限時間。</param>
    /// <returns>時間内に終了したら <c>true</c>。</returns>
    public bool WaitForExit(TimeSpan timeout)
    {
        if (!_process.WaitForExit((int)timeout.TotalMilliseconds)) return false;
        // The timed overload returns as soon as the process exits; only the untimed one also waits for the
        // asynchronous stdout/stderr readers to drain, so a fast-exiting process would otherwise lose its last lines.
        _process.WaitForExit();
        return true;
    }

    /// <summary>診断用に、これまでの出力を 1 つの文字列へまとめます。</summary>
    /// <returns>整形した出力。</returns>
    public string DumpOutput()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"--- {_name} output ---");
        foreach (string line in _output)
            builder.AppendLine(line);
        return builder.ToString();
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                if (OperatingSystem.IsLinux() &&
                    SendSignal(_process.Id, SigTerm) == 0 &&
                    _process.WaitForExit(5_000))
                {
                    return;
                }

                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5_000);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // 既に終了・破棄済み。
        }
        finally
        {
            _process.Dispose();
        }
    }

    private const int SigTerm = 15;

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int SendSignal(int processId, int signal);

    /// <summary>出力から指定文字列を含む最初の行を探します。</summary>
    /// <param name="fragment">探す文字列。</param>
    /// <returns>見つかった行。無ければ <c>null</c>。</returns>
    private string? Find(string fragment)
        => _output.FirstOrDefault(line => line.Contains(fragment, StringComparison.Ordinal));

    private void Capture(string? line)
    {
        if (line != null)
            _output.Enqueue(line);
    }

    /// <summary>
    /// 実行中の dotnet ホストを探します。テストホストが exe の場合に備えて PATH も見る。
    /// </summary>
    /// <returns>dotnet の実行ファイルパス。</returns>
    private static string ResolveDotnetHost()
    {
        string? processPath = Environment.ProcessPath;
        if (processPath != null &&
            Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        string executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, executable)))
            return Path.Combine(root, executable);

        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(candidate))
                return candidate;
        }

        return executable;   // PATH 解決に任せる。
    }
}

/// <summary>ビルド時に埋め込んだ dll のパスと、空きポートの確保。</summary>
internal static class TestPaths
{
    /// <summary>
    /// csproj が埋め込んだメタデータから dll のパスを取り出します。
    /// </summary>
    /// <param name="key">メタデータのキー。</param>
    /// <returns>絶対パス。</returns>
    public static string ResolveServerDll(string key)
    {
        string? value = typeof(TestPaths).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;

        if (string.IsNullOrEmpty(value))
            throw new InvalidOperationException($"AssemblyMetadata '{key}' が埋め込まれていません。");

        return Path.GetFullPath(value);
    }

    /// <summary>OS に空いている TCP ポートを 1 つ選ばせます。</summary>
    /// <returns>ポート番号。</returns>
    public static int FreeTcpPort() => WithTransientBindRetry(() =>
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    });

    /// <summary>OS に空いている UDP ポートを 1 つ選ばせます。</summary>
    /// <returns>ポート番号。</returns>
    public static int FreeUdpPort() => WithTransientBindRetry(() =>
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    });

    /// <summary>OS 割り当てポートで NetManager を起動します。一時的な bind 失敗は数回だけやり直します。</summary>
    /// <param name="net">起動する NetManager。</param>
    public static void StartNetManager(NetManager net)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            if (net.Start())
                return;
            Thread.Sleep(50 * attempt);
        }
        throw new InvalidOperationException("UDP クライアントを開けませんでした。");
    }

    /// <summary>空き UDP ポートで NetManager を起動し、そのポートを返します。失敗時は別のポートでやり直します。</summary>
    /// <param name="net">起動する NetManager。</param>
    /// <returns>待ち受けたポート番号。</returns>
    public static int StartNetManagerOnFreeUdpPort(NetManager net)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            int port = FreeUdpPort();
            if (net.Start(port))
                return port;
            Thread.Sleep(50 * attempt);
        }
        throw new InvalidOperationException("UDP サーバーを開けませんでした。");
    }

    // Windows の自動割り当て bind は、並列クラスタが起動・停止する最中に一時的に WSAENOBUFS を返すことがある。
    // 空きポート探索だけの失敗なので、短い間隔で数回だけやり直す。
    private static int WithTransientBindRetry(Func<int> bind)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return bind();
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.NoBufferSpaceAvailable && attempt < 5)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }
}
