using System;
using System.IO;
using System.Linq;

namespace GatewayServer.Tests;

/// <summary>
/// Docker が使えるかどうかの判定（#29-5）。
///
/// なぜ要るか: 共有 PostgreSQL のテストは Testcontainers で**実際に PostgreSQL を起動する**。
/// Docker が無い環境（CI の一部・他の開発機）で同じテストを並べると、そこでは必ず失敗する。
/// 「Docker が無い」を失敗として扱うと、日常の <c>dotnet test</c> が赤くなるか、
/// 全員が失敗に慣れて本物の失敗を見落とす。**存在しないテストとして並べない**のが正解。
///
/// 判定は**プロセスを起動しない**。<c>docker info</c> を叩くと、Docker が無い環境でも
/// タイムアウトまで数秒待たされ、0.3 秒で終わっていた日常のテスト実行が重くなる。
/// ソケット／名前付きパイプの有無だけを見る。
/// </summary>
internal static class DockerAvailability
{
    /// <summary>Docker があっても実 PostgreSQL テストを止めたいときに立てる環境変数。</summary>
    public const string SkipVariable = "SEAMLESS_SKIP_DOCKER_TESTS";

    private static readonly Lazy<bool> Available = new(Probe);

    /// <summary>この環境で Testcontainers を使えるか。</summary>
    public static bool IsAvailable => Available.Value;

    private static bool Probe()
    {
        string? skip = Environment.GetEnvironmentVariable(SkipVariable);
        if (!string.IsNullOrEmpty(skip) && !string.Equals(skip, "0", StringComparison.Ordinal))
            return false;

        // DOCKER_HOST が指定されている環境（リモートデーモン等）は、こちらでは確かめようがない。
        // 指定した本人が使えると言っているのだから、そのまま信じる。
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCKER_HOST")))
            return true;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Docker Desktop は \\.\pipe\docker_engine を出す。Testcontainers の既定の接続先。
                return Directory.EnumerateFiles(@"\\.\pipe\")
                    .Any(path => path.EndsWith("docker_engine", StringComparison.OrdinalIgnoreCase));
            }

            return File.Exists("/var/run/docker.sock");
        }
        catch (Exception)
        {
            // 名前付きパイプの列挙は環境によっては失敗する。分からないときは「無い」に倒す
            // （誤って有ると判断すると、Docker の無い環境でテストが赤くなる）。
            return false;
        }
    }
}
