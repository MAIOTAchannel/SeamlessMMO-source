using System.Text.Json;
using Auth.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using LiteNetLib;
using Seamless.E2ETests;

if (args.Length != 2 ||
    args[0] is not ("accept" or "read") ||
    args[1] is not ("q_slime_hunt" or "q_startertown_exploration"))
    throw new ArgumentException("Expected an action and one of the fixture quest IDs.");

string username = ReadSetting("CPP_REHEARSAL_USERNAME");
string password = ReadSetting("CPP_REHEARSAL_PASSWORD");
string key = ReadSetting("COMPAT_KEY");
using var http = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
using var handler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, http);
using var channel = GrpcChannel.ForAddress("http://127.0.0.1:27171", new GrpcChannelOptions { HttpHandler = handler });
var auth = new AuthService.AuthServiceClient(channel);
var login = await auth.LoginAsync(new LoginRequest { Username = username, Password = password },
    deadline: DateTime.UtcNow.AddSeconds(12));
if (!login.Success)
    throw new InvalidOperationException("The pre-existing fixture account could not log in.");

using var client = TestGameClient.StartSessionUntilAccepted("127.0.0.1", 29150, key, login.UserId, login.AuthToken,
    "StarterTown", TimeSpan.FromSeconds(70), () => "Check the local fixture logs.");
var timeout = TimeSpan.FromSeconds(20);
if (!TestGameClient.WaitFor(() => client.ZoneBindings.Count > 0, timeout))
    throw new InvalidOperationException("Fixture zone binding missing.");

long before = client.ProgressRevision;
string quest = args[1];
if (args[0] == "accept")
{
    if (!client.SendProgressCommand(new QuestAcceptRequestPacket { QuestId = quest }, timeout) ||
        !TestGameClient.WaitFor(() => client.GetQuestStatus(quest) == 1 && client.ProgressRevision > before, timeout))
        throw new InvalidOperationException("Quest update and revision advance were not observed.");
}
else if (!TestGameClient.WaitFor(() => client.GetQuestStatus(quest) == 1, timeout))
    throw new InvalidOperationException("The new session did not read back the active quest.");

Console.WriteLine(JsonSerializer.Serialize(new { quest, questStatus = client.GetQuestStatus(quest), previousRevision = before,
    revision = client.ProgressRevision, zone = client.ZoneBindings[^1].ZoneId }));

static string ReadSetting(string name)
    => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing local fixture setting {name}.");

namespace Seamless.E2ETests
{
    // The linked E2E client exposes overloads for its process-owning fixture.
    // This driver uses only the endpoint overload.
    internal sealed record TestCluster(int GatewayUdpPort, string ConnectionKey)
    {
        internal string DumpAll() => "Check the local fixture logs.";
    }

    internal static class TestPaths
    {
        internal static void StartNetManager(NetManager manager)
        {
            if (!manager.Start())
                throw new InvalidOperationException("The local UDP client could not start.");
        }
    }
}
