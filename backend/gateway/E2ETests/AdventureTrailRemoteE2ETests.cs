using Auth.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;

namespace Seamless.E2ETests;

/// <summary>
/// remote 成果物（ProgressServer + Redis + remote Gateway）で AdventureTrail Zone の
/// permit → 採取 → 合成 → 装備 → 依頼人報告 → 守護者撃破（durable zone-event 経由の 30 EXP）を
/// 通す E2E テスト。プラン §3 B6 の残り。
///
/// <see cref="MultiGatewayTestCluster.StartAsync"/> で ProgressServer を含む
/// remote Gateway クラスタを起動し、<see cref="FakeZoneServer"/> が Zone 側の検証を再現する。
/// </summary>
[Collection(MultiGatewayE2ECollection.Name)]
public sealed class AdventureTrailRemoteE2ETests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(35));
    private const string Password = "correct-horse-battery";

    // gate 2 昇格（2026-09-16）で常時有効 (docs/gate2-v2-verification-checklist_20260915.md G2-07)。
    [Fact]
    public async Task FullAdventureJourney_Permit_Gather_Craft_Equip_QuestReport_GuardianKill_30EXP()
    {
        await using MultiGatewayTestCluster cluster = await MultiGatewayTestCluster.StartAsync();

        // AdventureTrail Zone（crafting station / requester NPC / gather node / guardian spawn）を
        // remote モード（Channel 3 + fixed MTU + ZoneRegister2）で起動する。
        using FakeZoneServer adventureZone = FakeZoneServer.Start(cluster, 0, "AdventureTrail",
            zoneIntId: 40, isAdventureMode: true, isRemoteMode: true);
        Assert.True(adventureZone.WaitForRegistration(Timeout), "Zone registration timed out: " + cluster.DumpAll());

        (string userId, string token) = await RegisterAndLoginAsync(cluster, "adventure-remote");
        using TestGameClient client = TestGameClient.Create();

        // 1. SessionHello2 (protocolVersion: 2) でリモート Gateway に接続しセッション開始
        Assert.True(client.StartSession("127.0.0.1", cluster.GatewayUdpPorts[0],
            cluster.ConnectionKey, userId, token, adventureZone.ZoneName, Timeout, protocolVersion: 2) == SessionOutcome.Accepted,
            $"Session rejected: {client.RejectionReason}. Dump: {cluster.DumpAll()}");
        Assert.True(adventureZone.WaitForJoin(client.SessionId, Timeout), cluster.DumpAll());

        // 冒険 permit が発行されていることを確認
        Assert.True(TestGameClient.WaitFor(
            () => client.AdventurePermits.Count >= 1 &&
                  client.AdventurePermits.Last().IsAdventureMode,
            Timeout), "初回の permit が揃いません。" + Environment.NewLine + cluster.DumpAll());

        // Gateway は直前の冒険操作の後処理（Progress 同期）が終わるまで次の操作を NotReady で返す。
        // NotReady は未記録・retryable な一時結果なので、同じ操作キーのまま再送して終端結果を待つ。
        // 「結果が返らない」失敗を Client / Gateway / Zone のどこで止まったか切り分けるための診断。
        string Diagnose(string executionId)
        {
            var builder = new System.Text.StringBuilder();
            builder.AppendLine($"executionId={executionId}");
            builder.AppendLine(client.DescribeState());
            builder.AppendLine("FakeZone diagnostics:");
            builder.AppendLine(adventureZone.SessionDiagnostics);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            for (int index = 0; index < cluster.GatewayMetricsPorts.Length; index++)
            {
                try
                {
                    string metrics = http.GetStringAsync($"http://127.0.0.1:{cluster.GatewayMetricsPorts[index]}/metrics").GetAwaiter().GetResult();
                    builder.AppendLine($"Gateway-{index} adventure metrics:");
                    foreach (string line in metrics.Split('\n').Where(line => line.Contains("Adventure", StringComparison.Ordinal) && !line.StartsWith('#')))
                        builder.AppendLine("  " + line.TrimEnd());
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
                {
                    builder.AppendLine($"Gateway-{index} metrics unavailable: {exception.GetType().Name}");
                }
            }
            return builder.ToString() + cluster.DumpAll();
        }

        AdventureOperationResultPacket SendUntilTerminal(Action send, string executionId, string label)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            int received = 0;
            while (true)
            {
                TimeSpan remaining = Timeout - deadline.Elapsed;
                Assert.True(remaining > TimeSpan.Zero, $"{label} が全体 timeout 内に確定しません。" + Environment.NewLine + Diagnose(executionId));
                send();
                Assert.True(TestGameClient.WaitFor(
                    () => client.AdventureResults.Count(result => result.InteractionExecutionId == executionId) > received,
                    remaining), $"{label} の結果が返りません。" + Environment.NewLine + Diagnose(executionId));
                AdventureOperationResultPacket result = client.AdventureResults
                    .Where(result => result.InteractionExecutionId == executionId)
                    .ElementAt(received++);
                if (!result.Succeeded && result.ResultCode == "NotReady")
                {
                    Assert.True(result.Retryable);
                    Assert.False(result.SequenceConsumed);
                    Thread.Sleep(100);
                    continue;
                }
                return result;
            }
        }

        // 2. iron_ore × 3 を Gather する
        int operationSequence = 1;
        async Task GatherItemAsync(string nodeId, string itemId, int targetCount)
        {
            while (client.GetInventoryItemCount(itemId) < targetCount)
            {
                AdventureOperationPermitPacket permit = client.AdventurePermits.Last();
                long sentSequence = client.NextSequence;
                string executionId = Guid.NewGuid().ToString("N");
                var request = new AdventureInteractionRequestPacket
                {
                    NodeId = nodeId,
                    InteractionKind = 3,
                    InteractionExecutionId = executionId,
                    AdventureOperationPermit = permit.AdventureOperationPermit,
                    OperationSequence = operationSequence++,
                    SessionId = client.SessionId,
                    ZoneInstanceId = adventureZone.ZoneManagerId,
                    TransferGeneration = 0,
                    Operation = "Gather",
                    ProtocolVersion = 2,
                    CommandEpoch = client.CommandEpoch,
                    Sequence = sentSequence,
                    ExpectedProgressRevision = client.ProgressRevision,
                };

                // Gateway は inventory 更新、terminal、操作結果の順に送る。次操作の前にこれらを
                // すべて待ち、同じ sequence の別 command を作らない。
                AdventureOperationResultPacket result = SendUntilTerminal(() => client.Send(request), executionId, $"{itemId} 採取");
                Assert.True(TestGameClient.WaitFor(() => client.NextSequence > sentSequence, Timeout),
                    $"{itemId} 採取の terminal (Sequence 前進) が届きません。" + Environment.NewLine + cluster.DumpAll());
                if (result.Succeeded)
                {
                    Assert.Equal("Gathered", result.ResultCode);
                    continue;
                }

                // Cooldown は保存済みの終端結果で sequence を消費する。Gateway が公開する2秒の
                // contract を越えてから、新しい sequence と execution id で次の採取を送る。
                Assert.Equal("Cooldown", result.ResultCode);
                Assert.True(result.SequenceConsumed);
                Thread.Sleep(TimeSpan.FromMilliseconds(2100));
            }

            Assert.True(client.GetInventoryItemCount(itemId) >= targetCount,
                $"{itemId} {targetCount} 個の採取が完了しません。Count={client.GetInventoryItemCount(itemId)}" +
                Environment.NewLine + cluster.DumpAll());
        }

        for (int i = 1; i <= 3; i++)
        {
            await GatherItemAsync("trail_grassland_iron_ore_01", "material_iron_ore", i);
        }

        // 3. fiber × 2 を Gather する
        for (int i = 1; i <= 2; i++)
        {
            await GatherItemAsync("trail_grassland_fiber_01", "material_fiber", i);
        }

        // 4. 合成（crafting station, InteractionKind=2）
        {
            AdventureOperationPermitPacket permit = client.AdventurePermits.Last();
            long sentSequence = client.NextSequence;
            string executionId = Guid.NewGuid().ToString("N");
            var request = new AdventureInteractionRequestPacket
            {
                NodeId = "trail_village_crafting_station",
                InteractionKind = 2,
                InteractionExecutionId = executionId,
                AdventureOperationPermit = permit.AdventureOperationPermit,
                OperationSequence = operationSequence++,
                SessionId = client.SessionId,
                ZoneInstanceId = adventureZone.ZoneManagerId,
                TransferGeneration = 0,
                Operation = "Craft",
                ProtocolVersion = 2,
                CommandEpoch = client.CommandEpoch,
                Sequence = sentSequence,
                ExpectedProgressRevision = client.ProgressRevision,
            };
            // terminal は Gateway が冒険操作の pending を解放する前に送信される。Craft の結果を
            // 確認せずに次の Equip を送ると、後続要求が pending 中として NotReady になり得るため、
            // Gather と同じくこの execution の終端結果まで待ってから進める。
            AdventureOperationResultPacket craftResult = SendUntilTerminal(() => client.Send(request), executionId, "craft 操作");
            Assert.True(craftResult.Succeeded, $"craft 操作が失敗しました: {craftResult.ResultCode} ({craftResult.Message})" +
                Environment.NewLine + cluster.DumpAll());
            Assert.Equal("Crafted", craftResult.ResultCode);
            Assert.True(TestGameClient.WaitFor(
                () => client.GetInventoryItemCount("armor_trail") >= 1,
                Timeout), "craft 操作の結果が返りません。" + Environment.NewLine + cluster.DumpAll());
            // inventory 更新は terminal より先に届くため、次操作が Sequence を読む前に
            // この操作の terminal 到着（NextSequence 前進）を待つ（GatherItemAsync 参照）。
            Assert.True(TestGameClient.WaitFor(() => client.NextSequence > sentSequence, Timeout),
                "craft の terminal (Sequence 前進) が届きません。" + Environment.NewLine + cluster.DumpAll());
        }

        // 4.5 装備（Equip）
        {
            int? armorSlot = client.GetInventorySlotOfItem("armor_trail");
            Assert.NotNull(armorSlot);
            AdventureOperationPermitPacket permit = client.AdventurePermits.Last();
            long sentSequence = client.NextSequence;
            string executionId = Guid.NewGuid().ToString("N");
            var request = new EquipmentEquipRequestPacket
            {
                SlotIndex = armorSlot.Value,
                ProtocolVersion = 2,
                CommandEpoch = client.CommandEpoch,
                Sequence = sentSequence,
                ExpectedProgressRevision = client.ProgressRevision,
                AdventureOperationPermit = permit.AdventureOperationPermit,
                OperationSequence = operationSequence++,
                InteractionExecutionId = executionId,
                SessionId = client.SessionId,
                ZoneInstanceId = adventureZone.ZoneManagerId,
                TransferGeneration = 0,
            };
            // NotReady は ProgressServer の未記録の一時結果であり、同じ操作キーを再送する契約。
            // sequence を進めたり別 execution を作らず、実際の終端を受け取るまで再試行する。
            AdventureOperationResultPacket equipResult = SendUntilTerminal(() => client.Send(request), executionId, "equip 操作");
            Assert.True(equipResult.Succeeded, $"equip 操作が失敗しました: {equipResult.ResultCode} ({equipResult.Message})" +
                Environment.NewLine + cluster.DumpAll());
            Assert.Equal("Equipped", equipResult.ResultCode);
            // AdventureOperationResult は terminal と独立した packet で先着し得るため、次操作が
            // Sequence を読む前にこの操作の terminal 到着（NextSequence 前進）を待つ。
            Assert.True(TestGameClient.WaitFor(() => client.NextSequence > sentSequence, Timeout),
                "equip の terminal (Sequence 前進) が届きません。" + Environment.NewLine + cluster.DumpAll());
        }

        // 5. Requester NPC で quest 報告 / 受注（InteractionKind=1）
        {
            AdventureOperationPermitPacket permit = client.AdventurePermits.Last();
            string questOp = client.GetQuestStatus("q_trail_preparation") == 2 ? "ClaimQuestReward" : "AcceptQuest";
            string executionId = Guid.NewGuid().ToString("N");
            var request = new AdventureInteractionRequestPacket
            {
                NodeId = "trail_village_requester",
                InteractionKind = 1,
                InteractionExecutionId = executionId,
                AdventureOperationPermit = permit.AdventureOperationPermit,
                OperationSequence = operationSequence++,
                SessionId = client.SessionId,
                ZoneInstanceId = adventureZone.ZoneManagerId,
                TransferGeneration = 0,
                Operation = questOp,
                ProtocolVersion = 2,
                CommandEpoch = client.CommandEpoch,
                Sequence = client.NextSequence,
                ExpectedProgressRevision = client.ProgressRevision,
            };
            AdventureOperationResultPacket questResult = SendUntilTerminal(() => client.Send(request), executionId, "requester NPC での quest 操作");
            Assert.True(questResult.Succeeded && questResult.ResultCode is "QuestUpdated" or "QuestAccepted" or "QuestClaimed",
                $"quest 操作が失敗しました: {questResult.ResultCode} ({questResult.Message})" + Environment.NewLine + cluster.DumpAll());
        }

        // 6. 守護者撃破（durable zone-event 経由の 30 EXP）
        // ZoneEventTransportBridge の lease 検証は 3 秒でタイムアウトすると本体側リトライなしで
        // その回だけ黙って握り潰され、Terminal ACK が永久に返らなくなる（CI の混雑した runner で
        // lease validate の HTTP 往復が偶発的に 3 秒を超えると再現）。event は EventId で冪等なので、
        // 同じ eventId のまま複数回再送して確実に届ける（固定 sleep の延長や assert の緩和ではない）。
        long experienceBefore = client.Experience;
        string eventId = Guid.NewGuid().ToString("D");
        bool terminalReceived = false;
        for (int attempt = 0; attempt < 4 && !terminalReceived; attempt++)
        {
            await adventureZone.ReportGuardianKillRemoteAsync(
                client.SessionId,
                cluster.ZoneManagerAddress(0),
                cluster.ZoneOutboxLeaseActiveSecret,
                enemyId: "enemy_trail_guardian",
                guardianKillSequence: 301,
                eventId: eventId);
            terminalReceived = adventureZone.WaitForTerminal(eventId, TimeSpan.FromSeconds(10));
        }

        // Zone 側で Channel 3 の Terminal ACK を受信できること
        Assert.True(terminalReceived,
            "Guardian kill の Terminal ACK がゾーンに返りません。" + Environment.NewLine + cluster.DumpAll());

        // クライアント側で 30 EXP が反映されること
        Assert.True(TestGameClient.WaitFor(
            () => client.Experience >= experienceBefore + 30,
            Timeout), $"Guardian 撃破の 30 EXP が反映されません。" +
            $" Before={experienceBefore} Current={client.Experience}" +
            Environment.NewLine + cluster.DumpAll());
    }

    private static async Task<(string UserId, string Token)> RegisterAndLoginAsync(
        MultiGatewayTestCluster cluster, string usernamePrefix)
    {
        (GrpcChannel channel, AuthService.AuthServiceClient authClient) = cluster.CreateAuthClient();
        using (channel)
        {
            string username = usernamePrefix + "-" + Guid.NewGuid().ToString("N")[..12];
            RegisterReply registration = await authClient.RegisterAsync(
                new RegisterRequest { Username = username, Password = Password });
            Assert.True(registration.Success, registration.Error);
            LoginReply login = await authClient.LoginAsync(
                new LoginRequest { Username = username, Password = Password });
            Assert.True(login.Success, login.Error);
            return (login.UserId, login.AuthToken);
        }
    }
}
