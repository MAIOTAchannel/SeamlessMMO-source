using Auth.V1;
using Backend.Shared;
using Grpc.Net.Client;
using System.Net.Http;

namespace Seamless.E2ETests;

/// <summary>
/// Auth → Gateway → Zone を実プロセスで通す最小のスモークテスト
/// （docs/system-gap-analysis.md 5.2）。
///
/// 3 サーバーはクラス単位で 1 度だけ起動し、各テストは独立したユーザーで動かす。
/// 起動と待ち受けに数秒かかるため、テストごとに立て直すと現実的な時間で回らない。
/// </summary>
public sealed class AuthToGatewayE2ETests : IDisposable
{
    // Zone 切断検知（LiteNetLib の disconnect timeout）+ 再配置まで含む待ち。hosted runner では 20 秒を超えることがある。
    private static readonly TimeSpan Timeout = TestTimeouts.Scaled(TimeSpan.FromSeconds(45));
    private const string Password = "correct-horse-battery";

    private readonly TestCluster _cluster;

    public AuthToGatewayE2ETests()
    {
        _cluster = TestCluster.Start();
    }

    public void Dispose() => _cluster.Dispose();

    [Fact]
    public void AuthenticatedGameplayReachesZoneAfterCurrentEntityBinding()
    {
        using var http = new HttpClient();
        long Rejections()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_cluster.GatewayMetricsPort}/metrics");
            using var response = http.Send(request);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(response.Content.ReadAsStream());
            const string prefix = "gateway_gameplay_sender_rejections_total ";
            while (reader.ReadLine() is { } line)
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                    return (long)double.Parse(line.AsSpan(prefix.Length), System.Globalization.CultureInfo.InvariantCulture);
            return 0;
        }
        const int entity = 1234;
        static NetworkPackets.Entity.PlayerInterestSettingsPacket Interest(int distance) =>
            new() { EntityId = entity, VisibilityDistance = distance, MaxOtherPlayers = 3 };

        using var guest = TestGameClient.Create();
        guest.ConnectWithoutSession(_cluster);
        var before = Rejections();
        guest.SendGameplay(Interest(10)); // No zone is registered yet.
        Assert.True(TestGameClient.WaitFor(() => Rejections() == before + 1, Timeout));

        using var zone = FakeZoneServer.Start(_cluster);
        var received = zone.ObserveGameplay();

        var (user, token) = RegisterAndLogin(NewUsername());
        using var client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, user, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count > 0, Timeout));
        client.SendGameplay(Interest(20));
        Assert.True(TestGameClient.WaitFor(() => Rejections() == before + 2, Timeout));
        Assert.Empty(received);

        zone.SendEntityBinding(client.SessionId, entity);
        // An ordered control reply after the binding confirms Gateway has consumed it.
        byte[] barrier = { 11, 22, 33 };
        zone.SendTargetedPayload(client.SessionId, 0, barrier);
        Assert.True(TestGameClient.WaitFor(() => client.GameplayPayloads.Any(p => p.SequenceEqual(barrier)), Timeout));
        guest.SendGameplay(Interest(25));
        Assert.True(TestGameClient.WaitFor(() => Rejections() == before + 3, Timeout));
        Assert.Empty(received);
        client.SendGameplay(new SessionHelloTradePacket());
        var expected = client.SendGameplay(Interest(30));
        Assert.True(TestGameClient.WaitFor(() => !received.IsEmpty, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => Rejections() == before + 4, Timeout));
        Assert.Equal(expected, Assert.Single(received));
    }

    // -------------------------------------------------------------------------
    // 認証
    // -------------------------------------------------------------------------

    [Fact]
    public void RegisterThenLoginIssuesAUsableToken()
    {
        (string userId, string token) = RegisterAndLogin(NewUsername());

        Assert.NotEmpty(userId);
        Assert.True(AuthTokenCodec.TryValidate(
            token, _cluster.AuthTokenSecret, DateTimeOffset.UtcNow, out AuthTokenClaims claims));
        Assert.Equal(userId, claims.UserId);
        Assert.Equal(AuthTokenVersion.V3, claims.Version);
        Assert.True(claims.HasStableAuthSessionId);
    }

    [Fact]
    public void RegisterAndEachNewLoginIssueDistinctStableAuthSessionIds()
    {
        string username = NewUsername();
        (GrpcChannel channel, AuthService.AuthServiceClient client) = _cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply registration = client.Register(new RegisterRequest { Username = username, Password = Password });
            Assert.True(registration.Success, registration.Error);
            LoginReply firstLogin = client.Login(new LoginRequest { Username = username, Password = Password });
            Assert.True(firstLogin.Success, firstLogin.Error);
            LoginReply secondLogin = client.Login(new LoginRequest { Username = username, Password = Password });
            Assert.True(secondLogin.Success, secondLogin.Error);

            Assert.True(AuthTokenCodec.TryValidate(
                registration.AuthToken, _cluster.AuthTokenSecret, DateTimeOffset.UtcNow, out AuthTokenClaims registrationClaims));
            Assert.True(AuthTokenCodec.TryValidate(
                firstLogin.AuthToken, _cluster.AuthTokenSecret, DateTimeOffset.UtcNow, out AuthTokenClaims firstLoginClaims));
            Assert.True(AuthTokenCodec.TryValidate(
                secondLogin.AuthToken, _cluster.AuthTokenSecret, DateTimeOffset.UtcNow, out AuthTokenClaims secondLoginClaims));

            Assert.All(new[] { registrationClaims, firstLoginClaims, secondLoginClaims },
                claims => Assert.True(claims.HasStableAuthSessionId));
            Assert.NotEqual(registrationClaims.AuthSessionId, firstLoginClaims.AuthSessionId);
            Assert.NotEqual(firstLoginClaims.AuthSessionId, secondLoginClaims.AuthSessionId);
        }
    }

    [Fact]
    public void LoginWithAWrongPasswordFailsWithoutRevealingTheAccount()
    {
        string username = NewUsername();
        RegisterAndLogin(username);

        (GrpcChannel channel, AuthService.AuthServiceClient client) = _cluster.CreateAuthClient();
        using (channel)
        {
            LoginReply wrongPassword = client.Login(new LoginRequest { Username = username, Password = "wrong-password" });
            LoginReply unknownUser = client.Login(new LoginRequest { Username = NewUsername(), Password = Password });

            Assert.False(wrongPassword.Success);
            Assert.False(unknownUser.Success);
            // 存在するアカウントと存在しないアカウントで文言を変えない。
            Assert.Equal(wrongPassword.Error, unknownUser.Error);
        }
    }

    [Fact]
    public void RepeatedFailuresAreRateLimited()
    {
        string username = NewUsername();
        RegisterAndLogin(username);

        (GrpcChannel channel, AuthService.AuthServiceClient client) = _cluster.CreateAuthClient();
        using (channel)
        {
            string? lastError = null;
            for (int attempt = 0; attempt < 15; attempt++)
            {
                LoginReply reply = client.Login(new LoginRequest { Username = username, Password = "wrong-password" });
                Assert.False(reply.Success);
                lastError = reply.Error;

                if (reply.Error.Contains("Too many attempts", StringComparison.Ordinal))
                    return;
            }

            Assert.Fail($"連続失敗が絞り込まれませんでした。最後の応答: {lastError}\n{_cluster.DumpAll()}");
        }
    }

    // -------------------------------------------------------------------------
    // Gateway のセッション確立
    // -------------------------------------------------------------------------

    [Fact]
    public void ValidTokenAndRegisteredZoneEstablishASession()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        SessionOutcome outcome = client.StartSession(_cluster, userId, token);

        Assert.True(outcome == SessionOutcome.Accepted,
            $"セッションが確立しませんでした（{outcome}: {client.RejectionReason}）。\n{_cluster.DumpAll()}");
        Assert.NotEmpty(client.SessionId);

        Assert.True(zone.WaitForRegistration(Timeout), $"ゾーンが登録されませんでした。\n{_cluster.DumpAll()}");
        Assert.True(zone.WaitForAnyJoin(Timeout), $"ゾーンへ参加が通知されませんでした。\n{_cluster.DumpAll()}");
        Assert.Contains(client.SessionId, zone.JoinedSessionIds);

        // セッション確立直後に初期ステータスが配信される。
        Assert.True(TestGameClient.WaitFor(() => client.Level > 0, Timeout), _cluster.DumpAll());
        Assert.Equal(1, client.Level);
    }

    [Fact]
    public void ReadyAndFullySyncedNormalSession_GetsAnExplicitDisabledAdventurePermit()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.Level == 1, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count == 1, Timeout), _cluster.DumpAll());

        AdventureOperationPermitPacket permit = Assert.Single(client.AdventurePermits);
        Assert.False(permit.IsAdventureMode);
        Assert.Empty(permit.AdventureOperationPermit);
    }

    [Fact]
    public void AdventureTrailNearGather_IsVerifiedByCurrentZone_AndCommitsOnce()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster, zoneName: "AdventureTrailGrassland", zoneIntId: 12,
            isAdventureMode: true);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token, "AdventureTrailGrassland"));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count == 1, Timeout), _cluster.DumpAll());
        AdventureOperationPermitPacket permit = Assert.Single(client.AdventurePermits);
        var request = new AdventureInteractionRequestPacket
        {
            NodeId = "trail_grassland_iron_ore_01", InteractionKind = 3, InteractionExecutionId = Guid.NewGuid().ToString("N"),
            AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 1, SessionId = client.SessionId,
            ZoneInstanceId = zone.ZoneManagerId, TransferGeneration = 0, Operation = "Gather",
        };
        // remote Gateway は protocol v2 の command metadata（CommandEpoch、Sequence、期待リビジョン）を要求する。
        _ = client.SendProgressCommand(request);
        Assert.True(TestGameClient.WaitFor(() => client.AdventureResults.Count == 1, Timeout), _cluster.DumpAll());
        AdventureOperationResultPacket first = Assert.Single(client.AdventureResults);
        Assert.True(first.Succeeded);
        Assert.True(first.SequenceConsumed);
        // 同じ command（同じ Sequence）の再送は、確定済みの結果を返すだけで二重に確定しない。
        client.Send(request);
        Assert.True(TestGameClient.WaitFor(() => client.AdventureResults.Count == 2, Timeout), _cluster.DumpAll());
        Assert.All(client.AdventureResults, result => Assert.Equal("Gathered", result.ResultCode));
    }

    [Fact]
    public void AdventureTrailZoneRejection_DoesNotConsumeTheSequenceAndAllowsTheNextOperation()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster, zoneName: "AdventureTrailGrassland", zoneIntId: 12,
            isAdventureMode: true);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token, "AdventureTrailGrassland"));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count == 1, Timeout), _cluster.DumpAll());
        AdventureOperationPermitPacket permit = Assert.Single(client.AdventurePermits);

        // Zone の検証で拒否される操作は Sequence を進めないので、terminal は待たない（短い期限で戻る）。
        _ = client.SendProgressCommand(new AdventureInteractionRequestPacket
        {
            NodeId = "not-a-node", InteractionKind = 3, InteractionExecutionId = Guid.NewGuid().ToString("N"),
            AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 1, SessionId = client.SessionId,
            ZoneInstanceId = zone.ZoneManagerId, TransferGeneration = 0, Operation = "Gather",
        }, TimeSpan.FromMilliseconds(100));
        Assert.True(TestGameClient.WaitFor(() => client.AdventureResults.Count == 1, Timeout), _cluster.DumpAll());
        AdventureOperationResultPacket rejected = Assert.Single(client.AdventureResults);
        Assert.False(rejected.Succeeded);
        Assert.Equal("InvalidNode", rejected.ResultCode);
        // remote では Zone 検証の拒否は ProgressServer に記録されないので Sequence を消費しない。
        // 次の操作は同じ Sequence で送られ、そのまま受理される。
        Assert.False(rejected.SequenceConsumed);

        _ = client.SendProgressCommand(new AdventureInteractionRequestPacket
        {
            NodeId = "trail_grassland_iron_ore_01", InteractionKind = 3, InteractionExecutionId = Guid.NewGuid().ToString("N"),
            AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 2, SessionId = client.SessionId,
            ZoneInstanceId = zone.ZoneManagerId, TransferGeneration = 0, Operation = "Gather",
        });
        Assert.True(TestGameClient.WaitFor(() => client.AdventureResults.Count == 2, Timeout), _cluster.DumpAll());
        AdventureOperationResultPacket succeeded = client.AdventureResults.Last();
        Assert.True(succeeded.Succeeded);
        Assert.Equal("Gathered", succeeded.ResultCode);
    }

    [Fact]
    public void AdventureTrailLegacyGatherCraftAcceptAndClaim_CannotBypassZoneVerification()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster, zoneName: "AdventureTrailGrassland", zoneIntId: 12,
            isAdventureMode: true);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token, "AdventureTrailGrassland"));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.GetQuestStatus("q_trail_preparation") == 0, Timeout), _cluster.DumpAll());
        int ironBefore = client.GetInventoryItemCount("material_iron_ore");
        int armorBefore = client.GetInventoryItemCount("armor_trail");

        client.Send(new GatherRequestPacket { GatherNodeId = "material_iron_ore" });
        client.Send(new CraftRequestPacket { RecipeId = "recipe_trail_armor" });
        client.Send(new QuestAcceptRequestPacket { QuestId = "q_trail_preparation" });
        client.Send(new QuestClaimRequestPacket { QuestId = "q_trail_preparation" });

        Assert.False(TestGameClient.WaitFor(
            () => client.GetQuestStatus("q_trail_preparation") != 0 ||
                  client.GetInventoryItemCount("material_iron_ore") != ironBefore ||
                  client.GetInventoryItemCount("armor_trail") != armorBefore,
            TimeSpan.FromMilliseconds(750)),
            "Adventure zone で legacy packet が quest または inventory を変更してはいけません。");
    }

    [Fact]
    public void SkillUse_ZoneSuccess_ConfirmsCooldownBackToClient()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster, autoRespondToSkillExecutions: true);
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        Assert.True(
            client.StartSession(_cluster, userId, token) == SessionOutcome.Accepted,
            $"セッションが確立しませんでした: {client.RejectionReason}{Environment.NewLine}{_cluster.DumpAll()}");
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), $"Zone 参加通知を受信できませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
        Assert.True(TestGameClient.WaitFor(() => client.Level == 1, Timeout), _cluster.DumpAll());

        client.Send(new SkillUseRequestPacket { SkillId = "skill_power_strike" });

        Assert.True(
            TestGameClient.WaitFor(
                () => zone.ExecutedSkills.Any(skill => skill.SessionId == client.SessionId && skill.SkillId == "skill_power_strike"),
                Timeout),
            $"Gateway から Zone へスキル実行が届きませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
        FakeZoneServer.SkillExecutionNotice execution = Assert.Single(
            zone.ExecutedSkills,
            skill => skill.SessionId == client.SessionId && skill.SkillId == "skill_power_strike");
        Assert.True(execution.ExecutionId > 0);

        Assert.True(
            TestGameClient.WaitFor(
                () => client.SkillStates.Any(skill =>
                    skill.SkillId == "skill_power_strike" && skill.RemainingCooldownSeconds > 0f),
                Timeout),
            $"Zone 成功後のクールダウン状態がクライアントへ届きませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
    }

    [Fact]
    public void TamperedAndExpiredTokensAreRejected()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string userId, string token) = RegisterAndLogin(NewUsername());

        string tampered = token[..^4] + "AAAA";
        string foreign = AuthTokenCodec.Issue(
            userId, DateTimeOffset.UtcNow, TimeSpan.FromHours(1), "some-other-secret");
        string expired = AuthTokenCodec.Issue(
            userId, DateTimeOffset.UtcNow.AddHours(-2), TimeSpan.FromHours(1), _cluster.AuthTokenSecret);

        foreach (string bad in new[] { tampered, foreign, expired, "dev-token", string.Empty })
        {
            using TestGameClient client = TestGameClient.Create();
            SessionOutcome outcome = client.StartSession(_cluster, userId, bad);

            Assert.True(outcome == SessionOutcome.Rejected,
                $"不正なトークンが受理されました（{outcome}）: '{Describe(bad)}'\n{_cluster.DumpAll()}");
            Assert.Contains("Invalid remote authentication", client.RejectionReason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ClaimingAnotherUsersIdIsRejected()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string victimUserId, _) = RegisterAndLogin(NewUsername());
        (_, string attackerToken) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        SessionOutcome outcome = client.StartSession(_cluster, victimUserId, attackerToken);

        Assert.True(outcome == SessionOutcome.Rejected,
            $"他人のユーザー ID を名乗る接続が受理されました（{outcome}）。\n{_cluster.DumpAll()}");
    }

    // -------------------------------------------------------------------------
    // ゾーン登録の境界
    // -------------------------------------------------------------------------

    [Fact]
    public void ZoneWithAWrongServerSecretIsRejectedAndDisconnected()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster, serverSecretOverride: "not-the-server-secret");
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        SessionOutcome outcome = client.StartSession(
            _cluster, userId, token, timeout: TimeSpan.FromSeconds(12));

        // 偽ゾーンは Gateway の Hello を照合できず ZoneRegister を返さないため、
        // セッションは確立しない。Gateway 側もそのゾーンを登録しない。
        Assert.False(zone.IsRegistered, $"不正なシークレットのゾーンが登録されました。\n{_cluster.DumpAll()}");
        Assert.NotEqual(SessionOutcome.Accepted, outcome);
    }

    [Fact]
    public void ZoneThatPresentsAWrongSecretIsDisconnectedByTheGateway()
    {
        // Gateway 側の照合を通らない ZoneRegister を送るゾーン。
        // 本物のシークレットで Hello を受けつつ、登録には別の値を出す。
        using var zone = MismatchedZone.Start(_cluster);
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        client.StartSession(_cluster, userId, token, timeout: TimeSpan.FromSeconds(12));

        Assert.True(zone.WaitForRejectionOrDisconnect(Timeout),
            $"不正なゾーン登録が拒否されませんでした。\n{_cluster.DumpAll()}");
    }

    [Fact]
    public void TwoClientsCanJoinTheSameZone()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string firstUserId, string firstToken) = RegisterAndLogin(NewUsername());
        (string secondUserId, string secondToken) = RegisterAndLogin(NewUsername());

        using TestGameClient first = TestGameClient.Create();
        using TestGameClient second = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, first.StartSession(_cluster, firstUserId, firstToken));
        Assert.Equal(SessionOutcome.Accepted, second.StartSession(_cluster, secondUserId, secondToken));

        Assert.True(zone.WaitForJoin(first.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(zone.WaitForJoin(second.SessionId, Timeout), _cluster.DumpAll());
        Assert.NotEqual(first.SessionId, second.SessionId);
    }

    [Fact]
    public void DisconnectingNotifiesTheZoneAndReconnectingRestoresProgress()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string userId, string token) = RegisterAndLogin(NewUsername());

        string firstSessionId;
        using (TestGameClient client = TestGameClient.Create())
        {
            Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
            firstSessionId = client.SessionId;

            _ = client.SendProgressCommand(new CharacterClassChangeRequestPacket { Class = 3 });   // Ranger
            Assert.True(
                TestGameClient.WaitFor(() => client.CharacterClass == 3, Timeout),
                _cluster.DumpAll());
        }

        // 切断はゾーンへ通知され、ゾーン側がエンティティを片付けられる。
        Assert.True(
            TestGameClient.WaitFor(() => zone.LeftSessionIds.Contains(firstSessionId), Timeout),
            $"切断がゾーンへ通知されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");

        // 同じアカウントで繋ぎ直すと、別セッションでも進行は同じ。
        // remote Gateway は前のセッションの通常 close が終わるまで新しいセッションを受け付けない。
        // セッション ID は認証セッションから決まるので、同じトークンで繋ぎ直すと同じ ID になる。
        using (TestGameClient reconnected = TestGameClient.StartSessionUntilAccepted(_cluster, userId, token, Timeout))
        {
            Assert.True(
                TestGameClient.WaitFor(() => reconnected.CharacterClass == 3, Timeout),
                $"再接続で進行が復元されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
        }
    }

    [Fact]
    public void SeamlessTransferMovesTheSessionToTheOtherZone()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(_cluster, "Zone_North", zoneIntId: 2);
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(origin.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout),
            "初期 binding ACK 完了前に seamless transfer を始めてはならない。" + Environment.NewLine + _cluster.DumpAll());

        // 境界通過の代わりに、権威ゾーンから移動を要求する。
        origin.RequestTransfer(client.SessionId, destination.ZoneName);

        Assert.True(destination.WaitForJoin(client.SessionId, Timeout),
            $"移動先ゾーンへ参加が通知されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
        Assert.True(
            destination.Joins.Any(join => join.SessionId == client.SessionId && join.IsZoneTransfer),
            "移動先への参加がゾーン間移動として通知されていません。");

        // 移動元へは「移動による離脱」が通知され、クライアントは切断されない。
        Assert.True(
            TestGameClient.WaitFor(() => origin.LeftSessionIds.Contains(client.SessionId), Timeout),
            $"移動元へ離脱が通知されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
    }

    [Fact]
    public void ZoneTransfer_RoundTripsWithPositionAndVelocity()
    {
        using FakeZoneServer grassland = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer starterTown = FakeZoneServer.Start(_cluster, "StarterTown", zoneIntId: 2);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(grassland.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());

        grassland.RequestTransfer(client.SessionId, starterTown.ZoneName, 62.5f, 26.6f, -58.5f, 1.25f, -0.5f, 2.75f);
        Assert.True(starterTown.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice inbound = starterTown.Joins.Single(join =>
            join.SessionId == client.SessionId && join.IsZoneTransfer);
        Assert.Equal(62.5f, inbound.SpawnX);
        Assert.Equal(26.6f, inbound.SpawnY);
        Assert.Equal(-58.5f, inbound.SpawnZ);
        Assert.Equal(1.25f, inbound.VelocityX);
        Assert.Equal(-0.5f, inbound.VelocityY);
        Assert.Equal(2.75f, inbound.VelocityZ);

        // remote の転送は転送先の Activated2 で確定する。それまで転送先は権威ではなく、
        // そこからの転送要求は無視されるので、転送先の認証済み binding を待ってから戻りを要求する。
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            starterTown.ZoneIntId, starterTown.BootLifecycleId), Timeout), _cluster.DumpAll());
        starterTown.RequestTransfer(client.SessionId, grassland.ZoneName, 62.5f, 26.6f, -58.5f, -1f, 0.25f, -2f);
        // grassland への最初の参加は初回入場なので、転送としての参加は戻りの 1 件だけ。
        Assert.True(TestGameClient.WaitFor(() => grassland.Joins.Any(join =>
            join.SessionId == client.SessionId && join.IsZoneTransfer), Timeout),
            _cluster.DumpAll());
        FakeZoneServer.JoinNotice returned = grassland.Joins.Last(join => join.SessionId == client.SessionId && join.IsZoneTransfer);
        Assert.Equal(62.5f, returned.SpawnX);
        Assert.Equal(26.6f, returned.SpawnY);
        Assert.Equal(-58.5f, returned.SpawnZ);
        Assert.Equal(-1f, returned.VelocityX);
        Assert.Equal(0.25f, returned.VelocityY);
        Assert.Equal(-2f, returned.VelocityZ);
    }

    [Fact]
    public void ZoneCoordinateFrames_TranslatePrewarmTransferNpcAndGhostAtNonzeroOrigins()
    {
        const double sourceOriginX = 10_000_000_000_000_000d;
        const double targetOriginX = 10_000_000_000_000_002d;
        using FakeZoneServer source = FakeZoneServer.Start(_cluster, "Zone_CoordinateSource", zoneIntId: 41,
            useZoneRegister4: true, originX: sourceOriginX, originY: 20d, originZ: 300d);
        using FakeZoneServer target = FakeZoneServer.Start(_cluster, "Zone_CoordinateTarget", zoneIntId: 42,
            useZoneRegister4: true, originX: targetOriginX, originY: -10d, originZ: 50d);
        (string sourceUserId, string sourceToken) = RegisterAndLogin(NewUsername());
        (string targetUserId, string targetToken) = RegisterAndLogin(NewUsername());
        using TestGameClient sourceClient = TestGameClient.Create();
        using TestGameClient targetClient = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, sourceClient.StartSession(_cluster, sourceUserId, sourceToken, source.ZoneName));
        Assert.Equal(SessionOutcome.Accepted, targetClient.StartSession(_cluster, targetUserId, targetToken, target.ZoneName));
        Assert.True(source.WaitForJoin(sourceClient.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(target.WaitForJoin(targetClient.SessionId, Timeout), _cluster.DumpAll());

        const int ghostEntityId = 8_301;
        source.SendGhostUpdate(sourceClient.SessionId, ghostEntityId, .125f, 4f, -3f);
        Assert.True(target.WaitForGhostUpdate(ghostEntityId, Timeout), _cluster.DumpAll());
        EntityGhostUpdatePacket ghost = target.GhostUpdates.Last(packet => packet.EntityId == ghostEntityId);
        Assert.Equal(-1.875f, ghost.X);
        Assert.Equal(34f, ghost.Y);
        Assert.Equal(247f, ghost.Z);
        Assert.Equal(1, ghost.CoordinateProtocolVersion);
        Assert.Equal(targetOriginX, ghost.OriginX);

        // remote の prewarm は参加通知を送らない（接続を先に張るだけ）ので、座標の換算は以下の
        // 通常の転送・NPC の転送・戻りの転送で確かめる。
        source.RequestTransfer(sourceClient.SessionId, target.ZoneName, .125f, 4f, -3f, 1.5f, -2f, .25f);
        Assert.True(TestGameClient.WaitFor(() => target.Joins.Any(join =>
            join.SessionId == sourceClient.SessionId && join.IsZoneTransfer && !join.IsPrewarm), Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice transferred = target.Joins.Last(join =>
            join.SessionId == sourceClient.SessionId && join.IsZoneTransfer && !join.IsPrewarm);
        Assert.Equal(-1.875f, transferred.SpawnX);
        Assert.Equal(34f, transferred.SpawnY);
        Assert.Equal(247f, transferred.SpawnZ);
        Assert.Equal(1.5f, transferred.VelocityX);
        Assert.Equal(-2f, transferred.VelocityY);
        Assert.Equal(.25f, transferred.VelocityZ);
        // 戻りの転送は、転送先が Activated2 で権威になってから要求する（それまでの要求は無視される）。
        Assert.True(TestGameClient.WaitFor(() => sourceClient.HasAuthenticatedZoneBindingFor(
            target.ZoneIntId, target.BootLifecycleId), Timeout), _cluster.DumpAll());

        source.SendNpcTransfer(target.ZoneName, "Entity/Npc", .125f, 4f, -3f, 3f, 2f, -1f);
        Assert.True(target.WaitForNpcTransfer(target.ZoneName, Timeout), _cluster.DumpAll());
        NpcTransferPacket npc = target.NpcTransfers.Last(packet => packet.EntityType == "Entity/Npc");
        Assert.Equal(-1.875f, npc.SpawnX);
        Assert.Equal(34f, npc.SpawnY);
        Assert.Equal(247f, npc.SpawnZ);
        Assert.Equal(3f, npc.VelocityX);
        Assert.Equal(2f, npc.VelocityY);
        Assert.Equal(-1f, npc.VelocityZ);

        target.RequestTransfer(sourceClient.SessionId, source.ZoneName, -1.875f, 34f, 247f, -4f, .5f, 6f);
        Assert.True(TestGameClient.WaitFor(() => source.Joins.Any(join =>
            join.SessionId == sourceClient.SessionId && join.IsZoneTransfer), Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice returned = source.Joins.Last(join => join.SessionId == sourceClient.SessionId && join.IsZoneTransfer);
        Assert.Equal(.125f, returned.SpawnX);
        Assert.Equal(4f, returned.SpawnY);
        Assert.Equal(-3f, returned.SpawnZ);
        Assert.Equal(-4f, returned.VelocityX);
        Assert.Equal(.5f, returned.VelocityY);
        Assert.Equal(6f, returned.VelocityZ);
    }

    [Fact]
    public void NormalAdventureNormalTransfer_EnablesAndThenExplicitlyClearsAdventurePermit()
    {
        using FakeZoneServer normal = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer adventure = FakeZoneServer.Start(_cluster, "AdventureTrailGrassland", zoneIntId: 12,
            isAdventureMode: true);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(normal.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count == 1, Timeout), _cluster.DumpAll());
        Assert.False(client.AdventurePermits.Last().IsAdventureMode);

        normal.RequestTransfer(client.SessionId, adventure.ZoneName);
        Assert.True(adventure.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count >= 2, Timeout), _cluster.DumpAll());
        AdventureOperationPermitPacket active = client.AdventurePermits.Last();
        Assert.True(active.IsAdventureMode);
        Assert.NotEmpty(active.AdventureOperationPermit);

        adventure.RequestTransfer(client.SessionId, normal.ZoneName);
        Assert.True(
            TestGameClient.WaitFor(() => normal.Joins.Any(join => join.SessionId == client.SessionId && join.IsZoneTransfer), Timeout),
            _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.AdventurePermits.Count >= 3, Timeout), _cluster.DumpAll());
        AdventureOperationPermitPacket cleared = client.AdventurePermits.Last();
        Assert.False(cleared.IsAdventureMode);
        Assert.Empty(cleared.AdventureOperationPermit);
    }

    [Fact]
    public void ActiveZoneMovementSnapshotReachesTheClient()
    {
        using FakeZoneServer zone = FakeZoneServer.Start(_cluster);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            zone.ZoneIntId, zone.BootLifecycleId), Timeout),
            $"初期 Zone binding が認証されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");

        byte[] payload = { 0x51, 0x52 };
        // client の ACK 送信と Gateway の ACK 受理は別の UDP 処理である。current generation の
        // snapshot を短い間隔で再送し、受信できたことを Gateway 側 binding 受理の証拠にする。
        DateTime deadline = DateTime.UtcNow + Timeout;
        bool snapshotReceived = false;
        while (!snapshotReceived && DateTime.UtcNow < deadline)
        {
            zone.SendMovementSnapshot(client.SessionId, transferSequence: 0, payload);
            snapshotReceived = TestGameClient.WaitFor(
                () => client.MovementSnapshots.Any(received => received.SequenceEqual(payload)),
                TimeSpan.FromMilliseconds(100));
        }

        Assert.True(snapshotReceived,
            $"active zone の snapshot が client へ届きませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
    }

    [Fact]
    public void StaleMovementSnapshotTransferSequenceIsDropped()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(_cluster, "Zone_North", zoneIntId: 2,
            autoConfirmTransfers: false);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(origin.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout),
            $"初期 Zone binding が認証されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");

        origin.RequestTransfer(client.SessionId, destination.ZoneName);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice join = destination.Joins.Single(item => item.SessionId == client.SessionId && item.IsZoneTransfer);
        // remote の転送は TransferId と認証済み binding で識別し、移動スナップショットの世代は 0 のまま。
        // 転送は転送先の Activated2（ここでは ConfirmTransfer で送る）で確定する。
        Assert.Equal(0, join.TransferSequence);
        destination.ConfirmTransfer(client.SessionId, join.TransferSequence);
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            destination.ZoneIntId, destination.BootLifecycleId), Timeout),
            $"転送先 Zone binding が認証されませんでした。{Environment.NewLine}{_cluster.DumpAll()}");

        byte[] currentPayload = { 0x62 };
        byte[] stalePayload = { 0x61 };
        // client が binding ACK を送っただけでは Gateway の受理完了を保証しない。current generation の
        // snapshot を短い間隔で再送し、実受信を Gateway 側 ACK 完了の証拠としてから stale を検証する。
        DateTime currentSnapshotDeadline = DateTime.UtcNow + Timeout;
        bool currentSnapshotReceived = false;
        while (!currentSnapshotReceived && DateTime.UtcNow < currentSnapshotDeadline)
        {
            destination.SendMovementSnapshot(client.SessionId, join.TransferSequence, currentPayload);
            currentSnapshotReceived = TestGameClient.WaitFor(
                () => client.MovementSnapshots.Any(received => received.SequenceEqual(currentPayload)),
                TimeSpan.FromMilliseconds(100));
        }
        Assert.True(currentSnapshotReceived,
            $"current transfer generation の snapshot が届きませんでした。{Environment.NewLine}{_cluster.DumpAll()}");

        // 転送後は転送元の Zone はもう権威ではない。転送元から届いた同じ session 宛ての snapshot は、
        // transport の順序ではなく Gateway の session binding の選別で落ちることを確認する。
        origin.SendMovementSnapshotFromAnyGatewayPeer(client.SessionId, join.TransferSequence, stalePayload);
        Thread.Sleep(250);
        Assert.DoesNotContain(
            client.MovementSnapshots,
            received => received.SequenceEqual(stalePayload));
    }

    [Fact]
    public async Task SnapshotBeforeTransferReadyIsDroppedWhileControlPayloadOrderIsPreserved()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(
            _cluster,
            "Zone_North",
            zoneIntId: 2,
            autoConfirmTransfers: false);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(origin.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout),
            "初期 binding ACK 完了前に transfer を始めると、新旧 payload の順序を検証できない。" + Environment.NewLine + _cluster.DumpAll());

        origin.RequestTransfer(client.SessionId, destination.ZoneName);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice join = destination.Joins.Single(
            item => item.SessionId == client.SessionId && item.IsZoneTransfer);

        byte[] preReadySnapshot = { 0x71 };
        byte[] firstControl = { 0x72 };
        byte[] secondControl = { 0x73 };
        double inboundMovementBefore = await GatewayZoneMovementPacketCountAsync();
        destination.SendMovementSnapshot(client.SessionId, join.TransferSequence, preReadySnapshot);
        // Snapshot は channel 2/Sequenced、Ready は channel 1/ReliableOrdered なので、異なる
        // channel 間に送信順序保証はない。この fixture はここで他の channel 2 packet を送らない。
        // Gateway が snapshot を処理する単一 PollEvents 経路へ入ったことを既存 metrics で確認してから
        // Ready を送る。これにより Ready が先着して snapshot を転送後扱いにする競合を避ける。
        await WaitForGatewayZoneMovementPacketCountAsync(inboundMovementBefore + 1);
        destination.SendTargetedPayload(client.SessionId, join.TransferSequence, firstControl);
        destination.SendTargetedPayload(client.SessionId, join.TransferSequence, secondControl);
        destination.ConfirmTransfer(client.SessionId, join.TransferSequence);

        Assert.True(
            TestGameClient.WaitFor(() => client.GameplayPayloads.Any(payload => payload.SequenceEqual(secondControl)), Timeout),
            $"Ready 後に保留 control payload が届きませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
        TestGameClient.ZoneBindingNotice destinationBinding = client.ZoneBindings.Last(binding =>
            binding.ZoneId == destination.ZoneIntId && binding.BootLifecycleId == destination.BootLifecycleId);
        TestGameClient.GameplayPayloadNotice secondNotice = client.GameplayPayloadNotices.Last(notice =>
            notice.Payload.SequenceEqual(secondControl));
        Assert.True(destinationBinding.ReceiveOrder < secondNotice.ReceiveOrder,
            "新 Zone の gameplay payload は Gateway-only binding の Client ACK 後にだけ release される必要がある。");
        byte[][] orderedControl = client.GameplayPayloads
            // binding は control channel 専用になったため、ここでは Zone relay の arbitrary
            // payload 同士が元の順序を保つことを検証する。
            .SkipWhile(payload => !payload.SequenceEqual(firstControl))
            .Take(2)
            .ToArray();
        Assert.Collection(
            orderedControl,
            payload => Assert.Equal(firstControl, payload),
            payload => Assert.Equal(secondControl, payload));
        Thread.Sleep(250);
        Assert.DoesNotContain(
            client.MovementSnapshots,
            received => received.SequenceEqual(preReadySnapshot));
    }

    [Fact]
    public void ZoneTargetedPayloadCannotForgeGatewayOnlyZoneBinding()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(origin.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout), _cluster.DumpAll());

        int bindingCount = client.ZoneBindings.Count;
        int gameplayCount = client.GameplayPayloads.Count;
        origin.SendCompositeForgedZoneBindingPayload(client.SessionId, transferSequence: 0, zoneId: 777,
            bootLifecycleId: "retiring-zone-forgery");

        Thread.Sleep(300);
        Assert.Equal(bindingCount, client.ZoneBindings.Count);
        Assert.Equal(gameplayCount, client.GameplayPayloads.Count);
        Assert.Equal(0, client.RejectedGameplayZoneBindingPayloadCount);
        Assert.False(client.HasAuthenticatedZoneBindingFor(777, "retiring-zone-forgery"));
    }

    [Fact]
    public void StaleZoneBindingAcknowledgementCannotReleaseNewZonePayload()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(_cluster, "Zone_North", zoneIntId: 2,
            autoConfirmTransfers: false);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout), _cluster.DumpAll());
        client.AutomaticallyAcknowledgeZoneBindings = false;

        origin.RequestTransfer(client.SessionId, destination.ZoneName);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice join = destination.Joins.Last(item => item.SessionId == client.SessionId && item.IsZoneTransfer);
        // 転送先の payload は、転送の確定（Activated2。ここでは ConfirmTransfer で送る）と、client による
        // 新しい binding の ACK が済むまで Gateway が保留する。
        byte[] heldPayload = { 0x7A };
        destination.SendTargetedPayload(client.SessionId, join.TransferSequence, heldPayload);
        destination.ConfirmTransfer(client.SessionId, join.TransferSequence);
        Assert.True(TestGameClient.WaitFor(() => client.ZoneBindings.Any(binding =>
            binding.ZoneId == destination.ZoneIntId && binding.BootLifecycleId == destination.BootLifecycleId), Timeout));

        TestGameClient.ZoneBindingNotice currentBinding = client.ZoneBindings.Last();
        client.Send(new NetworkPackets.Zone.ZoneBindingAcknowledgedPacket
        {
            ZoneId = currentBinding.ZoneId,
            BootLifecycleId = currentBinding.BootLifecycleId,
            BindingNonce = new string('0', currentBinding.BindingNonce.Length),
        });
        Thread.Sleep(250);
        Assert.DoesNotContain(client.GameplayPayloads, payload => payload.SequenceEqual(heldPayload));

        client.Send(new NetworkPackets.Zone.ZoneBindingAcknowledgedPacket
        {
            ZoneId = currentBinding.ZoneId,
            BootLifecycleId = currentBinding.BootLifecycleId,
            BindingNonce = currentBinding.BindingNonce,
        });
        Assert.True(TestGameClient.WaitFor(() => client.GameplayPayloads.Any(payload => payload.SequenceEqual(heldPayload)), Timeout));
    }

    [Fact]
    public void UnacknowledgedZoneBindingPayloadBufferFailsClosedAtCap()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(_cluster, "Zone_North", zoneIntId: 2,
            autoConfirmTransfers: false);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout), _cluster.DumpAll());
        client.AutomaticallyAcknowledgeZoneBindings = false;
        origin.RequestTransfer(client.SessionId, destination.ZoneName);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice join = destination.Joins.Last(item => item.SessionId == client.SessionId && item.IsZoneTransfer);
        destination.ConfirmTransfer(client.SessionId, join.TransferSequence);
        Assert.True(TestGameClient.WaitFor(() => client.ZoneBindings.Any(binding => binding.ZoneId == destination.ZoneIntId), Timeout));
        for (int index = 0; index <= 128; index++)
            destination.SendTargetedPayload(client.SessionId, join.TransferSequence, new byte[] { 0x55, (byte)index });

        Assert.True(TestGameClient.WaitFor(() => !client.IsConnected, Timeout),
            "binding ACK 待ち payload の上限超過は client/session を fail-closed する必要がある。");
    }

    [Fact]
    public void UnacknowledgedZoneBindingFailsClosedAtAcknowledgementDeadline()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(_cluster, "Zone_North", zoneIntId: 2,
            autoConfirmTransfers: false);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout), _cluster.DumpAll());
        client.AutomaticallyAcknowledgeZoneBindings = false;
        origin.RequestTransfer(client.SessionId, destination.ZoneName);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice join = destination.Joins.Last(item => item.SessionId == client.SessionId && item.IsZoneTransfer);
        destination.ConfirmTransfer(client.SessionId, join.TransferSequence);
        Assert.True(TestGameClient.WaitFor(() => client.ZoneBindings.Any(binding => binding.ZoneId == destination.ZoneIntId), Timeout));

        Assert.True(TestGameClient.WaitFor(() => !client.IsConnected, TimeSpan.FromSeconds(7)),
            "binding ACK deadline を越えた session は memory を解放して fail-closed する必要がある。");
    }

    [Fact]
    public void LegacyTransferReady_IsIgnoredInRemoteProgressMode()
    {
        using FakeZoneServer origin = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using FakeZoneServer destination = FakeZoneServer.Start(_cluster, "Zone_North", zoneIntId: 2,
            autoConfirmTransfers: false);
        (string userId, string token) = RegisterAndLogin(NewUsername());
        using TestGameClient client = TestGameClient.Create();

        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            origin.ZoneIntId, origin.BootLifecycleId), Timeout), _cluster.DumpAll());

        origin.RequestTransfer(client.SessionId, destination.ZoneName);
        Assert.True(destination.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());
        FakeZoneServer.JoinNotice join = destination.Joins.Last(item => item.SessionId == client.SessionId && item.IsZoneTransfer);

        destination.SendLegacyTransferReady(client.SessionId, join.TransferSequence);
        Assert.True(TestGameClient.WaitFor(() => _cluster.DumpAll().Contains(
            $"TransferReady ignored in remote progress mode: session={client.SessionId}",
            StringComparison.Ordinal), Timeout), _cluster.DumpAll());

        Thread.Sleep(300);
        Assert.False(client.HasAuthenticatedZoneBindingFor(destination.ZoneIntId, destination.BootLifecycleId),
            "remote モードでは Legacy の TransferReadyPacket で転送が確定してはならない。");

        destination.ConfirmTransfer(client.SessionId, join.TransferSequence);
        Assert.True(TestGameClient.WaitFor(() => client.HasAuthenticatedZoneBindingFor(
            destination.ZoneIntId, destination.BootLifecycleId), Timeout), _cluster.DumpAll());
    }

    [Fact]
    public void SessionIsRejectedWhenNoZoneIsRegistered()
    {
        // ゾーンを 1 つも立てずに接続する（ゾーン全滅時のクライアント側エラー処理）。
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using TestGameClient client = TestGameClient.Create();
        SessionOutcome outcome = client.StartSession(_cluster, userId, token, timeout: TimeSpan.FromSeconds(20));

        Assert.True(outcome == SessionOutcome.Rejected,
            $"ゾーンが無いのに拒否されませんでした（{outcome}）。{Environment.NewLine}{_cluster.DumpAll()}");
        Assert.Contains("zone", client.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 再起動をまたいだ進行の復元
    // -------------------------------------------------------------------------

    [Fact]
    public void ZoneQuestKillEvent_ReachesTheProductionProgressTransaction()
    {
        const string questId = "q_slime_hunt";
        (string userId, string token) = RegisterAndLogin(NewUsername());

        using FakeZoneServer zone = FakeZoneServer.Start(_cluster, "Zone_Default", zoneIntId: 1);
        using TestGameClient client = TestGameClient.Create();
        Assert.Equal(SessionOutcome.Accepted, client.StartSession(_cluster, userId, token));
        Assert.True(zone.WaitForJoin(client.SessionId, Timeout), _cluster.DumpAll());

        _ = client.SendProgressCommand(new QuestAcceptRequestPacket { QuestId = questId });
        Assert.True(TestGameClient.WaitFor(() => client.GetQuestStatus(questId) == 1, Timeout), _cluster.DumpAll());
        long experienceBefore = client.Experience;

        // remote では撃破は durable zone-event で届き、経験値は ProgressServer の報酬カタログが決める
        // （reward-catalog.json の enemy01 は 10）。Zone が申告した値は使わない。
        Assert.True(zone.ReportEnemyKilledRemote(client.SessionId, _cluster.ZoneManagerAddress,
                _cluster.ZoneOutboxLeaseActiveSecret, "enemy01"),
            $"撃破の Terminal ACK がゾーンに返りません。{Environment.NewLine}{_cluster.DumpAll()}");

        Assert.True(
            TestGameClient.WaitFor(() => client.GetQuestObjectiveProgress(questId, 0) == 1 &&
                                         client.Experience == experienceBefore + 10, Timeout),
            $"Zone 起点 QuestKillEvent が progress transaction へ到達しませんでした。{Environment.NewLine}{_cluster.DumpAll()}");
    }

    private (string UserId, string AuthToken) RegisterAndLogin(string username)
    {
        (GrpcChannel channel, AuthService.AuthServiceClient client) = _cluster.CreateAuthClient();
        using (channel)
        {
            RegisterReply registered = client.Register(new RegisterRequest { Username = username, Password = Password });
            Assert.True(registered.Success, $"登録に失敗しました: {registered.Error}\n{_cluster.DumpAll()}");

            LoginReply login = client.Login(new LoginRequest { Username = username, Password = Password });
            Assert.True(login.Success, $"ログインに失敗しました: {login.Error}\n{_cluster.DumpAll()}");

            return (login.UserId, login.AuthToken);
        }
    }

    private static string NewUsername() => "e2e" + Guid.NewGuid().ToString("N")[..12];

    private static string Describe(string token) => token.Length == 0 ? "(empty)" : token[..Math.Min(12, token.Length)];

    private async Task<double> GatewayZoneMovementPacketCountAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string metrics = await http.GetStringAsync($"http://127.0.0.1:{_cluster.GatewayMetricsPort}/metrics");
        return GatewayZoneMovementPacketCount(metrics);
    }

    private async Task WaitForGatewayZoneMovementPacketCountAsync(double expectedMinimum)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        DateTime deadline = DateTime.UtcNow + Timeout;
        double observed = -1;
        while (DateTime.UtcNow < deadline)
        {
            string metrics = await http.GetStringAsync($"http://127.0.0.1:{_cluster.GatewayMetricsPort}/metrics");
            observed = GatewayZoneMovementPacketCount(metrics);
            if (observed >= expectedMinimum)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        Assert.True(
            observed >= expectedMinimum,
            $"Gateway が zone channel 2 の snapshot を処理しませんでした。expected>={expectedMinimum}, actual={observed}.{Environment.NewLine}{_cluster.DumpAll()}");
    }

    private static double GatewayZoneMovementPacketCount(string metrics)
    {
        const string metricName = "gateway_packets_total";
        foreach (string line in metrics.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith(metricName + "{", StringComparison.Ordinal) ||
                !trimmed.Contains("direction=\"in\"", StringComparison.Ordinal) ||
                !trimmed.Contains("socket=\"zone\"", StringComparison.Ordinal) ||
                !trimmed.Contains("channel=\"2\"", StringComparison.Ordinal))
            {
                continue;
            }

            int separator = trimmed.LastIndexOf('}');
            if (separator >= 0 &&
                double.TryParse(
                    trimmed[(separator + 1)..].Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double value))
            {
                return value;
            }
        }

        return -1;
    }
}
