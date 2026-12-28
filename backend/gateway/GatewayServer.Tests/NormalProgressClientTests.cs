using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

public sealed class NormalProgressClientTests
{
    private static NormalProgressCommandEnvelope Command() => new()
    {
        UserId = "alice", SessionEpoch = 1,
        Command = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 4, Sequence = 9, SlotIndex = 0 }
    };
    private static NormalProgressResponse Committed() => new()
    {
        Outcome = "Ok", Recorded = true, CommandEpoch = 4, NextSequence = 10, ProgressRevision = 1,
        ChangedDomains = ["Inventory"],
        Player = new PlayerSnapshot
        {
            UserId = "alice", ProgressRevision = 1, CatalogVersion = 1, CatalogFingerprint = "fingerprint",
            Status = new ProgressStatusSnapshot { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [],
            Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = []
        }
    };
    private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
    private static NormalProgressClient Client(HttpMessageHandler handler, int queueCapacity = 1, TimeSpan? timeout = null)
        => new(new Uri("http://localhost:7080"), "test-only-service-secret", handler,
            concurrency: 1, queueCapacity: queueCapacity, requestTimeout: timeout);

    [Theory]
    [InlineData("Gather", false)]
    [InlineData("Gather", true)]
    [InlineData("Craft", false)]
    [InlineData("Craft", true)]
    [InlineData("Equip", false)]
    public async Task FrozenInventoryCommandAcceptsRecordedQuestProgressDomains(string operation, bool compendium)
    {
        NormalProgressResponse committed = Committed();
        committed.ChangedDomains = operation == "Equip" ? ["Equipment", "Inventory", "Quest"] :
            compendium ? ["Compendium", "Inventory", "Quest"] : ["Inventory", "Quest"];
        committed.Player!.Quests = [new ProgressQuestSnapshot { QuestId = "q_startertown_exploration", Status = 1, ObjectiveCounts = [1, 0, 0] }];
        committed.Player.Inventory = [new ProgressInventoryStack { StackId = Guid.NewGuid().ToString("D"), Slot = 0, ItemId = "material_herb", DefinitionVersion = 1, Quantity = 1 }];
        if (compendium)
            committed.Player.DiscoveredItems = [new ProgressDiscoveredItem { ItemId = "material_herb", DefinitionVersion = 1 }];
        var handler = new Handler((request, _) =>
        {
            Assert.Equal("/api/progress/normal/command", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Reply(committed));
        });
        using var client = Client(handler);
        NormalProgressCommandEnvelope command = CanonicalCommand();
        command.Command.Operation = operation;
        if (operation == "Gather") command.Command.GatherNodeId = "startertown-herb-patch-03";
        if (operation == "Craft") command.Command.RecipeId = "recipe_field_potion";
        Assert.True(client.TryPrepareFrozen(command, out FrozenNormalProgressRequest? frozen));

        NormalProgressResponse result = await client.ExecuteFrozenAsync(frozen!, default);
        Assert.Equal("Ok", result.Outcome);
        Assert.True(result.Recorded);
        Assert.Equal(committed.ChangedDomains, result.ChangedDomains);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedGatherQueryAcceptsQuestProgressDomains(bool compendium)
    {
        NormalProgressRecordedQueryResponse recorded = RecordedQueryResponse();
        recorded.RecordedResponse!.ChangedDomains = compendium ? ["Compendium", "Inventory", "Quest"] : ["Inventory", "Quest"];
        using var client = Client(new Handler((request, _) =>
        {
            Assert.Equal("/api/progress/normal/recorded-command", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Reply(recorded));
        }));

        NormalProgressRecordedQueryResponse result = await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default);
        Assert.Equal("Recorded", result.Outcome);
        Assert.True(result.RecordedResponse!.Recorded);
        Assert.Equal(recorded.RecordedResponse.ChangedDomains, result.RecordedResponse.ChangedDomains);
    }

    [Theory]
    [InlineData("Gather", "Quest")]
    [InlineData("Gather", "Quest,Inventory")]
    [InlineData("Craft", "Inventory,Status,Quest")]
    [InlineData("Unequip", "Equipment,Inventory,Quest")]
    public async Task RecordedResponseStillRejectsUnexpectedOrUnsortedDomains(string operation, string domainList)
    {
        NormalProgressResponse committed = Committed();
        committed.ChangedDomains = domainList.Split(',');
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(committed))));
        NormalProgressCommandEnvelope command = CanonicalCommand();
        command.Command.Operation = operation;
        if (operation == "Gather") command.Command.GatherNodeId = "startertown-herb-patch-03";
        if (operation == "Craft") command.Command.RecipeId = "recipe_field_potion";
        Assert.True(client.TryPrepareFrozen(command, out FrozenNormalProgressRequest? frozen));

        NormalProgressResponse result = await client.ExecuteFrozenAsync(frozen!, default);
        Assert.Equal("Unavailable", result.Outcome);
        Assert.False(result.Recorded);
    }

    [Fact]
    public async Task SessionAndQueryValidateUserAndCatalogIdentity()
    {
        bool wrongUser = false;
        var handler = new Handler((request, _) =>
        {
            PlayerSnapshot player = Committed().Player!;
            if (wrongUser) player.UserId = "bob";
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("session", StringComparison.Ordinal)
                ? Reply(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 1, CommandEpoch = 4, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "fingerprint", Player = player })
                : Reply(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "fingerprint", Player = player }));
        });
        using var client = Client(handler);
        Assert.Equal("Ok", (await client.RegisterAsync(new NormalSessionRequest { UserId = "alice", SessionId = "gateway" }, CancellationToken.None)).Outcome);
        Assert.Equal("Ok", (await client.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = 1 }, CancellationToken.None)).Outcome);
        wrongUser = true;
        Assert.Equal("Unavailable", (await client.RegisterAsync(new NormalSessionRequest { UserId = "alice", SessionId = "gateway" }, CancellationToken.None)).Outcome);
        Assert.Equal("Unavailable", (await client.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = 1 }, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task CanonicalSessionRejectsMalformedRecoveryHint()
    {
        PlayerSnapshot player = Committed().Player!;
        NormalSessionResponse response = new() { Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 2, CommandEpoch = 4, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "fingerprint", Player = player,
            RecoveryPlacementHint = new RecoveryPlacementHint { State = "Prepared", PlacementId = "11111111-1111-1111-1111-111111111111", ZoneId = "22222222-2222-2222-2222-222222222222", ZoneName = "zone-a", SessionEpoch = 1 } };
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(response))));
        NormalSessionResponse received = await client.RegisterAsync(new NormalSessionRequest { ProtocolVersion = 2, UserId = "alice", AuthSessionId = "00000000-0000-0000-0000-000000000011", ConsumerClaimId = "00000000-0000-0000-0000-000000000012", GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1 }, default);
        Assert.Equal("Unavailable", received.Outcome);
    }

    [Fact]
    public async Task LegacySessionRejectsACanonicalRecoveryHint()
    {
        PlayerSnapshot player = Committed().Player!;
        NormalSessionResponse response = new() { Outcome = "Ok", SessionEpoch = 1, CommandEpoch = 4, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "fingerprint", Player = player,
            RecoveryPlacementHint = new RecoveryPlacementHint { State = "Active", PlacementId = "11111111-1111-1111-1111-111111111111", ZoneId = "22222222-2222-2222-2222-222222222222", ZoneName = "zone-a", SessionEpoch = 1 } };
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(response))));
        NormalSessionResponse received = await client.RegisterAsync(new NormalSessionRequest { ProtocolVersion = 1, UserId = "alice", SessionId = "gateway" }, default);
        Assert.Equal("Unavailable", received.Outcome);
    }

    [Fact]
    public async Task QueueDeadlineAndCallerCancellationDoNotOccupyCapacityPermanently()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new NormalProgressClient(new Uri("http://localhost"), "test-only", new Handler(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Reply(Committed());
        }), concurrency: 1, queueCapacity: 1, queueTimeout: TimeSpan.FromMilliseconds(30));
        Task<NormalProgressResponse> active = client.ExecuteAsync(Command(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Busy", (await client.ExecuteAsync(Command(), CancellationToken.None)).Outcome);
        using var cancellation = new CancellationTokenSource();
        Task<NormalProgressResponse> queued = client.ExecuteAsync(Command(), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queued);
        release.SetResult();
        Assert.True((await active).Recorded);
        Assert.True((await client.ExecuteAsync(Command(), CancellationToken.None)).Recorded);
    }

    [Fact]
    public async Task SendsOneFrozenRequestAndReturnsOnlyMatchingCommittedSnapshot()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? payload = null;
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal("/api/progress/normal/command", request.RequestUri!.AbsolutePath);
            Assert.Equal("test-only-service-secret", request.Headers.GetValues("X-Progress-Secret").Single());
            started.SetResult();
            await release.Task.WaitAsync(ct);
            payload = await request.Content!.ReadAsStringAsync(ct);
            return Reply(Committed());
        });
        using var client = Client(handler);
        NormalProgressCommandEnvelope command = Command();
        Task<NormalProgressResponse> pending = client.ExecuteAsync(command, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        command.Command.Sequence = 99;
        release.SetResult();
        NormalProgressResponse response = await pending;
        Assert.True(response.Recorded);
        Assert.Equal(10, response.NextSequence);
        Assert.Equal(9, JsonSerializer.Deserialize<NormalProgressCommandEnvelope>(payload!)!.Command.Sequence);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PreparedFrozenCommandKeepsItsOriginalUtf8BodyAcrossCallerMutation()
    {
        var bodies = new List<byte[]>();
        var handler = new Handler(async (request, _) =>
        {
            bodies.Add(await request.Content!.ReadAsByteArrayAsync());
            return Reply(Committed());
        });
        using var client = Client(handler);
        NormalProgressCommandEnvelope command = CanonicalCommand();
        Assert.True(client.TryPrepareFrozen(command, out FrozenNormalProgressRequest? frozen));
        command.Command.Operation = "Gather"; command.Command.GatherNodeId = "mutated";
        Assert.True((await client.ExecuteFrozenAsync(frozen!, default)).Recorded);
        Assert.True((await client.ExecuteFrozenAsync(frozen!, default)).Recorded);
        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        Assert.DoesNotContain("mutated", Encoding.UTF8.GetString(bodies[0]));
        Assert.Equal(bodies[0].Length, frozen!.BodyLength);
    }

    [Theory]
    [InlineData("wrongUser")]
    [InlineData("wrongEpoch")]
    [InlineData("wrongSequence")]
    [InlineData("wrongRevision")]
    [InlineData("unrecordedSuccess")]
    [InlineData("missingSnapshot")]
    [InlineData("empty")]
    public async Task InvalidSuccessNeverBecomesACommittedResult(string error)
    {
        NormalProgressResponse response = Committed();
        switch (error)
        {
            case "wrongUser": response.Player!.UserId = "bob"; break;
            case "wrongEpoch": response.CommandEpoch++; break;
            case "wrongSequence": response.NextSequence++; break;
            case "wrongRevision": response.Player!.ProgressRevision++; break;
            case "unrecordedSuccess": response.Recorded = false; break;
            case "missingSnapshot": response.Player = null; break;
            case "empty": response = new(); break;
        }
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(response))));
        NormalProgressResponse result = await client.ExecuteAsync(Command(), CancellationToken.None);
        Assert.Equal("Unavailable", result.Outcome);
        Assert.False(result.Recorded);
        Assert.Null(result.Player);
    }

    [Fact]
    public async Task FiniteGlobalQueueRejectsOverflowAndReleasesSlots()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Reply(Committed());
        });
        using var client = Client(handler);
        Task<NormalProgressResponse> first = client.ExecuteAsync(Command(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<NormalProgressResponse> queued = client.ExecuteAsync(Command(), CancellationToken.None);
        NormalProgressResponse overflow = await client.ExecuteAsync(Command(), CancellationToken.None);
        Assert.Equal("Busy", overflow.Outcome);
        Assert.Equal(1, handler.Calls);
        release.SetResult();
        Assert.All(await Task.WhenAll(first, queued), result => Assert.True(result.Recorded));
        Assert.True((await client.ExecuteAsync(Command(), CancellationToken.None)).Recorded);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task TimeoutDoesNotRetryAndExplicitRetryKeepsTheSameKey()
    {
        var handler = new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply(Committed());
        });
        using var client = Client(handler, timeout: TimeSpan.FromMilliseconds(50));
        NormalProgressResponse first = await client.ExecuteAsync(Command(), CancellationToken.None);
        Assert.Equal("Unavailable", first.Outcome);
        Assert.False(first.Recorded);
        Assert.Equal(4, first.CommandEpoch);
        Assert.Equal(9, first.NextSequence);
        Assert.Equal(1, handler.Calls);
        await client.ExecuteAsync(Command(), CancellationToken.None);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    [InlineData("chunkedOversized")]
    public async Task FailedOrOversizedResponseIsUnknownWithoutAutomaticRetry(string failure)
    {
        var handler = new Handler((_, _) => Task.FromResult(failure switch
        {
            "http" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "malformed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{broken") },
            "chunkedOversized" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekableStream(new byte[1024 * 1024 + 1])) },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) }
        }));
        using var client = Client(handler);
        NormalProgressResponse result = await client.ExecuteAsync(Command(), CancellationToken.None);
        Assert.Equal("Unavailable", result.Outcome);
        Assert.False(result.Recorded);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OversizedRequestIsRejectedBeforeTransport()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        NormalProgressCommandEnvelope command = Command();
        command.Command.ItemId = new string('x', 5000);
        Assert.Equal("InvalidInput", (await client.ExecuteAsync(command, CancellationToken.None)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task NullInputsAreRejectedWithoutTransport()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        Assert.Equal("InvalidInput", (await client.RegisterAsync(null!, CancellationToken.None)).Outcome);
        Assert.Equal("InvalidInput", (await client.QueryAsync(null!, CancellationToken.None)).Outcome);
        Assert.Equal("InvalidInput", (await client.ExecuteAsync(null!, CancellationToken.None)).Outcome);
        Assert.Equal("InvalidInput", (await client.ExecuteAsync(new NormalProgressCommandEnvelope { Command = null! }, CancellationToken.None)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void EndpointPrefixCannotBeSilentlyDiscarded()
        => Assert.Throws<ArgumentException>(() => new NormalProgressClient(new Uri("http://localhost/prefix"), "test-only"));

    [Fact]
    public async Task CanonicalV2SendsTheFullConsumerTupleForEveryProgressApi()
    {
        List<string> bodies = [];
        using var client = Client(new Handler(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/progress/normal/session" => Reply(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 3, ConsumerEpoch = 4, CommandEpoch = 5, NextSequence = 6, CatalogVersion = 1, CatalogFingerprint = "fingerprint", Player = Committed().Player }),
                "/api/progress/normal/query" => Reply(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "fingerprint", Player = Committed().Player }),
                "/api/progress/normal/command" => Reply(Committed()),
                "/api/progress/invalidations/read" => Reply(new ProgressInvalidationResponse { Outcome = "Ok" }),
                "/api/progress/invalidations/ack" => Reply(new ProgressInvalidationResponse { Outcome = "Ok" }),
                "/api/progress/placements/prepared/cancel" => Reply(new ZonePlacementResponse { Outcome = "Ok", PlacementId = Placement }),
                _ => throw new InvalidOperationException(),
            };
        }));
        NormalSessionRequest session = CanonicalSession();
        PlayerQueryRequest query = CanonicalQuery();
        NormalProgressCommandEnvelope command = CanonicalCommand();
        ProgressInvalidationRequest invalidation = CanonicalInvalidation();
        Assert.Equal("Ok", (await client.RegisterAsync(session, default)).Outcome);
        Assert.Equal("Ok", (await client.QueryAsync(query, default)).Outcome);
        Assert.Equal("Ok", (await client.ExecuteAsync(command, default)).Outcome);
        Assert.Equal("Ok", (await client.ReadInvalidationsAsync(invalidation, default)).Outcome);
        invalidation.AckThroughRevision = 1;
        Assert.Equal("Ok", (await client.AckInvalidationsAsync(invalidation, default)).Outcome);
        Assert.Equal("Ok", (await client.CancelPreparedPlacementAsync(CanonicalCancel(), default)).Outcome);
        Assert.Equal(6, bodies.Count);
        Assert.All(bodies, body =>
        {
            Assert.Contains("AuthSessionId", body); Assert.Contains("ConsumerClaimId", body);
            Assert.Contains("GatewayInstanceId", body); Assert.Contains("RoutingOwnerFencingToken", body);
            Assert.DoesNotContain("RawAuthToken", body);
        });
    }

    [Theory]
    [InlineData("session")]
    [InlineData("query")]
    [InlineData("command")]
    [InlineData("read")]
    public async Task LegacyProofRejectsMixedV2FieldsBeforeTransport(string api)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        string outcome = api switch
        {
            "session" => (await client.RegisterAsync(new NormalSessionRequest { UserId = "alice", SessionId = "gateway", AuthSessionId = Auth }, default)).Outcome,
            "query" => (await client.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = 1, ConsumerEpoch = 1 }, default)).Outcome,
            "command" => (await client.ExecuteAsync(new NormalProgressCommandEnvelope { UserId = "alice", SessionEpoch = 1, ConsumerEpoch = 1, Command = Command().Command }, default)).Outcome,
            _ => (await client.ReadInvalidationsAsync(new ProgressInvalidationRequest { UserId = "alice", SessionEpoch = 1, ConsumerEpoch = 1 }, default)).Outcome,
        };
        Assert.Equal("InvalidInput", outcome); Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("claim")]
    [InlineData("gateway")]
    [InlineData("token")]
    [InlineData("epoch")]
    public async Task CanonicalV2RejectsEachRequiredConsumerFieldBeforeTransport(string missing)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        NormalProgressCommandEnvelope request = CanonicalCommand();
        switch (missing)
        {
            case "auth": request.AuthSessionId = Guid.Empty.ToString("D"); break;
            case "claim": request.ConsumerClaimId = "not-a-guid"; break;
            case "gateway": request.GatewayInstanceId = ""; break;
            case "token": request.RoutingOwnerFencingToken = 0; break;
            case "epoch": request.ConsumerEpoch = 0; break;
        }
        Assert.Equal("InvalidInput", (await client.ExecuteAsync(request, default)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CanonicalConsumerSupersededAndNewOwnerSameCommandKeyRemainTransportResults()
    {
        int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(++call == 1
            ? new NormalProgressResponse { Outcome = "ConsumerSuperseded", CommandEpoch = 4, NextSequence = 9, ProgressRevision = 1 }
            : Committed()))));
        Assert.Equal("ConsumerSuperseded", (await client.ExecuteAsync(CanonicalCommand(), default)).Outcome);
        NormalProgressCommandEnvelope newOwner = CanonicalCommand(); newOwner.ConsumerClaimId = Claim2; newOwner.RoutingOwnerFencingToken = 8;
        Assert.True((await client.ExecuteAsync(newOwner, default)).Recorded);
        Assert.Equal(2, call);
    }

    [Fact]
    public async Task CancelPreparedValidatesFullTupleAndExactPlacementResponse()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using (var client = Client(handler))
        {
            PreparedPlacementCancelRequest invalid = CanonicalCancel(); invalid.PlacementId = Guid.Empty.ToString("D");
            Assert.Equal("InvalidInput", (await client.CancelPreparedPlacementAsync(invalid, default)).Outcome);
            Assert.Equal(0, handler.Calls);
        }
        using var responseClient = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "Ok", PlacementId = Guid.NewGuid().ToString("D") }))));
        Assert.Equal("Unavailable", (await responseClient.CancelPreparedPlacementAsync(CanonicalCancel(), default)).Outcome);
    }

    [Fact]
    public async Task PlacementOperationsFreezeBodiesAndAttachTheExactZoneAssertions()
    {
        List<(string Path, string Source, string? Destination)> calls = [];
        using var client = Client(new Handler((request, _) =>
        {
            calls.Add((request.RequestUri!.AbsolutePath, request.Headers.GetValues("X-Progress-Zone-Id").Single(), request.Headers.TryGetValues("X-Progress-Destination-Zone-Id", out IEnumerable<string>? values) ? values.Single() : null));
            string placement = request.RequestUri.AbsolutePath.EndsWith("switch", StringComparison.Ordinal) ? Placement2 : Placement;
            return Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement }));
        }));
        ZonePlacementRequest source = CanonicalPlacement(Placement, "zone-a");
        ZonePlacementRequest destination = CanonicalPlacement(Placement2, "zone-b");
        Assert.Equal("Ok", (await client.PreparePlacementAsync(source, default)).Outcome);
        Assert.Equal("Ok", (await client.ActivatePlacementAsync(source, default)).Outcome);
        Assert.Equal("Ok", (await client.ClosePlacementAsync(new ZonePlacementCloseRequest { Placement = source, FinalSequence = 0 }, default)).Outcome);
        Assert.Equal("Ok", (await client.SwitchPlacementAsync(CanonicalSwitch(source, destination), default)).Outcome);
        Assert.Equal("Ok", (await client.CancelPreparedPlacementAsync(CanonicalCancel(), default)).Outcome);
        Assert.Equal("Ok", (await client.OrphanClosePlacementAsync(CanonicalOrphan(), default)).Outcome);
        Assert.Equal(("/api/progress/placements/prepare", "zone-a", null), calls[0]);
        Assert.Equal(("/api/progress/placements/activate", "zone-a", null), calls[1]);
        Assert.Equal(("/api/progress/placements/close", "zone-a", null), calls[2]);
        Assert.Equal(("/api/progress/placements/switch", "zone-a", "zone-b"), calls[3]);
        Assert.Equal(("/api/progress/placements/prepared/cancel", "zone-a", null), calls[4]);
        Assert.Equal(("/api/progress/placements/orphan/close", "zone-a", null), calls[5]);
    }

    [Fact]
    public async Task PlacementClientRejectsWrongPlacementAndIllegalOperationOutcome()
    {
        using var wrongId = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "Ok", PlacementId = Placement2 }))));
        Assert.Equal("Unavailable", (await wrongId.PreparePlacementAsync(CanonicalPlacement(Placement, "zone-a"), default)).Outcome);
        using var illegal = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "FinalSequenceTooLow", PlacementId = Placement }))));
        Assert.Equal("Unavailable", (await illegal.PreparePlacementAsync(CanonicalPlacement(Placement, "zone-a"), default)).Outcome);
        using var closeIllegal = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "ActivePlacementExists", PlacementId = Placement }))));
        Assert.Equal("Unavailable", (await closeIllegal.ClosePlacementAsync(new ZonePlacementCloseRequest { Placement = CanonicalPlacement(Placement, "zone-a"), FinalSequence = 0 }, default)).Outcome);
        using var switchLegal = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "ActivePlacementExists", PlacementId = Placement2 }))));
        Assert.Equal("ActivePlacementExists", (await switchLegal.SwitchPlacementAsync(CanonicalSwitch(CanonicalPlacement(Placement, "zone-a"), CanonicalPlacement(Placement2, "zone-b")), default)).Outcome);
        using var orphanRecovery = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "RecoveryRequired", PlacementId = Placement }))));
        Assert.Equal("RecoveryRequired", (await orphanRecovery.OrphanClosePlacementAsync(CanonicalOrphan(), default)).Outcome);
        using var orphanIllegal = Client(new Handler((_, _) => Task.FromResult(Reply(new ZonePlacementResponse { Outcome = "FinalSequenceTooLow", PlacementId = Placement }))));
        Assert.Equal("Unavailable", (await orphanIllegal.OrphanClosePlacementAsync(CanonicalOrphan(), default)).Outcome);
    }

    [Fact]
    public async Task OrphanCloseValidatesFullTupleBeforeTransport()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        OrphanPlacementCloseRequest invalid = CanonicalOrphan(); invalid.ZoneHeartbeatExpiredForSec = -1;
        Assert.Equal("InvalidInput", (await client.OrphanClosePlacementAsync(invalid, default)).Outcome);
        Assert.Equal("InvalidInput", (await client.OrphanClosePlacementAsync(null!, default)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task PlacementTimeoutSendsOnceAndTheCallerCanRetryTheSameFrozenRequest()
    {
        int calls = 0;
        using var client = Client(new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            return Reply(new ZonePlacementResponse { Outcome = "Ok", PlacementId = Placement });
        }), timeout: TimeSpan.FromMilliseconds(50));
        ZonePlacementRequest request = CanonicalPlacement(Placement, "zone-a");
        Assert.Equal("Unavailable", (await client.PreparePlacementAsync(request, default)).Outcome);
        Assert.Equal(1, calls);
        Assert.Equal("Ok", (await client.PreparePlacementAsync(request, default)).Outcome);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SwitchFreezesBothNestedPlacementRequestsBeforeTransport()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? body = null;
        using var client = Client(new Handler(async (request, ct) =>
        {
            entered.SetResult(); await release.Task.WaitAsync(ct); body = await request.Content!.ReadAsStringAsync(ct);
            return Reply(new ZonePlacementResponse { Outcome = "Ok", PlacementId = Placement2 });
        }));
        ZonePlacementSwitchRequest request = CanonicalSwitch(CanonicalPlacement(Placement, "zone-a"), CanonicalPlacement(Placement2, "zone-b"));
        string expectedHash = ZonePlacementSwitchCanonical.ComputeSha256(request);
        Task<ZonePlacementResponse> pending = client.SwitchPlacementAsync(request, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        request.Source.ZoneId = "changed"; request.Destination.PlacementId = Guid.NewGuid().ToString("D");
        request.TransferId = Guid.NewGuid().ToString("D"); request.HandoffId = Guid.NewGuid().ToString("D"); request.HandoffPayloadHash = new string('b', 64);
        release.SetResult();
        Assert.Equal("Ok", (await pending).Outcome);
        ZonePlacementSwitchRequest sent = JsonSerializer.Deserialize<ZonePlacementSwitchRequest>(body!)!;
        Assert.Equal("zone-a", sent.Source.ZoneId); Assert.Equal(Placement2, sent.Destination.PlacementId);
        Assert.Equal("00000000-0000-0000-0000-00000000000c", sent.TransferId);
        Assert.Equal("00000000-0000-0000-0000-00000000000d", sent.HandoffId);
        Assert.Equal(new string('a', 64), sent.HandoffPayloadHash);
        Assert.Equal(expectedHash, ZonePlacementSwitchCanonical.ComputeSha256(sent));
    }

    [Theory]
    [InlineData("transfer-empty")]
    [InlineData("transfer-noncanonical")]
    [InlineData("handoff-empty")]
    [InlineData("payload-uppercase")]
    public async Task SwitchRejectsInvalidTransferBindingBeforeHttp(string invalid)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        ZonePlacementSwitchRequest request = CanonicalSwitch(CanonicalPlacement(Placement, "zone-a"), CanonicalPlacement(Placement2, "zone-b"));
        switch (invalid)
        {
            case "transfer-empty": request.TransferId = Guid.Empty.ToString("D"); break;
            case "transfer-noncanonical": request.TransferId = Guid.Parse(request.TransferId).ToString("B"); break;
            case "handoff-empty": request.HandoffId = Guid.Empty.ToString("D"); break;
            default: request.HandoffPayloadHash = new string('A', 64); break;
        }

        Assert.Equal("InvalidInput", (await client.SwitchPlacementAsync(request, default)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("Busy", 4, 9, 0, "Busy")]
    [InlineData("OutboxBackpressure", 4, 9, 0, "OutboxBackpressure")]
    [InlineData("OutboxBackpressure", 4, 10, 0, "Unavailable")]
    [InlineData("SessionExpired", 5, 9, 0, "Unavailable")]
    [InlineData("Busy", 4, 0, 0, "Unavailable")]
    [InlineData("Busy", 4, 10, 0, "Unavailable")]
    [InlineData("Busy", 4, 9, -1, "Unavailable")]
    [InlineData("SequenceOutOfOrder", 4, 8, 0, "SequenceOutOfOrder")]
    [InlineData("SequenceOutOfOrder", 4, 12, 0, "SequenceOutOfOrder")]
    [InlineData("IdempotencyConflict", 4, 12, 0, "IdempotencyConflict")]
    public async Task UnrecordedResponseMustStillIdentifyTheRequestedCommand(string outcome, long epoch, long next, long revision, string expected)
    {
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(new NormalProgressResponse
        {
            Outcome = outcome, CommandEpoch = epoch, NextSequence = next, ProgressRevision = revision
        }))));
        NormalProgressResponse result = await client.ExecuteAsync(Command(), CancellationToken.None);
        Assert.Equal(expected, result.Outcome);
        Assert.False(result.Recorded);
        if (expected == "Unavailable")
        {
            Assert.Equal(4, result.CommandEpoch);
            Assert.Equal(9, result.NextSequence);
        }
    }

    [Fact]
    public async Task RecordedQueryPostsOnlyTheReadOnlyEndpointAndFreezesBothAuthorities()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? payload = null;
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal("/api/progress/normal/recorded-command", request.RequestUri!.AbsolutePath);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal("test-only-service-secret", request.Headers.GetValues("X-Progress-Secret").Single());
            entered.SetResult(); await release.Task.WaitAsync(ct); payload = await request.Content.ReadAsStringAsync(ct);
            return Reply(RecordedQueryResponse());
        });
        using var client = Client(handler);
        NormalProgressRecordedQueryRequest query = CanonicalRecordedQuery();
        Task<NormalProgressRecordedQueryResponse> pending = client.ReplayRecordedAsync(query, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        query.CurrentConsumerEpoch = 99; query.OriginalConsumerEpoch = 98; query.Command.GatherNodeId = "mutated";
        release.SetResult();
        NormalProgressRecordedQueryResponse result = await pending;
        Assert.Equal("Recorded", result.Outcome); Assert.True(result.RecordedResponse!.Recorded); Assert.Equal(1, handler.Calls);
        NormalProgressRecordedQueryRequest sent = JsonSerializer.Deserialize<NormalProgressRecordedQueryRequest>(payload!)!;
        Assert.Equal(5, sent.CurrentConsumerEpoch); Assert.Equal(4, sent.OriginalConsumerEpoch); Assert.Equal("forest-tree", sent.Command.GatherNodeId);
    }

    [Fact]
    public async Task RecoveredGatherPostsOnlyIdentityToTheDedicatedReadOnlyEndpoint()
    {
        string? payload = null;
        using var client = Client(new Handler(async (request, ct) =>
        {
            Assert.Equal("/api/progress/normal/recovered-gather", request.RequestUri!.AbsolutePath);
            payload = await request.Content!.ReadAsStringAsync(ct);
            return Reply(RecordedQueryResponse());
        }));
        NormalProgressRecoveredGatherQueryRequest query = CanonicalRecoveredGatherQuery();
        Assert.Equal("Recorded", (await client.ReplayRecoveredGatherAsync(query, default)).Outcome);
        NormalProgressRecoveredGatherQueryRequest sent = JsonSerializer.Deserialize<NormalProgressRecoveredGatherQueryRequest>(payload!)!;
        Assert.Equal(new string('A', 64), sent.CommandInputHash);
        Assert.DoesNotContain("GatherNodeId", payload!);
    }

    [Theory]
    [InlineData("sameConsumer")]
    [InlineData("differentAuth")]
    [InlineData("lowerHash")]
    [InlineData("overflowSequence")]
    public async Task RecoveredGatherRejectsInvalidAuthorityOrIdentityBeforeTransport(string invalid)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        NormalProgressRecoveredGatherQueryRequest query = CanonicalRecoveredGatherQuery();
        switch (invalid)
        {
            case "sameConsumer": query.CurrentConsumerEpoch = query.OriginalConsumerEpoch; break;
            case "differentAuth": query.CurrentAuthSessionId = Claim2; break;
            case "lowerHash": query.CommandInputHash = new string('a', 64); break;
            case "overflowSequence": query.Sequence = long.MaxValue; break;
        }
        Assert.Equal("InvalidInput", (await client.ReplayRecoveredGatherAsync(query, default)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("InvalidInput")]
    [InlineData("Busy")]
    [InlineData("SessionExpired")]
    [InlineData("NotRecorded")]
    [InlineData("ConsumerSuperseded")]
    [InlineData("Unavailable")]
    [InlineData("IdempotencyConflict")]
    [InlineData("InvalidPlacement")]
    public async Task RecordedQueryPreservesValidatedTerminalAndAuthorityOutcomes(string outcome)
    {
        using var client = Client(new Handler((request, _) =>
        {
            Assert.Equal("/api/progress/normal/recorded-command", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Reply(new NormalProgressRecordedQueryResponse { Outcome = outcome }));
        }));
        Assert.Equal(outcome, (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
    }

    [Theory]
    [InlineData("InvalidInput")]
    [InlineData("Busy")]
    [InlineData("SessionExpired")]
    [InlineData("ConsumerSuperseded")]
    [InlineData("Unavailable")]
    [InlineData("NotRecorded")]
    [InlineData("IdempotencyConflict")]
    [InlineData("InvalidPlacement")]
    public async Task RecordedQueryRejectsEveryNonRecordedOutcomeWithAnInnerResponse(string outcome)
    {
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(new NormalProgressRecordedQueryResponse
        {
            Outcome = outcome, RecordedResponse = RecordedQueryResponse().RecordedResponse,
        }))));
        Assert.Equal("Unavailable", (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
    }

    [Fact]
    public async Task RecordedQueryRejectsAnUnrecordedInnerResponseAndUnknownOuterOutcome()
    {
        NormalProgressRecordedQueryResponse unrecorded = RecordedQueryResponse();
        unrecorded.RecordedResponse!.Recorded = false;
        int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(++call == 1 ? unrecorded : new NormalProgressRecordedQueryResponse { Outcome = "Unexpected" }))));
        Assert.Equal("Unavailable", (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
        Assert.Equal("Unavailable", (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
    }

    [Fact]
    public async Task RecoveredGatherDistinguishesMalformedDefinitiveResponseFromTransportUnavailability()
    {
        NormalProgressRecordedQueryResponse malformed = RecordedQueryResponse();
        malformed.RecordedResponse!.Recorded = false;
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(malformed))));
        Assert.Equal("InvalidResponse", (await client.ReplayRecoveredGatherAsync(CanonicalRecoveredGatherQuery(), default)).Outcome);
    }

    [Fact]
    public void GatewayLinkedHashMatchesTheIndependentCanonicalByteVector()
    {
        const string bytes = "0000001A6E6F726D616C2D70726F67726573732D636F6D6D616E642D763100000006476174686572010203040506070811223344556677880000000000000000FFFFFFFFFFFFFFFFFFFFFFFE00000003E78CAB00000000FFFFFFFE0000000361006200000002C3A9FFFFFFFDFFFFFFFC00000003E69CA8";
        const string hash = "DFB41D14CA937199284252E77FF35954D44C57C1FA91EF80F62B6DD5423BADF7";
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(Convert.FromHexString(bytes))));
        Assert.Equal(hash, NormalProgressCommandHash.Compute(new NormalProgressCommand
        {
            Operation = "Gather", CommandEpoch = 0x0102030405060708L, Sequence = 0x1122334455667788L,
            ExpectedProgressRevision = 0, SlotIndex = -1, Count = -2, ItemId = "猫", RecipeId = null!,
            EquipmentSlot = -2, QuestId = "a\0b", SkillId = "é", LoadoutSlot = -3, CharacterClass = -4, GatherNodeId = "木",
        }));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Outcome\":\"NotRecorded\",\"RecordedResponse\":null,\"Message\":\"\",\"Unknown\":true}")]
    [InlineData("{\"Outcome\":\"NotRecorded\",\"Outcome\":\"NotRecorded\",\"RecordedResponse\":null,\"Message\":\"\"}")]
    public async Task RecordedQueryRejectsMalformedUnknownAndDuplicateResponseProperties(string payload)
    {
        using var client = Client(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        })));
        Assert.Equal("Unavailable", (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
    }

    [Fact]
    public async Task RecordedQueryRejectsCorruptRecordedResponseAndNeverTreatsHttpFailureAsNotRecorded()
    {
        NormalProgressRecordedQueryResponse corrupt = RecordedQueryResponse();
        corrupt.RecordedResponse!.CommandEpoch++;
        int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(++call == 1
            ? Reply(corrupt)
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        Assert.Equal("Unavailable", (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
        Assert.Equal("Unavailable", (await client.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);
        Assert.Equal(2, call);
    }

    [Fact]
    public async Task RecordedQueryOversizeAndCallerCancellationDoNotBecomeNotRecorded()
    {
        using (var oversized = Client(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[1024 * 1024 + 1]),
        }))))
            Assert.Equal("Unavailable", (await oversized.ReplayRecordedAsync(CanonicalRecordedQuery(), default)).Outcome);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(new Handler(async (_, ct) => { entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); return Reply(RecordedQueryResponse()); }));
        using var cancellation = new CancellationTokenSource();
        Task<NormalProgressRecordedQueryResponse> pending = client.ReplayRecordedAsync(CanonicalRecordedQuery(), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Theory]
    [InlineData("sameConsumer")]
    [InlineData("olderConsumer")]
    [InlineData("futureOriginalSession")]
    public async Task RecordedQueryRequiresAProvenNewerCurrentAuthorityBeforeTransport(string invalid)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Transport must not run."));
        using var client = Client(handler);
        NormalProgressRecordedQueryRequest query = CanonicalRecordedQuery();
        switch (invalid)
        {
            case "sameConsumer": query.CurrentConsumerEpoch = query.OriginalConsumerEpoch; break;
            case "olderConsumer": query.CurrentConsumerEpoch = query.OriginalConsumerEpoch - 1; break;
            case "futureOriginalSession": query.OriginalSessionEpoch = query.CurrentSessionEpoch + 1; break;
        }
        Assert.Equal("InvalidInput", (await client.ReplayRecordedAsync(query, default)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    /// <summary>
    /// クライアントの期限が読んでよい変数は 2 つだけ。利用者ごとの待ちの変数（GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS）を
    /// 読もうとしたら、ここで例外になる（2 つの待ちが互いに影響しないことの固定）。
    /// </summary>
    private static Func<string, string?> Environment(string? queue, string? request) => name => name switch
    {
        NormalProgressClientTimeouts.ClientQueueTimeoutVariable => queue,
        NormalProgressClientTimeouts.RequestTimeoutVariable => request,
        _ => throw new InvalidOperationException("unexpected variable " + name),
    };

    [Fact]
    public void ClientQueueTimeoutHasItsOwnVariableAndIgnoresTheCoordinatorQueueVariable()
    {
        Assert.Equal("GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS", NormalProgressClientTimeouts.ClientQueueTimeoutVariable);
        Assert.Equal("GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS", NormalProgressClientTimeouts.CoordinatorQueueTimeoutVariable);
        Assert.Equal("GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS", NormalProgressClientTimeouts.RequestTimeoutVariable);
        var read = new List<string>();
        // 利用者ごとの待ちの変数に 15 が入っていても、クライアントの枠の待ちは既定値のまま。
        NormalProgressClientTimeouts timeouts = NormalProgressClientTimeouts.FromEnvironment(name =>
        {
            read.Add(name);
            return name == NormalProgressClientTimeouts.CoordinatorQueueTimeoutVariable ? "15" : null;
        });
        Assert.Null(timeouts.QueueTimeout); Assert.Null(timeouts.RequestTimeout);
        Assert.DoesNotContain(NormalProgressClientTimeouts.CoordinatorQueueTimeoutVariable, read);
        Assert.Equal(2, read.Count);
    }

    private static NormalProgressClient ClientFor(NormalProgressClientTimeouts timeouts, Handler handler) =>
        new(new Uri("http://localhost"), "test-only", handler, queueTimeout: timeouts.QueueTimeout, requestTimeout: timeouts.RequestTimeout);

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", " ")]
    public void UnsetOrEmptyTimeoutsKeepTheDefaults(string? queue, string? request)
    {
        NormalProgressClientTimeouts timeouts = NormalProgressClientTimeouts.FromEnvironment(Environment(queue, request));
        Assert.Null(timeouts.QueueTimeout); Assert.Null(timeouts.RequestTimeout);
        using var client = ClientFor(timeouts, new Handler((_, _) => Task.FromResult(Reply(Committed()))));
        // 既定値は変えていない: 待ち行列 1 秒、要求 3 秒。
        Assert.Equal(TimeSpan.FromSeconds(1), client.QueueTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), client.RequestTimeout);
    }

    [Fact]
    public void ClientWithoutExplicitTimeoutsUsesTheDefaults()
    {
        using var client = new NormalProgressClient(new Uri("http://localhost"), "test-only");
        Assert.Equal(TimeSpan.FromSeconds(1), client.QueueTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), client.RequestTimeout);
    }

    [Theory]
    [InlineData("1", "1")]
    [InlineData("15", "15")]
    [InlineData("30", "30")]
    [InlineData("2", "7")]
    public void ConfiguredTimeoutsAreUsedByTheClient(string queue, string request)
    {
        NormalProgressClientTimeouts timeouts = NormalProgressClientTimeouts.FromEnvironment(Environment(queue, request));
        using var client = ClientFor(timeouts, new Handler((_, _) => Task.FromResult(Reply(Committed()))));
        Assert.Equal(TimeSpan.FromSeconds(int.Parse(queue)), client.QueueTimeout);
        Assert.Equal(TimeSpan.FromSeconds(int.Parse(request)), client.RequestTimeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("31")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData(" 5")]
    [InlineData("5 ")]
    [InlineData("+5")]
    [InlineData("0x5")]
    [InlineData("１５")]
    public void InvalidTimeoutIsRejectedInsteadOfFallingBackToTheDefault(string value)
    {
        // 黙って既定値に戻すと、設定が効いていないことに気づけない。起動時に呼ぶ側が起動失敗に倒す。
        InvalidOperationException request = Assert.Throws<InvalidOperationException>(
            () => NormalProgressClientTimeouts.FromEnvironment(Environment(null, value)));
        // メッセージは変数名と範囲だけ。入力された値は載せない。
        Assert.Equal(NormalProgressClientTimeouts.RequestTimeoutVariable + " must be an integer from 1 through 30.", request.Message);
        InvalidOperationException queue = Assert.Throws<InvalidOperationException>(
            () => NormalProgressClientTimeouts.FromEnvironment(Environment(value, null)));
        Assert.Equal(NormalProgressClientTimeouts.ClientQueueTimeoutVariable + " must be an integer from 1 through 30.", queue.Message);
    }

    /// <summary>
    /// 要求の期限が実際に効く。Progress が 1.5 秒かけて応えるとき、期限 1 秒なら Unavailable、
    /// 期限 10 秒と未設定（既定の 3 秒）なら成功する。
    /// 遅い機械でも結果が入れ替わらないよう、成功する側の期限は応答時間より十分長くし、
    /// 失敗する側は「既定の 3 秒より明らかに早く切れた」ことだけを見る。
    /// </summary>
    [Theory]
    [InlineData("1", false)]
    [InlineData("10", true)]
    [InlineData(null, true)]
    public async Task ConfiguredRequestTimeoutDecidesWhetherASlowProgressAnswerIsUsed(string? request, bool succeeds)
    {
        var handler = new Handler(async (_, ct) => { await Task.Delay(TimeSpan.FromMilliseconds(1500), ct); return Reply(Committed()); });
        using var client = ClientFor(NormalProgressClientTimeouts.FromEnvironment(Environment(null, request)), handler);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        NormalProgressResponse result = await client.ExecuteAsync(Command(), CancellationToken.None);
        double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (succeeds)
        {
            Assert.True(result.Recorded, result.Outcome);
            Assert.True(elapsedMs >= 1400, elapsedMs.ToString("0"));
        }
        else
        {
            Assert.Equal("Unavailable", result.Outcome);
            // 既定の 3 秒ではなく、設定した 1 秒で切れている（1.5 秒の応答も待っていない）。
            Assert.InRange(elapsedMs, 900, 2500);
        }
        Assert.Equal(1, handler.Calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return action(request, ct);
        }
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private const string Claim2 = "00000000-0000-0000-0000-000000000013";
    private const string Placement = "00000000-0000-0000-0000-000000000014";
    private const string Placement2 = "00000000-0000-0000-0000-000000000015";
    private static NormalSessionRequest CanonicalSession() => new() { ProtocolVersion = 2, UserId = "alice", AuthSessionId = Auth, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7 };
    private static PlayerQueryRequest CanonicalQuery() => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 3, AuthSessionId = Auth, ConsumerEpoch = 4, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7 };
    private static NormalProgressCommandEnvelope CanonicalCommand() => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 3, AuthSessionId = Auth, ConsumerEpoch = 4, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, Command = Command().Command };
    private static ProgressInvalidationRequest CanonicalInvalidation() => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 3, AuthSessionId = Auth, ConsumerEpoch = 4, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7 };
    private static PreparedPlacementCancelRequest CanonicalCancel() => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 3, AuthSessionId = Auth, ConsumerEpoch = 4, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Placement, ZoneId = "zone-a" };
    private static OrphanPlacementCloseRequest CanonicalOrphan() => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 3, AuthSessionId = Auth, ConsumerEpoch = 4, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Placement, ZoneId = "zone-a", ZoneName = "Zone", ZoneHeartbeatExpiredForSec = 600 };
    private static ZonePlacementRequest CanonicalPlacement(string placementId, string zoneId) => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 3, AuthSessionId = Auth, ConsumerEpoch = 4, ConsumerClaimId = Claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = placementId, ZoneId = zoneId, ZoneName = "Zone" };
    private static ZonePlacementSwitchRequest CanonicalSwitch(ZonePlacementRequest source, ZonePlacementRequest destination) => new()
    {
        Source = source,
        Destination = destination,
        SourceFinalSequence = 0,
        TransferId = "00000000-0000-0000-0000-00000000000c",
        HandoffId = "00000000-0000-0000-0000-00000000000d",
        HandoffPayloadHash = new string('a', 64),
    };
    private static NormalProgressRecordedQueryRequest CanonicalRecordedQuery() => new()
    {
        ProtocolVersion = 2, UserId = "alice", CurrentSessionEpoch = 3, CurrentAuthSessionId = Auth, CurrentConsumerEpoch = 5,
        CurrentConsumerClaimId = Claim2, CurrentGatewayInstanceId = "gateway-a", CurrentRoutingOwnerFencingToken = 8,
        OriginalSessionEpoch = 3, OriginalAuthSessionId = Auth, OriginalConsumerEpoch = 4, OriginalConsumerClaimId = Claim,
        OriginalGatewayInstanceId = "gateway-a", OriginalRoutingOwnerFencingToken = 7,
        Command = new NormalProgressCommand { Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = 5, Sequence = 7, ExpectedProgressRevision = 3 },
    };
    private static NormalProgressRecoveredGatherQueryRequest CanonicalRecoveredGatherQuery() => new()
    {
        ProtocolVersion=2, UserId="alice", CurrentSessionEpoch=3, CurrentAuthSessionId=Auth, CurrentConsumerEpoch=5, CurrentConsumerClaimId=Claim2,
        CurrentGatewayInstanceId="gateway-a", CurrentRoutingOwnerFencingToken=8, OriginalSessionEpoch=3, OriginalAuthSessionId=Auth,
        OriginalConsumerEpoch=4, OriginalConsumerClaimId=Claim, OriginalGatewayInstanceId="gateway-a", OriginalRoutingOwnerFencingToken=7,
        PlacementId=Placement, ZoneId="zone-a", ZoneName="Zone", PlacementSessionEpoch=3, CommandEpoch=5, Sequence=7, Operation="Gather", CommandInputHash=new string('A',64),
    };
    private static NormalProgressRecordedQueryResponse RecordedQueryResponse() => new() { Outcome = "Recorded", RecordedResponse = new NormalProgressResponse
    {
        Outcome = "Ok", Recorded = true, CommandEpoch = 5, NextSequence = 8, ProgressRevision = 4, ChangedDomains = ["Inventory"],
        Player = new PlayerSnapshot { UserId = "alice", ProgressRevision = 4, CatalogVersion = 1, CatalogFingerprint = "fingerprint", Status = new ProgressStatusSnapshot { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
    }};
}
