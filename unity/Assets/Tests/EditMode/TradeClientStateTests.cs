using LiteNetLib.Utils;
using NUnit.Framework;
using System.Reflection;
using UnityEngine;

/// <summary>取引実証クライアントの JSON 境界と、未解決要求・表示順序を検証します。</summary>
[TestFixture]
public class TradeClientStateTests
{
    [Test]
    public void JsonLongRoundTrip_PreservesValuesBeyondInt32()
    {
        var request = new TradeRequest
        {
            ProtocolVersion = 1,
            Operation = "UpdateOffer",
            CommandEpoch = 9_223_372_036L,
            Sequence = 2_147_483_648L,
            Gold = 1_000_000_000L,
            Lines = new[] { new TradeLine { StackId = "stack-a", Quantity = 3_000_000_000L } },
            EventId = "event-1",
        };

        TradeRequest received = JsonUtility.FromJson<TradeRequest>(JsonUtility.ToJson(request));

        Assert.AreEqual(request.CommandEpoch, received.CommandEpoch);
        Assert.AreEqual(request.Sequence, received.Sequence);
        Assert.AreEqual(request.Gold, received.Gold);
        Assert.AreEqual(request.Lines[0].Quantity, received.Lines[0].Quantity);
        Assert.AreEqual("event-1", received.EventId);
    }

    [Test]
    public void PendingMutation_RetriesTheExactSameJsonUntilRecorded()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 42, NextSequence = 7 });

        Assert.IsTrue(state.TryCreateMutation("CreateTrade", string.Empty, "peer", 0, string.Empty, 0,
            new[] { new TradeLine { StackId = "stack-a", Quantity = 1 } }, out TradeEnvelopeRequestPacket original, out _));
        Assert.IsTrue(state.TryGetPendingEnvelope(out TradeEnvelopeRequestPacket retry));
        Assert.AreEqual(original.Json, retry.Json);
        Assert.AreEqual(original.RequestId, retry.RequestId);
        Assert.IsFalse(state.TryCreateMutation("CreateTrade", string.Empty, "other", 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out _, out _));

        state.ApplyResponse(new TradeResponse { Outcome = "Unknown", Recorded = false, CommandEpoch = 42, NextSequence = 7 });
        Assert.IsTrue(state.HasPendingMutation);
        Assert.IsTrue(state.TryGetPendingEnvelope(out TradeEnvelopeRequestPacket afterUnknown));
        Assert.AreEqual(original.Json, afterUnknown.Json);

        state.ApplyResponse(new TradeResponse { Outcome = "Created", Recorded = true, CommandEpoch = 42, NextSequence = 8 });
        Assert.IsFalse(state.HasPendingMutation);
        Assert.IsFalse(state.TryGetPendingEnvelope(out _));
    }

    [Test]
    public void Revisions_DiscardStaleAndDoNotReopenATerminalTrade()
    {
        var state = new TradeClientState();
        Assert.IsTrue(state.ApplyResponse(new TradeResponse
        {
            Trade = new TradeView { TradeId = "trade-1", State = "Open", Revision = 5 },
            Player = new TradePlayer { Revision = 9, Gold = 100 },
        }));
        Assert.IsTrue(state.ApplyResponse(new TradeResponse
        {
            Trade = new TradeView { TradeId = "trade-1", State = "Completed", Revision = 6 },
            Player = new TradePlayer { Revision = 10, Gold = 130 },
        }));

        Assert.IsFalse(state.ApplyResponse(new TradeResponse
        {
            Trade = new TradeView { TradeId = "trade-1", State = "Open", Revision = 7 },
            Player = new TradePlayer { Revision = 8, Gold = 1 },
        }));

        Assert.AreEqual("Completed", state.Trade.State);
        Assert.AreEqual(6, state.Trade.Revision);
        Assert.AreEqual(10, state.Player.Revision);
        Assert.AreEqual(130, state.Player.Gold);
    }

    [Test]
    public void NewerCommandEpoch_ResetsSequenceInsteadOfTakingThePriorEpochMaximum()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 4, NextSequence = 99 });
        state.ApplyResponse(new TradeResponse { CommandEpoch = 5, NextSequence = 1 });
        state.ApplyResponse(new TradeResponse { CommandEpoch = 4, NextSequence = 100 });

        Assert.AreEqual(5, state.CommandEpoch);
        Assert.AreEqual(1, state.NextSequence);
    }

    [Test]
    public void Acceptance_OnlyShowsSuccessAfterCompleted()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse
        {
            Outcome = "AcceptedAwaitingPeer",
            Recorded = true,
            Trade = new TradeView { TradeId = "trade-1", State = "Open", Revision = 3 },
        });

        StringAssert.DoesNotContain("確定", state.Status);
        Assert.AreEqual("Open", state.Trade.State);

        state.ApplyResponse(new TradeResponse
        {
            Outcome = "Accepted",
            Recorded = true,
            Trade = new TradeView { TradeId = "trade-1", State = "Completed", Revision = 4 },
        });

        Assert.AreEqual("取引が確定しました。", state.Status);
    }

    [Test]
    public void ParserBoundaries_RejectInvalidOrOverflowAndMeasureUtf8Envelope()
    {
        Assert.IsTrue(TradeClientState.TryParseNonNegativeLong("0", TradeClientState.MaxGoldOffer, out long zero));
        Assert.AreEqual(0, zero);
        Assert.IsTrue(TradeClientState.TryParseNonNegativeLong("1000000000", TradeClientState.MaxGoldOffer, out _));
        Assert.IsFalse(TradeClientState.TryParseNonNegativeLong("1000000001", TradeClientState.MaxGoldOffer, out _));
        Assert.IsFalse(TradeClientState.TryParseNonNegativeLong("-1", TradeClientState.MaxGoldOffer, out _));
        Assert.IsFalse(TradeClientState.TryParseNonNegativeLong("+1", TradeClientState.MaxGoldOffer, out _));
        Assert.IsFalse(TradeClientState.TryParsePositiveLong("9223372036854775808", long.MaxValue, out _));
        Assert.IsFalse(TradeClientState.TryParsePositiveLong("0", long.MaxValue, out _));
        Assert.IsTrue(TradeClientState.IsRequestEnvelopeWithinLimit(new string('a', TradeClientState.MaxRequestEnvelopeBytes)));
        Assert.IsFalse(TradeClientState.IsRequestEnvelopeWithinLimit(new string('a', TradeClientState.MaxRequestEnvelopeBytes + 1)));
        Assert.IsFalse(TradeClientState.IsRequestEnvelopeWithinLimit(new string('あ', TradeClientState.MaxRequestEnvelopeBytes / 2)));
        Assert.IsTrue(TradeClientState.IsResponseEnvelopeWithinLimit(new string('a', TradeClientState.MaxRequestEnvelopeBytes + 1)));
        Assert.IsFalse(TradeClientState.IsResponseEnvelopeWithinLimit(new string('a', TradeClientState.MaxResponseEnvelopeBytes + 1)));
    }

    [Test]
    public void PermanentUnrecordedRejection_ClearsOnlySafeFailuresAndPreservesExpiredEpochCommand()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 8, NextSequence = 2 });
        Assert.IsTrue(state.TryCreateMutation("CancelTrade", "trade-1", string.Empty, 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out _, out _));

        state.ApplyResponse(new TradeResponse { Outcome = "InvalidInput", Recorded = false, CommandEpoch = 8, NextSequence = 2 });
        Assert.IsFalse(state.HasPendingMutation);

        Assert.IsTrue(state.TryCreateMutation("CancelTrade", "trade-1", string.Empty, 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out _, out _));
        state.ApplyResponse(new TradeResponse { Outcome = "CommandEpochExpired", Recorded = false, CommandEpoch = 8, NextSequence = 2 });

        Assert.IsTrue(state.HasPendingMutation);
        Assert.IsTrue(state.NeedsCommandResultResolution);
        Assert.IsTrue(state.TryGetCommandResultLookup(out long epoch, out long sequence));
        Assert.AreEqual(8, epoch);
        Assert.AreEqual(2, sequence);
    }

    [Test]
    public void SessionExpiredAfterCommitReplyLoss_PreservesOldKeyUntilNewSessionResolvesIt()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 11, NextSequence = 4 });
        Assert.IsTrue(state.TryCreateMutation("AcceptOffer", "trade-1", string.Empty, 2, "hash", 0,
            System.Array.Empty<TradeLine>(), out _, out _));

        // 元の COMMIT 応答が失われ、別接続になった旧要求が SessionExpired と返る。
        state.ApplyResponse(new TradeResponse { Outcome = "SessionExpired", Recorded = false, CommandEpoch = 11, NextSequence = 4 });
        Assert.IsTrue(state.HasPendingMutation);
        Assert.IsTrue(state.RequiresRelogin);
        Assert.IsTrue(state.NeedsCommandResultResolution);

        // 再ログインで新しい現行 epoch が届いても、元の epoch/sequence で結果を照会する。
        state.MarkSessionReauthenticated("user-a");
        state.ApplyInitialSessionResponse(new TradeResponse { CommandEpoch = 12, NextSequence = 1 });
        Assert.IsTrue(state.TryGetCommandResultLookup(out long oldEpoch, out long oldSequence));
        Assert.AreEqual(11, oldEpoch);
        Assert.AreEqual(4, oldSequence);
        Assert.IsTrue(state.TryCreateRead("GetCommandResult", string.Empty, 1f, out TradeEnvelopeRequestPacket lookup, out _, oldEpoch, oldSequence));
        TradeRequest request = JsonUtility.FromJson<TradeRequest>(lookup.Json);
        Assert.AreEqual(11, request.CommandEpoch);
        Assert.AreEqual(4, request.Sequence);

        state.ApplyResponse(new TradeResponse { Outcome = "Accepted", Recorded = true, CommandEpoch = 11, NextSequence = 5 });
        Assert.IsFalse(state.HasPendingMutation);
        Assert.AreEqual(12, state.CommandEpoch);
        Assert.AreEqual(1, state.NextSequence);
    }

    [Test]
    public void OutboxNotification_DeduplicatesAndAcknowledgesTheSameEventId()
    {
        var state = new TradeClientState();
        var notification = new TradeResponse
        {
            Outcome = "Notification",
            NotificationEventId = "event-7",
            Trade = new TradeView { TradeId = "trade-7", State = "Completed", Revision = 8 },
            Player = new TradePlayer { Revision = 12, Gold = 130 },
        };

        Assert.IsTrue(state.ApplyOutboxNotification(notification));
        Assert.IsFalse(state.ApplyOutboxNotification(notification));
        Assert.AreEqual(12, state.Player.Revision);
        Assert.IsTrue(state.TryBeginOutboxAck("event-7", out TradeEnvelopeRequestPacket originalAck));
        Assert.IsTrue(state.TryGetPendingOutboxAck(out TradeEnvelopeRequestPacket retryAck));
        Assert.AreEqual(originalAck.Json, retryAck.Json);

        state.ApplyOutboxAck(new TradeResponse { Outcome = "NotificationAcknowledged", NotificationEventId = "event-7" });
        Assert.IsFalse(state.HasPendingOutboxAck);
    }

    [Test]
    public void OldOutboxTrade_DoesNotOverwriteCurrentOpenTrade()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { Trade = new TradeView { TradeId = "current", State = "Open", Revision = 4 } });

        state.ApplyOutboxNotification(new TradeResponse
        {
            Outcome = "Notification",
            NotificationEventId = "old-event",
            Trade = new TradeView { TradeId = "old", State = "Completed", Revision = 100 },
            Player = new TradePlayer { Revision = 9, Gold = 130 },
        });

        Assert.AreEqual("current", state.Trade.TradeId);
        Assert.AreEqual("Open", state.Trade.State);
        Assert.IsTrue(state.NeedsActiveTradeSnapshot);
    }

    [Test]
    public void PendingRead_ExpiresSoPollingCanRecoverAfterALostResponse()
    {
        var state = new TradeClientState();
        Assert.IsTrue(state.TryCreateRead("GetActiveTrade", string.Empty, now: 10f, out _, out _));
        Assert.IsTrue(state.HasPendingRead);
        Assert.IsFalse(state.ClearPendingReadIfExpired(now: 14.9f, timeoutSeconds: 5f));
        Assert.IsTrue(state.ClearPendingReadIfExpired(now: 15f, timeoutSeconds: 5f));
        Assert.IsFalse(state.HasPendingRead);
    }

    [Test]
    public void TradePackets_RoundTripWithLiteNetLibProperties()
    {
        var packet = new TradeEnvelopeRequestPacket { Json = "{\"Gold\":3000000000}", RequestId = "request-1" };
        var writer = new NetDataWriter();
        var processor = new NetPacketProcessor();
        processor.Write(writer, packet);

        TradeEnvelopeRequestPacket received = null;
        processor.SubscribeReusable<TradeEnvelopeRequestPacket>((value) => received = value);
        processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));

        Assert.NotNull(received);
        Assert.AreEqual(packet.Json, received.Json);
        Assert.AreEqual(packet.RequestId, received.RequestId);

        var responsePacket = new TradeEnvelopeResponsePacket { Json = "{\"Outcome\":\"Notification\"}", RequestId = "request-1" };
        var responseWriter = new NetDataWriter();
        var responseProcessor = new NetPacketProcessor();
        responseProcessor.Write(responseWriter, responsePacket);
        TradeEnvelopeResponsePacket responseReceived = null;
        responseProcessor.SubscribeReusable<TradeEnvelopeResponsePacket>(value => responseReceived = value);
        responseProcessor.ReadAllPackets(new NetDataReader(responseWriter.Data, 0, responseWriter.Length));

        Assert.NotNull(responseReceived);
        Assert.AreEqual(responsePacket.Json, responseReceived.Json);
        Assert.AreEqual(responsePacket.RequestId, responseReceived.RequestId);
    }

    [Test]
    public void CorrelationIds_KeepInitialSessionAndStaleRepliesFromReleasingPendingMutation()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 2, NextSequence = 1 });
        Assert.IsTrue(state.TryCreateMutation("CancelTrade", "trade-1", string.Empty, 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out TradeEnvelopeRequestPacket pending, out _));

        Assert.IsTrue(state.IsExpectedMutationResponse(pending.RequestId));
        Assert.IsFalse(state.IsExpectedMutationResponse("stale-request"));
        state.ApplyInitialSessionResponse(new TradeResponse { CommandEpoch = 3, NextSequence = 1, Player = new TradePlayer { Revision = 3 } });

        Assert.IsTrue(state.HasPendingMutation);
        Assert.AreEqual(3, state.CommandEpoch);
        Assert.AreEqual(1, state.NextSequence);
    }

    [Test]
    public void TradeSystem_IgnoresStaleEnvelopeResponseThroughRegisteredProcessor()
    {
        var host = new GameObject("TradeCorrelationWiring");
        try
        {
            Client client = host.AddComponent<Client>();
            EnsureClientAwake(client);
            typeof(Client).GetField("<TradeProofEnabled>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, true);
            TradeClientSystem trade = host.AddComponent<TradeClientSystem>();
            typeof(TradeClientSystem).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(trade, null);
            trade.State.ApplyResponse(new TradeResponse { CommandEpoch = 2, NextSequence = 1 });
            Assert.IsTrue(trade.State.TryCreateMutation("CancelTrade", "trade-1", string.Empty, 0, string.Empty, 0,
                System.Array.Empty<TradeLine>(), out TradeEnvelopeRequestPacket original, out _));

            NetPacketProcessor processor = (NetPacketProcessor)typeof(NetworkManagerBase)
                .GetField("processor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(client);
            var writer = new NetDataWriter();
            processor.Write(writer, new TradeEnvelopeResponsePacket
            {
                RequestId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                Json = JsonUtility.ToJson(new TradeResponse { Outcome = "SessionExpired", Recorded = false, CommandEpoch = 2, NextSequence = 1 }),
            });
            processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));
            Assert.IsTrue(trade.State.HasPendingMutation);
            Assert.IsFalse(trade.State.RequiresRelogin);

            writer.Reset();
            processor.Write(writer, new TradeEnvelopeResponsePacket
            {
                RequestId = original.RequestId,
                Json = JsonUtility.ToJson(new TradeResponse { Outcome = "Cancelled", Recorded = true, CommandEpoch = 2, NextSequence = 2 }),
            });
            processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));
            Assert.IsFalse(trade.State.HasPendingMutation);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void SessionAccepted_StaysRegisteredOnClientAndForwardsToTradeSystemEvent()
    {
        var host = new GameObject("TradeSessionWiring");
        try
        {
            Client client = host.AddComponent<Client>();
            EnsureClientAwake(client);
            typeof(Client).GetField("<TradeProofEnabled>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, true);
            TradeClientSystem trade = host.AddComponent<TradeClientSystem>();
            typeof(TradeClientSystem).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(trade, null);
            Assert.IsTrue(trade.State.TryCreateRead("GetActiveTrade", string.Empty, 1f, out _, out _));

            FieldInfo processorField = typeof(NetworkManagerBase).GetField("processor", BindingFlags.Instance | BindingFlags.NonPublic);
            NetPacketProcessor processor = processorField.GetValue(client) as NetPacketProcessor;
            Assert.NotNull(processor);
            var writer = new NetDataWriter();
            processor.Write(writer, new SessionAcceptedPacket { SessionId = "session-trade", ZoneId = -1 });
            processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));

            Assert.AreEqual("session-trade", client.SessionId);
            Assert.AreEqual(-1, client.CurrentZoneId);
            Assert.IsFalse(trade.State.HasPendingRead);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void ResultUnknown_KeepsOriginalCommandAndNotExecutedForcesEpochRefresh()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 9, NextSequence = 3 });
        Assert.IsTrue(state.TryCreateMutation("CancelTrade", "trade-a", string.Empty, 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out TradeEnvelopeRequestPacket original, out _));
        state.ApplyResponse(new TradeResponse { Outcome = "CommandEpochExpired", Recorded = false, CommandEpoch = 9, NextSequence = 3 });

        Assert.IsTrue(state.TryCreateRead("GetCommandResult", string.Empty, 1f, out _, out _, 9, 3));
        state.ApplyCommandResultResponse(new TradeResponse { Outcome = "ResultUnknown", Recorded = false, CommandEpoch = 9, NextSequence = 3 });
        Assert.IsTrue(state.HasPendingMutation);
        Assert.IsTrue(state.NeedsCommandResultResolution);
        Assert.IsTrue(state.TryGetPendingEnvelope(out TradeEnvelopeRequestPacket stillOriginal));
        Assert.AreEqual(original.RequestId, stillOriginal.RequestId);

        Assert.IsTrue(state.TryCreateRead("GetCommandResult", string.Empty, 2f, out _, out _, 9, 3));
        state.ApplyCommandResultResponse(new TradeResponse { Outcome = "RetrySameCommand", Recorded = false, CommandEpoch = 9, NextSequence = 3 });
        Assert.IsTrue(state.HasPendingMutation);
        Assert.IsFalse(state.NeedsCommandResultResolution);
        Assert.IsTrue(state.TryGetPendingEnvelope(out TradeEnvelopeRequestPacket retry));
        Assert.AreEqual(original.RequestId, retry.RequestId);

        state.ApplyResponse(new TradeResponse { Outcome = "CommandEpochExpired", Recorded = false, CommandEpoch = 9, NextSequence = 3 });
        Assert.IsTrue(state.TryCreateRead("GetCommandResult", string.Empty, 3f, out _, out _, 9, 3));
        state.ApplyCommandResultResponse(new TradeResponse { Outcome = "NotExecuted", Recorded = false, CommandEpoch = 10, NextSequence = 1 });
        Assert.IsFalse(state.HasPendingMutation);
        Assert.IsTrue(state.NeedsCommandEpochRefresh);
        Assert.IsFalse(state.TryCreateMutation("CancelTrade", "trade-a", string.Empty, 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out _, out _));

        state.ApplyCurrentCommandEpochResponse(new TradeResponse { CommandEpoch = 10, NextSequence = 1 });
        Assert.IsFalse(state.NeedsCommandEpochRefresh);
    }

    [Test]
    public void ReauthenticatedDifferentUser_DoesNotReleaseOriginalUsersPendingCommand()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse { CommandEpoch = 4, NextSequence = 1 });
        Assert.IsTrue(state.TryCreateMutation("CancelTrade", "trade-a", string.Empty, 0, string.Empty, 0,
            System.Array.Empty<TradeLine>(), out _, out _));
        state.SetPendingMutationUserId("user-a");
        // 通常切断経由では RequiresRelogin が未設定のまま別 account が SessionAccepted する場合がある。
        Assert.IsFalse(state.MarkSessionReauthenticated("user-b"));
        Assert.IsTrue(state.RequiresRelogin);
        Assert.IsTrue(state.HasPendingMutation);
        Assert.IsFalse(state.TryGetPendingEnvelope(out _));
        Assert.IsFalse(state.TryGetCommandResultLookup(out _, out _));
    }

    [Test]
    public void ProofInstaller_DoesNotAttachLegacyProgressSystems()
    {
        var host = new GameObject("TradeProofInstaller");
        try
        {
            Client client = host.AddComponent<Client>();
            typeof(Client).GetField("<TradeProofEnabled>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, true);

            ClientRuntimeFeatureInstaller.Install(client);

            Assert.NotNull(host.GetComponent<TradeClientSystem>());
            Assert.NotNull(host.GetComponent<TradeProofOverlay>());
            Assert.IsNull(host.GetComponent<ClientInventorySystem>());
            Assert.IsNull(host.GetComponent<ClientCombatSystem>());
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void ProofLegacyBootstraps_DoNotAttachLegacyComponentsAndTransportIsFailClosed()
    {
        var host = new GameObject("TradeProofLegacyBootstrap");
        try
        {
            Client client = host.AddComponent<Client>();
            typeof(Client).GetField("<TradeProofEnabled>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, true);

            System.Type[] legacyTypes =
            {
                typeof(ClientInventorySystem), typeof(ClientCombatSystem), typeof(ClientGuildSystem), typeof(ClientStatusSystem),
                typeof(ClientSkillSystem), typeof(ClientQuestSystem), typeof(ClientPartySystem), typeof(ClientChatSystem),
            };
            foreach (System.Type legacyType in legacyTypes)
                legacyType.GetMethod("Bootstrap", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);

            foreach (System.Type legacyType in legacyTypes)
                Assert.IsNull(host.GetComponent(legacyType), legacyType.Name);

            Assert.IsTrue(client.IsOutboundPacketAllowed(new SessionHelloTradePacket()));
            Assert.IsTrue(client.IsOutboundPacketAllowed(new TradeEnvelopeRequestPacket()));
            Assert.IsFalse(client.IsOutboundPacketAllowed(new SessionHelloPacket()));
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void ProofMode_BlocksWorldAndOfflineBootstrapsBeforeClientCreation()
    {
        var host = new GameObject("TradeProofBootstrapBoundary");
        string priorProofEnvironment = System.Environment.GetEnvironmentVariable("SEAMLESS_TRADE_PROOF");
        try
        {
            System.Environment.SetEnvironmentVariable("SEAMLESS_TRADE_PROOF", "1");
            int worldPresenterCountBefore = Object.FindObjectsByType<WorldInteractionPresenter>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None).Length;
            typeof(WorldInteractionPresenter).GetMethod("Bootstrap", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, null);
            int worldPresenterCountAfter = Object.FindObjectsByType<WorldInteractionPresenter>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None).Length;
            Assert.AreEqual(worldPresenterCountBefore, worldPresenterCountAfter);

            // Offline bootstrap は Client より先に作られるため、環境 opt-in だけで止まることを確認する。
            int bootstrapCountBefore = Object.FindObjectsByType<OfflineDebugPlayerBootstrap>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None).Length;
            typeof(OfflineDebugPlayerBootstrap).GetMethod("Install", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, null);
            int bootstrapCountAfter = Object.FindObjectsByType<OfflineDebugPlayerBootstrap>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None).Length;
            Assert.AreEqual(bootstrapCountBefore, bootstrapCountAfter);

            // Client 済みの経路も process opt-in に依存せず proof フラグで止める。
            System.Environment.SetEnvironmentVariable("SEAMLESS_TRADE_PROOF", "0");
            Client client = host.AddComponent<Client>();
            typeof(Client).GetField("<TradeProofEnabled>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, true);
            typeof(WorldInteractionPresenter).GetMethod("Bootstrap", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, null);
            Assert.IsNull(host.GetComponent<WorldInteractionPresenter>());
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("SEAMLESS_TRADE_PROOF", priorProofEnvironment);
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void DifferentAuthenticatedUser_ResetsUserScopedSnapshotAndOutboxAck()
    {
        var state = new TradeClientState();
        state.ApplyResponse(new TradeResponse
        {
            CommandEpoch = 8,
            NextSequence = 4,
            Trade = new TradeView { TradeId = "old-trade", State = "Open", Revision = 9 },
            Player = new TradePlayer { UserId = "old-user", Revision = 99, Gold = 300 },
        });
        Assert.IsTrue(state.TryBeginOutboxAck("old-event", out _));

        Assert.IsTrue(state.PrepareForAuthenticatedUser("new-user"));
        Assert.AreEqual("new-user", state.ActiveUserId);
        Assert.IsNull(state.Player);
        Assert.IsNull(state.Trade);
        Assert.AreEqual(0, state.CommandEpoch);
        Assert.AreEqual(0, state.NextSequence);
        Assert.IsFalse(state.HasPendingOutboxAck);
    }

    [Test]
    public void NormalLegacyBootstrap_StillAttachesItsComponent()
    {
        var host = new GameObject("NormalLegacyBootstrap");
        try
        {
            host.AddComponent<Client>();
            typeof(ClientInventorySystem).GetMethod("Bootstrap", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            Assert.NotNull(host.GetComponent<ClientInventorySystem>());
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void SessionHelloTradePacket_UsesTheFixedProtocolAndDefaults()
    {
        var packet = new SessionHelloTradePacket
        {
            AuthToken = "token",
            UserId = "user-a",
            InitialZoneName = "ignored-by-proof",
        };

        Assert.AreEqual(-1, packet.InitialZoneId);
        Assert.AreEqual(1, packet.ProtocolVersion);
        Assert.AreEqual("token", packet.AuthToken);
        Assert.AreEqual("user-a", packet.UserId);
    }

    private static void EnsureClientAwake(Client client)
    {
        FieldInfo processorField = typeof(NetworkManagerBase).GetField("processor", BindingFlags.Instance | BindingFlags.NonPublic);
        if (processorField.GetValue(client) != null)
            return;

        typeof(Client).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(client, null);
    }
}
