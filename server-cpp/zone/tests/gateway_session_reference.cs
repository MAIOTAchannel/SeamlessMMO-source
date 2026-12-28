using Auth.V1;
using System.Diagnostics;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Zone.ZoneManager.V1;

namespace Seamless.E2ETests;

public sealed class NativeZoneSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredGatewayDeliversAuthenticatedClientJoin(bool durable)
    {
        using var cluster = TestCluster.Start();
        var storage = Directory.CreateTempSubdirectory("zone07-");
        using var zone = Process.Start(new ProcessStartInfo("/build/zone-07/zone/zone_gateway_session_peer", durable ? "--durable" : "")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
        })!;
        try
        {
            await zone.StandardInput.WriteLineAsync(cluster.ConnectionKey);
            await zone.StandardInput.WriteLineAsync(cluster.ServerSecret);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(80));
            int port = int.Parse((await zone.StandardOutput.ReadLineAsync(deadline.Token))!);
            using var channel = GrpcChannel.ForAddress(cluster.ZoneManagerAddress, new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
                HttpVersion = System.Net.HttpVersion.Version11,
                HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            });
            var registrar = new ZoneAndZoneManager.ZoneAndZoneManagerClient(channel);
            var registered = registrar.Register(new Zone.ZoneManager.V1.RegisterRequest
                { ZoneName = "Zone_Default", Port = port, RuntimeZoneId = 1 });
            Assert.True(registered.Success);
            await zone.StandardInput.WriteLineAsync(registered.ZoneId);
            await zone.StandardInput.WriteLineAsync(registered.ZoneGeneration.ToString());
            await zone.StandardInput.WriteLineAsync(Guid.NewGuid().ToString("N"));
            if (durable)
            {
                await zone.StandardInput.WriteLineAsync(cluster.ZoneManagerAddress);
                await zone.StandardInput.WriteLineAsync(cluster.ZoneOutboxLeaseActiveSecret);
                await zone.StandardInput.WriteLineAsync(cluster.ZoneOutboxLeaseRecoverySecret);
                await zone.StandardInput.WriteLineAsync(storage.FullName);
            }

            var (authChannel, auth) = cluster.CreateAuthClient();
            using (authChannel)
            using (var client = TestGameClient.Create())
            {
                string username = "z07" + Guid.NewGuid().ToString("N")[..12];
                string password = Guid.NewGuid().ToString("N");
                Assert.True(auth.Register(new Auth.V1.RegisterRequest { Username = username, Password = password }).Success);
                var login = auth.Login(new LoginRequest { Username = username, Password = password });
                Assert.True(login.Success);
                var start = Task.Run(() => client.StartSession(cluster, login.UserId, login.AuthToken,
                    timeout: TimeSpan.FromSeconds(30)));
                string? joined = await zone.StandardOutput.ReadLineAsync(deadline.Token);
                var outcome = await start;
                Assert.Equal((durable ? "ACTIVE " : "JOIN ") + login.UserId, joined);
                if (durable)
                {
                    Assert.Equal(SessionOutcome.Accepted, outcome);
                    await zone.StandardInput.WriteLineAsync("finish");
                }
            }
        }
        finally
        {
            if (!zone.HasExited) zone.Kill();
            await zone.WaitForExitAsync();
            storage.Delete(true);
        }
    }
}
