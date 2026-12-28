using System;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;

/// <summary>
/// 認証チャネルの TLS 設定を、通信を開始せずに検証する。
/// </summary>
[TestFixture]
public class AuthClientTransportTests
{
    private const string TestPin = "AA:BB:CC";

    [TestCase("http://127.0.0.1:7070", TestPin)]
    [TestCase("http://localhost:7070", null)]
    [TestCase("https://auth.example.invalid", null)]
    [TestCase("https://auth.example.invalid", "   ")]
    public void CreateChannel_HttpTunnelAndCaValidatedHttpsCanBeConfigured(string address, string pin)
    {
        // チャネル作成は接続を行わない。HTTPS の通常の証明書検証を残す。
        using var channel = (IDisposable)CreateChannel(address, pin);
        Assert.That(channel, Is.Not.Null);
    }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
    [TestCase("https://auth.example.invalid")]
    [TestCase("HTTPS://auth.example.invalid")]
    public void CreateChannel_WindowsPinnedHttpsFailsBeforeAnyConnection(string address)
    {
        var exception = Assert.Throws<TargetInvocationException>(() => CreateChannel(address, TestPin));
        Assert.That(exception.InnerException, Is.InstanceOf<NotSupportedException>());
        AssertTransportGuidance(exception.InnerException.Message);
    }

    [Test]
    public async Task Login_WindowsPinnedHttpsReturnsConfigurationGuidance()
    {
        var result = await AuthClient.LoginAsync("https://auth.example.invalid", string.Empty,
            string.Empty, autoRegister: true, pinnedCertSha256: TestPin);

        Assert.That(result.Success, Is.False);
        Assert.That(result.UserId, Is.Empty);
        Assert.That(result.AuthToken, Is.Empty);
        AssertTransportGuidance(result.Error);
    }

    [Test]
    public async Task Register_WindowsPinnedHttpsReturnsConfigurationGuidance()
    {
        var result = await AuthClient.RegisterAsync("https://auth.example.invalid", string.Empty,
            string.Empty, pinnedCertSha256: TestPin);

        Assert.That(result.Success, Is.False);
        Assert.That(result.UserId, Is.Empty);
        Assert.That(result.AuthToken, Is.Empty);
        AssertTransportGuidance(result.Error);
    }

    private static void AssertTransportGuidance(string error)
    {
        Assert.That(error, Does.Contain("Windows Unity"));
        Assert.That(error, Does.Contain("ローカル HTTP トンネル／リレー"));
        Assert.That(error, Does.Contain("OS が信頼する CA"));
        Assert.That(error, Does.Contain("証明書ピンを空"));
        Assert.That(error, Does.Contain("証明書検証は無効化されません"));
        Assert.That(error, Does.Not.Contain("AuthServer unreachable"));
    }
#endif

    private static object CreateChannel(string address, string pin)
    {
        MethodInfo method = typeof(AuthClient).GetMethod("CreateChannel",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        return method.Invoke(null, new object[] { address, pin });
    }
}
