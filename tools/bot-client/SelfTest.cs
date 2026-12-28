#nullable enable
using System.Numerics;
using LiteNetLib.Utils;
using NetworkPackets.Movement;
using NetworkPackets.Zone;

namespace Seamless.BotClient;
internal static class SelfTest
{
    static void Check(bool ok, string name)
    {
        if (!ok)
            throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    public static int Run()
    {
        try
        {
            var bots = new HashSet<int>();
            var pending = new BotSession(bots)
            {
                Group = new Group(), Index = 0, Behavior = BehaviorFactory.Create("idle", 0, []),
                AccountIndex = 0, Token = "test", RecoveryPending = true, RecoveryRejections = 1
            };
            Check(BotRunner.RetryRecovery(pending, 5) && pending.AccountIndex == 0, "retry same auth session");
            Check(BotRunner.RetryRecovery(pending, 25), "keep handoff token across pre-accept timeout");
            Check(!BotRunner.RetryRecovery(pending, 65), "expire stale retry token");
            pending.RecoveryPending = true;
            pending.RecoveryRejections++;
            Check(!BotRunner.RetryRecovery(pending, 12) && pending.AccountIndex == null, "defer blocked initial account");
            pending.Token = "accepted";
            pending.AccountIndex = 3;
            pending.WasAccepted = pending.RecoveryPending = true;
            pending.RecoveryRejections = 2;
            Check(BotRunner.RetryRecovery(pending, 15) && pending.AccountIndex == 3, "preserve accepted identity");
            Check(BotRunner.RetryRecovery(pending, 37) && pending.AccountIndex == 3, "retain accepted handoff identity on timeout");
            CheckAdmissionBackoff();
            var w = new WorldView(bots)
            {
                Zone = 21,
                Owner = 1,
                Position = new(-100, 0)
            };
            w.Entities[1] = new Entity
            {
                Id = 1,
                Type = "Entity/Player",
                Position = w.Position,
                Hp = 100,
                MaxHp = 100
            };
            w.Entities[2] = new Entity
            {
                Id = 2,
                Type = "Entity/Player",
                Position = new(-90, 0)
            };
            w.Entities[3] = new Entity
            {
                Id = 3,
                Type = "Entity/Enemy01",
                Position = new(-98, 0)
            };
            foreach (var name in Config.Behaviors)
            {
                var b = BehaviorFactory.Create(name, 123, []);
                var intent = b.Tick(w, 0);
                Check(name switch
                {
                    "idle" => intent.Movement == Vector2.Zero,
                    "wander" or "commute" or "follow" => intent.Movement != Vector2.Zero,
                    "fight" or "hunt" => intent.Attack != Vector2.Zero,
                    "churn" => b.Tick(w, 20).Churn,
                    _ => false
                }, "behavior " + name);
            }

            foreach (var preset in Config.Presets)
            {
                Config.Validate(Config.LoadScenario(preset));
                Check(true, "preset " + preset);
            }

            var parsed = System.Text.Json.JsonSerializer.Deserialize<Scenario>("{\"groups\":[{\"name\":\"walk\",\"behavior\":\"wander\",\"params\":{\"radius\":15,\"stayInZone\":true}}]}", Config.Json)!;
            Config.Validate(parsed);
            Check(parsed.Groups[0].Params["radius"] == "15", "JSON scenario parameters");
            bool invalid = false;
            try
            {
                Config.Validate(new Scenario { Groups = [new Group { Name = "x", Behavior = "invalid" }] });
            }
            catch (ArgumentException)
            {
                invalid = true;
            }

            Check(invalid, "invalid scenario");
            var processor = new NetPacketProcessor();
            MoveInputPacket? got = null;
            processor.SubscribeReusable<MoveInputPacket>(p => got = new MoveInputPacket { EntityId = p.EntityId, InputX = p.InputX });
            var writer = new NetDataWriter();
            processor.Write(writer, new MoveInputPacket { EntityId = 42, InputX = .5f });
            processor.ReadAllPackets(new NetDataReader(writer.CopyData()));
            Check(got?.EntityId == 42 && got.InputX == .5f, "packet roundtrip");
            var binding = new BindingState();
            Check(binding.Apply(new ZoneTransferredPacket { ZoneId = 21, BootLifecycleId = "a", BindingNonce = "first", CoordinateProtocolVersion = 1 }) && binding.Accept("first"), "first binding");
            Check(binding.Apply(new ZoneTransferredPacket { ZoneId = 22, BootLifecycleId = "b", BindingNonce = "second", CoordinateProtocolVersion = 1, OriginX = 100 }) && binding.Accept("second") && !binding.Accept("first"), "transfer binding");
            using (var hub = new NetworkHub(bots, new Metrics()))
            {
                hub.RetireBotId(2);
                Check(w.Leader == null, "retired bot is not a leader");
            }
            bool blocked = false;
            try
            {
                Config.ValidateProfile(new Profile { GatewayHost = "192.0.2.1" }, false);
            }
            catch (ArgumentException)
            {
                blocked = true;
            }

            Check(blocked, "remote refused");
            blocked = false;
            try
            {
                Config.ValidateLimit(51, 50);
            }
            catch (ArgumentException)
            {
                blocked = true;
            }

            Check(blocked, "bot limit");
            var gate = new AuthGate();
            gate.Observe(false);
            gate.Observe(false);
            gate.Observe(false);
            Check(gate.Stopped, "authentication stop");
            var session = new BotSession(new HashSet<int>())
            {
                Group = new Group { Name = "test" },
                Index = 0,
                Behavior = BehaviorFactory.Create("idle", 1, [])
            };
            var metrics = new Metrics();
            Check(session.RecordTimeout(metrics) && !session.RecordTimeout(metrics) && metrics.Failures["HandshakeTimeout"] == 1 && metrics.Disconnects.Count == 0, "timeout counted once");
            var connectionGate = new AuthGate();
            var identity = Authentication.RunAuthentication(connectionGate, () => Task.FromResult(("user", "token")), CancellationToken.None).GetAwaiter().GetResult();
            string? connectError = BotRunner.CompleteAuthentication(session, identity, () => throw new InvalidOperationException(), metrics);
            Check(connectError == "InvalidOperationException" && connectionGate.Failures == 0 && metrics.Failures["ConnectFailure"] == 1, "connection failure separate from authentication");
            var registrationGate = new AuthGate();
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    Authentication.RunAuthentication<int>(registrationGate, () =>
                    {
                        registrationGate.RegistrationSucceeded();
                        throw new AuthenticationFailureException("LoginRejected");
                    }, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (AuthenticationFailureException)
                {
                }
            }
            Check(registrationGate.Stopped, "registration success followed by login failure stops");
            var registerOnlyGate = new AuthGate();
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    Authentication.RunAuthentication<int>(registerOnlyGate, () => throw new AuthenticationFailureException("RegistrationRejected"), CancellationToken.None, () => true).GetAwaiter().GetResult();
                }
                catch (AuthenticationFailureException)
                {
                    registerOnlyGate.Observe(true);
                }
            }
            Check(registerOnlyGate.Stopped, "registration failures stop despite other login success");
            var rpcGate = new AuthGate();
            try
            {
                Authentication.RunAuthentication<int>(rpcGate, () => throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "test")), CancellationToken.None, () => true).GetAwaiter().GetResult();
            }
            catch (AuthenticationFailureException)
            {
            }
            Check(rpcGate.RegisterFailures == 1, "registration transport failure counted");
            using (var handler = Authentication.CreateHttpHandler())
            {
                var native = Authentication.CreateChannelOptions("native", handler);
                var web = Authentication.CreateChannelOptions("grpc-web", handler);
                Check(!handler.AllowAutoRedirect && ReferenceEquals(native.HttpHandler, handler) && web.HttpHandler is Grpc.Net.Client.Web.GrpcWebHandler webHandler && ReferenceEquals(webHandler.InnerHandler, handler), "native and grpc-web HTTP redirects disabled");
            }
            Check(!Config.CanAdd(1, int.MaxValue, 50) && !Config.CanAdd(int.MaxValue, 1, int.MaxValue), "add integer overflow rejected");
            blocked = false;
            try
            {
                Config.ValidateGroupLimit([new Group { Count = int.MaxValue }, new Group { Count = int.MaxValue }], int.MaxValue);
            }
            catch (ArgumentException)
            {
                blocked = true;
            }
            Check(blocked, "group sum overflow rejected");
            blocked = false;
            try
            {
                Authentication.ValidateAccountRoot(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../inside")));
            }
            catch (ArgumentException)
            {
                blocked = true;
            }
            Check(blocked, "account root inside repository rejected");
            blocked = false;
            try
            {
                Authentication.ValidateAccountRoot("relative");
            }
            catch (ArgumentException)
            {
                blocked = true;
            }
            Check(blocked, "relative account root rejected");
            if (OperatingSystem.IsWindows())
                CheckAccountJunction();
            var budget = new RegistrationBudget(2);
            Check(budget.TryTake() && budget.TryTake() && !budget.TryTake(), "registration budget");
            var slots = new SlotPool();
            int nextSlot = 0;
            int firstSlot = slots.Take(ref nextSlot);
            slots.Take(ref nextSlot);
            slots.Release(firstSlot);
            Check(slots.Take(ref nextSlot) == firstSlot, "retired account slot reused");
            var retired = new BotSession([]) { Group = new Group { Name = "test" }, Index = firstSlot, Behavior = new IdleBehavior(), Removed = true };
            var retirementList = new List<BotSession> { retired };
            BotRunner.ReapRemoved(retirementList, retired, slots);
            Check(retirementList.Count == 1, "authenticating session retained");
            BotRunner.ReapRemoved(retirementList, null, slots);
            Check(retirementList.Count == 0 && slots.Take(ref nextSlot) == firstSlot, "removed session reaped and slot reused");
            var batched = new List<BotSession>();
            var batchSlots = new SlotPool();
            int batchNext = 0;
            var batchGroup = new Group { Name = "batch" };
            var batchBots = new HashSet<int>();
            Check(BotRunner.TryAddSessions(batched, batchGroup, 0, 1, null, batchSlots, ref batchNext, batchBots, 0) && batched.Count == 0, "zero-sized initial group allowed");
            Check(BotRunner.TryAddSessions(batched, batchGroup, 1, 1, null, batchSlots, ref batchNext, batchBots, 0), "initial batch allocation");
            for (int i = 0; i < 100; i++)
            {
                batched[0].Removed = true;
                if (!BotRunner.TryAddSessions(batched, batchGroup, 1, 1, null, batchSlots, ref batchNext, batchBots, 0))
                    throw new InvalidOperationException("batched remove/add");
            }
            Check(batched.Count == 1 && batched[0].Index == 0 && batchNext == 1, "batched remove/add reuses bounded slot");
            batched[0].Removed = true;
            Check(!BotRunner.TryAddSessions(batched, batchGroup, 1, 1, batched[0], batchSlots, ref batchNext, batchBots, 0), "authenticating removed slot remains reserved");
            batched[0].Draining = true;
            Check(!BotRunner.TryAddSessions(batched, batchGroup, 1, 1, null, batchSlots, ref batchNext, batchBots, 0), "draining removed slot remains reserved");
            var noLeader = new WorldView([]) { Owner = 1, Position = Vector2.Zero, Zone = 21 };
            noLeader.Entities[3] = new Entity { Id = 3, Type = "Entity/Enemy01", Position = new(1, 0) };
            Check(BehaviorFactory.Create("fight", 1, []).Tick(noLeader, 0).Attack == Vector2.Zero && BehaviorFactory.Create("fight", 1, new() { ["solo"] = "true" }).Tick(noLeader, 0).Attack != Vector2.Zero, "fight requires leader unless solo");
            var leaderWorld = new WorldView([]) { Owner = 1, Position = Vector2.Zero, Zone = 21 };
            leaderWorld.Entities[2] = new Entity { Id = 2, Type = "Entity/Player", Position = new(5, 0) };
            leaderWorld.Entities[4] = new Entity { Id = 4, Type = "Entity/Player", Position = new(9, 0) };
            var fight = new FightBehavior([]);
            fight.Tick(leaderWorld, 0);
            leaderWorld.Entities[4].Position = new(1, 0);
            fight.Tick(leaderWorld, 1);
            Check(fight.LeaderId == 2, "fight keeps visible leader");
            leaderWorld.Entities.Remove(2);
            fight.Tick(leaderWorld, 2);
            Check(fight.LeaderId == 4, "fight replaces lost leader");
            session.TimeoutCounted = false;
            session.Started = 1;
            Check(session.TimeoutStage(22, 20, true) == "AcceptedTimeout", "accepted deadline");
            session.Accepted = true;
            session.AcceptedAt = 1;
            Check(session.TimeoutStage(22, 20, true) == "BindingTimeout", "binding deadline");
            session.Binding.Nonce = "test";
            session.OwnerLostAt = 1;
            Check(session.TimeoutStage(22, 20, true) == "OwnerTimeout", "owner deadline after binding");
            session.EverJoined = true;
            session.LoseOwner(100, false);
            Check(session.TimeoutStage(100, 20, true) == null && session.TimeoutStage(121, 20, true) == "OwnerTimeout", "despawn owner deadline starts at loss");
            Check(BotRunner.AdmissionFailure(session, 5, 121, true) == "AwaitingOwner" && BotRunner.AdmissionFailures([session], 5, 121).GetValueOrDefault("Disconnected") == 1, "previously joined but unrecovered fails");
            session.World.Owner = 42;
            session.Attempts = 3;
            Check(BotRunner.AdmissionFailure(session, 5, 121, true) == null, "recovered session succeeds");
            session.LoseOwner(100, true);
            Check(BotRunner.AdmissionFailure(session, 5, 110, true) == null && BotRunner.AdmissionFailure(session, 5, 121, true) == "AwaitingOwner", "only in-deadline transition is exempt");
            session.TransitionOwnerPending = false;
            CheckChurnCycle();
            session.Draining = false;
            session.ChurnPending = false;
            session.Attempts = 6;
            Check(BotRunner.AdmissionFailures([session], 5, 121).GetValueOrDefault("ReconnectLimit") == 1, "failed admission and exhausted retries reflected in exit state");
            Check(!new AdmissionSnapshot().Accept("user", new SessionAcceptedPacket(), new ClientProgressCommandState()), "accepted requires full snapshot");
            var snapshot = new AdmissionSnapshot();
            var begin = new ProgressStateBatchBeginPacket { ProtocolVersion = 2, BatchSequence = 1, Kind = 1, ChangedDomainMask = 255, InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1, QuestCount = 6, QuestObjectiveCount = 13, SkillCount = 10, SkillLoadoutCount = 6, CompendiumCount = 18, ShopCatalogCount = 18, RecipeCount = 6, RecipeIngredientCount = 12 };
            var end = new ProgressStateBatchEndPacket();
            foreach (var property in typeof(ProgressStateBatchBeginPacket).GetProperties())
                typeof(ProgressStateBatchEndPacket).GetProperty(property.Name)!.SetValue(end, property.GetValue(begin));
            Check(snapshot.Begin(begin) && !snapshot.End(end), "snapshot rejects missing packets");
            var invalidSnapshot = new AdmissionSnapshot();
            Check(invalidSnapshot.Begin(begin) && invalidSnapshot.Observe(new InventorySlotStatePacket { SlotIndex = 0 }) && !invalidSnapshot.Observe(new InventorySlotStatePacket { SlotIndex = 0 }) && !invalidSnapshot.Observe(new CurrencyStatePacket { Gold = -1 }), "snapshot rejects duplicate and invalid state");
            var packets = new List<object>();
            for (int i = 0; i < 24; i++)
                packets.Add(new InventorySlotStatePacket { SlotIndex = i });
            for (int i = 0; i < 3; i++)
                packets.Add(new EquipmentSlotStatePacket { EquipSlot = i });
            packets.Add(new CurrencyStatePacket());
            packets.Add(new StatusStatePacket());
            for (int i = 0; i < 6; i++)
            {
                int count = i == 0 ? 3 : 2;
                packets.Add(new QuestStatePacket { QuestId = $"quest{i}", ObjectiveCount = count });
                for (int j = 0; j < count; j++)
                    packets.Add(new QuestObjectiveStatePacket { QuestId = $"quest{i}", ObjectiveIndex = j });
            }
            for (int i = 0; i < 10; i++)
                packets.Add(new SkillStatePacket { SkillId = $"skill{i}" });
            for (int i = 0; i < 6; i++)
                packets.Add(new SkillLoadoutStatePacket { Slot = i });
            for (int i = 0; i < 18; i++)
            {
                packets.Add(new CompendiumEntryStatePacket { EntryId = $"item{i}" });
                packets.Add(new ShopCatalogEntryPacket { ItemId = $"item{i}", EquipSlot = -1, MaxStack = 1 });
            }
            for (int i = 0; i < 6; i++)
            {
                packets.Add(new RecipeStatePacket { RecipeId = $"recipe{i}", ResultItemId = "item", ResultCount = 1, IngredientCount = 2 });
                for (int j = 0; j < 2; j++)
                    packets.Add(new RecipeIngredientStatePacket { RecipeId = $"recipe{i}", IngredientIndex = j, ItemId = "item", Count = 1 });
            }
            foreach (var packet in packets)
                if (!snapshot.Observe(packet))
                    throw new InvalidOperationException("snapshot packet count or value");
            Check(!snapshot.Observe(new InventorySlotStatePacket()), "snapshot rejects excess state");
            end.ProgressRevision = 1;
            Check(!snapshot.End(end), "snapshot rejects mismatched header");
            end.ProgressRevision = 0;
            string sessionId = Guid.NewGuid().ToString("D");
            Check(snapshot.End(end) && !snapshot.Accept("", new SessionAcceptedPacket { ProtocolVersion = 2, SessionId = sessionId, CommandEpoch = 1, NextSequence = 1 }, new ClientProgressCommandState()) && !snapshot.Accept("user", new SessionAcceptedPacket { ProtocolVersion = 2, SessionId = sessionId, CommandEpoch = 0, NextSequence = 1 }, new ClientProgressCommandState()) && snapshot.Accept("user", new SessionAcceptedPacket { ProtocolVersion = 2, SessionId = sessionId, CommandEpoch = 1, NextSequence = 1 }, new ClientProgressCommandState()), "snapshot and accepted identity validation");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("FAIL " + e.Message);
            return 1;
        }
    }

    static void CheckAdmissionBackoff()
    {
        var login = new LoginBackoff();
        var gate = new AuthGate();
        for (int failures = 1; failures <= 3; failures++)
        {
            var unavailable = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "test"));
            try
            {
                Authentication.RunAuthentication<int>(gate, () => Task.FromException<int>(unavailable), CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (AuthenticationFailureException error)
            {
                Check(error.IsLoginUnavailable && gate.LoginFailures == failures, $"login unavailable counted once ({failures})");
                login.ObserveUnavailable(10 * failures, gate.LoginFailures);
            }
            double retryAt = 10 * failures + Math.Pow(2, failures);
            Check(!login.CanStart(retryAt - .01) && login.CanStart(retryAt), $"global login cooldown ({failures})");
        }
        Check(gate.Stopped, "global cooldown preserves three-failure stop");
        login.ObserveUnavailable(100, 20);
        Check(!login.CanStart(129.99) && login.CanStart(130), "global login cooldown is capped");

        var pacing = new AdmissionPacer();
        Check(pacing.CanStart(10), "normal admission is unpaced");
        pacing.ObservePressure(10);
        Check(!pacing.CanStart(14.99) && pacing.CanStart(15), "admission pressure pauses the next wave");
        pacing.Started(15);
        Check(!pacing.CanStart(15.99) && pacing.CanStart(16), "admission pressure spaces simultaneous retries");
        pacing.ObservePressure(16);
        Check(!pacing.CanStart(20.99) && pacing.CanStart(21), "repeated admission pressure extends the pause");
        pacing.Started(46);
        Check(pacing.CanStart(46), "admission pace recovers when pressure expires");

        var bot = new BotSession([]) { Group = new Group(), Index = 0, Behavior = BehaviorFactory.Create("idle", 0, []), Token = "test", Attempts = 1 };
        NetworkHub.ApplyRejection(bot, NetworkHub.RejectionCategory("ZoneReadyTimeout"));
        Check(bot.DisconnectCause == "ZoneReadyTimeout" && BotRunner.CanReuseLogin(bot, 10) &&
            bot.RecoveryRejections == 0 && bot.ReconnectDelay("ZoneReadyTimeout") == 5, "ready timeout keeps the same login and slows retry");
        bot.WasAccepted = true;
        Check(bot.RecordTimeout(new Metrics(), "OwnerTimeout") && BotRunner.CanReuseLogin(bot, 15) &&
            bot.ReconnectDelay("OwnerTimeout") == 5, "owner timeout keeps the accepted identity and slows retry");
        bot.Attempts = 8;
        Check(bot.ReconnectDelay("OwnerTimeout") == 30, "owner timeout retry delay is capped");
        NetworkHub.ApplyRejection(bot, NetworkHub.RejectionCategory("Invalid remote authentication."));
        Check(bot.DisconnectCause == "InvalidRemoteAuthentication" && !BotRunner.CanReuseLogin(bot, 15), "invalid authentication discards the cached token");
        Check(NetworkHub.RejectionCategory("ProtocolMismatch: trade proof mode is not enabled.") == "ProtocolMismatch" &&
            NetworkHub.RejectionCategory("Zone is restarting.") == "ZoneRestarting" &&
            NetworkHub.RejectionCategory("Busy") == "Busy" &&
            NetworkHub.RejectionCategory("SessionExpired") == "SessionExpired" &&
            NetworkHub.RejectionCategory("unexpected response") == "Other", "C++ rejection categories use a bounded allowlist");
    }

    // 予定された churn の 1 周を、実際に Connect / Accepted / binding / owner で変わるフィールドの順にたどる。
    // 終了判定が「周回の途中」を失敗に数えず、途中の失敗では数えることを確かめる。
    private static void CheckChurnCycle()
    {
        var metrics = new Metrics();
        var session = new BotSession([]) { Group = new Group { Name = "churn" }, Index = 0, Behavior = new IdleBehavior(), EverJoined = true };

        // 正常切断の準備中（接続あり・入場済み）。
        session.Accepted = true;
        session.Binding.Nonce = "before";
        session.World.Owner = 7;
        session.ChurnPending = true;
        session.Draining = true;
        Check(BotRunner.AdmissionFailure(session, 5, 10, true) == null, "churn cycle: draining is exempt");

        // 予定どおり切断済み（Disconnect 後の状態）。
        session.Draining = false;
        session.Planned = true;
        session.Accepted = false;
        session.Binding.Nonce = "";
        session.World.Owner = 0;
        Check(BotRunner.AdmissionFailure(session, 5, 12, false) == null, "churn cycle: planned offline is exempt");

        // Connect が Planned を外した直後（accepted 待ち）。
        session.Planned = false;
        session.Started = 14;
        Check(BotRunner.AdmissionFailure(session, 5, 15, true) == null, "churn cycle: reconnect before accepted is exempt");

        // accepted を受けた後、binding 待ち。
        session.Accepted = true;
        session.AcceptedAt = 16;
        Check(BotRunner.AdmissionFailure(session, 5, 17, true) == null, "churn cycle: accepted before binding is exempt");

        // binding を受けた後、owner 待ち。
        session.Binding.Nonce = "after";
        session.OwnerLostAt = 18;
        Check(BotRunner.AdmissionFailure(session, 5, 19, true) == null, "churn cycle: binding before owner is exempt");
        Check(metrics.ChurnCycles == 0 && session.ChurnCompleted == 0, "churn cycle: not counted before owner");

        // owner を得て 1 周が完了する。
        session.World.Owner = 8;
        session.CompleteChurnCycle(metrics);
        Check(!session.ChurnPending && metrics.ChurnCycles == 1 && session.ChurnCompleted == 1, "churn cycle: completes at owner");
        session.CompleteChurnCycle(metrics);
        Check(metrics.ChurnCycles == 1, "churn cycle: counted once");
        Check(BotRunner.AdmissionFailure(session, 5, 20, true) == null, "churn cycle: rejoined session succeeds");

        // 周回の途中で期限切れになったら、除外を外して失敗に数える。
        session.ChurnPending = true;
        session.World.Owner = 0;
        session.OwnerLostAt = 30;
        Check(session.TimeoutStage(51, 20, true) == "OwnerTimeout" && session.RecordTimeout(metrics, "OwnerTimeout"), "churn cycle: owner deadline still applies");
        Check(!session.ChurnPending && BotRunner.AdmissionFailure(session, 5, 51, true) == "AwaitingOwner", "churn cycle: timeout ends the exemption");

        // 周回の途中で想定外の切断・認証や接続の失敗が起きたら、同じく失敗に数える。
        session.TimeoutCounted = false;
        session.ChurnPending = true;
        session.AbortChurnCycle();
        Check(BotRunner.AdmissionFailure(session, 5, 60, false) == "Disconnected", "churn cycle: unexpected disconnect is not exempt");

        // 再接続の上限を超えた BOT は、周回中の印が残っていても失敗に数える。
        session.ChurnPending = true;
        session.Attempts = 6;
        Check(BotRunner.AdmissionFailure(session, 5, 70, false) == "ReconnectLimit", "churn cycle: exhausted retries are not exempt");

        // 再ログインの認証がすでに失敗しているのに、ループが処理する前に終了条件が成立した場合。
        BotSession Offline() => new([]) { Group = new Group { Name = "churn" }, Index = 0, Behavior = new IdleBehavior(), EverJoined = true, ChurnPending = true, Planned = true };
        var failedLogin = Offline();
        var failedTask = Task.FromException<(string UserId, string Token)>(new InvalidOperationException("login rejected"));
        Check(BotRunner.AdmissionFailure(failedLogin, 5, 80, false) == null, "churn cycle: offline before the result is known is exempt");
        Check(BotRunner.ReflectFailedAuthentication(failedTask, failedLogin) && !failedLogin.ChurnPending && failedLogin.Attempts == 1, "exit: failed pending authentication ends the churn cycle");
        Check(BotRunner.AdmissionFailures([failedLogin], 5, 80).GetValueOrDefault("Disconnected") == 1, "exit: failed pending authentication is counted");
        _ = failedTask.Exception;

        // 実行中の認証、キャンセルされた認証は失敗ではない。
        var running = Offline();
        var runningTask = new TaskCompletionSource<(string UserId, string Token)>().Task;
        Check(!BotRunner.ReflectFailedAuthentication(runningTask, running) && BotRunner.AdmissionFailure(running, 5, 80, false) == null, "exit: authentication still running stays exempt");
        var canceled = Offline();
        var canceledTask = Task.FromCanceled<(string UserId, string Token)>(new CancellationToken(true));
        Check(!BotRunner.ReflectFailedAuthentication(canceledTask, canceled) && BotRunner.AdmissionFailure(canceled, 5, 80, false) == null, "exit: canceled authentication stays exempt");
        Check(!BotRunner.ReflectFailedAuthentication(null, running) && !BotRunner.ReflectFailedAuthentication(failedTask, null), "exit: nothing pending changes nothing");

        // 終了処理が打ち切った認証（RpcException(Cancelled)）は失敗数に数えない。
        static Grpc.Core.RpcException Rpc(Grpc.Core.StatusCode code) => new(new Grpc.Core.Status(code, "test"));
        static AuthGate TwoLoginFailures()
        {
            var gate = new AuthGate();
            gate.Observe(false);
            gate.Observe(false);
            return gate;
        }
        static Exception? Attempt(AuthGate gate, Exception error, CancellationToken ct)
        {
            try
            {
                Authentication.RunAuthentication<int>(gate, () => Task.FromException<int>(error), ct).GetAwaiter().GetResult();
                return null;
            }
            catch (Exception caught)
            {
                return caught;
            }
        }
        var canceledToken = new CancellationToken(true);
        var shutdownGate = TwoLoginFailures();
        Check(Attempt(shutdownGate, Rpc(Grpc.Core.StatusCode.Cancelled), canceledToken) is OperationCanceledException && shutdownGate.LoginFailures == 2 && !shutdownGate.Stopped, "exit: RPC canceled by shutdown is not an authentication failure");
        var deadlineGate = TwoLoginFailures();
        Check(Attempt(deadlineGate, Rpc(Grpc.Core.StatusCode.DeadlineExceeded), canceledToken) is AuthenticationFailureException && deadlineGate.Stopped, "exit: deadline during shutdown still counts");
        var serverCancelGate = TwoLoginFailures();
        Check(Attempt(serverCancelGate, Rpc(Grpc.Core.StatusCode.Cancelled), CancellationToken.None) is AuthenticationFailureException && serverCancelGate.Stopped, "exit: cancellation without shutdown still counts");

        // 終了時の状態は取得した時点で固定され、その後に認証停止へ変わっても結果は変わらない。
        var endGate = TwoLoginFailures();
        var waiting = Offline();
        var end = BotRunner.EndState.Capture(endGate, [waiting], 5, 80, runningTask, waiting);
        endGate.Observe(false);
        Check(endGate.Stopped && !end.AuthStopped && end.FailedBots == 0 && end.ExhaustedBots == 0 && end.Reasons.Count == 0, "exit: end state is fixed when shutdown begins");
        var stoppedGate = TwoLoginFailures();
        stoppedGate.Observe(false);
        var rejected = Offline();
        var endAfterFailure = BotRunner.EndState.Capture(stoppedGate, [rejected], 5, 80, failedTask, rejected);
        Check(endAfterFailure.AuthStopped && endAfterFailure.FailedBots == 1 && endAfterFailure.Reasons.GetValueOrDefault("Disconnected") == 1, "exit: end state includes failures known before shutdown");
    }

    private static void CheckAccountJunction()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "bot-client-selftest-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(fixture, "accounts");
        string repository = Path.Combine(fixture, "repo");
        string target = Path.Combine(repository, "store");
        string link = Path.Combine(root, Config.ProfileKey(new Profile()));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        Directory.CreateDirectory(target);
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (string arg in new[] { "/c", "mklink", "/J", link, target })
                start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("junction creation failed");
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("junction creation failed");
            bool refused = false;
            try
            {
                Authentication.ValidateAccountPaths(root, Config.ProfileKey(new Profile()));
            }
            catch (ArgumentException)
            {
                refused = true;
            }
            Check(refused, "account profile junction into repository rejected");
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(fixture, true);
        }
    }
}
