#nullable enable
using System.Text.Json;
using System.Collections.Concurrent;

namespace Seamless.BotClient;
internal static class BotRunner
{
    public static async Task<int> Run(Scenario scenario, Profile profile, string key, int max, double duration, string? output)
    {
        var gate = new AuthGate();
        var loginBackoff = new LoginBackoff();
        using var auth = new Authentication(profile, gate, max);
        var bots = new HashSet<int>();
        var metrics = new Metrics();
        using var net = new NetworkHub(bots, metrics);
        using var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopping.Cancel();
        };
        var commands = new ConcurrentQueue<string>();
        _ = Task.Run(() =>
        {
            string? line;
            while ((line = Console.ReadLine()) != null)
                commands.Enqueue(line);
        });
        var sessions = new List<BotSession>();
        var nextRamp = new Dictionary<string, double>();
        int index = 0;
        int nextAccount = 0;
        var availableIndices = new SlotPool();
        double start = Clock.Now, nextStatus = start + 5;
        double? runStart = profile.PrepareOnlineRun ? null : start;
        double prepareDeadline = start + 120 + scenario.Groups.Sum(g => g.Count * (1 + 1 / g.RampPerSecond));
        Task<(string UserId, string Token)>? authTask = null;
        BotSession? authenticating = null;
        bool preparationFailed = false;
        bool authStopped = false;
        int failedBots = 0;
        int exhaustedBots = 0;
        Dictionary<string, int> admissionFailureReasons = [];
        void Add(Group g, int n)
        {
            if (!TryAddSessions(sessions, g, n, max, authenticating, availableIndices, ref index, bots, start))
                throw new InvalidOperationException("Bot limit exceeded");
        }

        foreach (var g in scenario.Groups)
            Add(g, g.Count);
        void Status(bool detail = false)
        {
            var zones = string.Join(",", sessions.Where(b => b.World.Owner != 0).GroupBy(b => b.World.Zone).OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Count()}"));
            var positions = string.Join(";", sessions.Where(b => b.World.Owner != 0).Select(b => $"{b.Group.Name}#{b.World.Owner}:{b.World.Zone}@{b.World.Position.X:F1},{b.World.Position.Y:F1}"));
            var leaders = string.Join(";", sessions.Where(b => b.World.Owner != 0).Select(b => (Bot: b, Leader: b.Behavior is FightBehavior fight ? b.World.Entities.GetValueOrDefault(fight.LeaderId) : b.World.Leader)).Where(pair => pair.Leader != null).Select(pair => $"{pair.Bot.Group.Name}#{pair.Bot.World.Owner}->{pair.Leader!.Id}:{System.Numerics.Vector2.Distance(pair.Bot.World.Position, pair.Leader.Position):F1}"));
            var cycles = string.Join(";", sessions.Where(b => b.Group.Behavior == "churn").Select(b => $"{b.Index}:{b.ChurnCompleted}"));
            Console.WriteLine($"connected={sessions.Count(b => b.Peer?.ConnectionState == LiteNetLib.ConnectionState.Connected)} joined={sessions.Count(b => b.World.Owner != 0)} moved={sessions.Count(b => b.MaxDisplacement > 0.5)} zones=[{zones}] transfers={metrics.Transfers} transferRoutes={JsonSerializer.Serialize(metrics.TransferRoutes)} transferFailures={metrics.TransferFailures} transferMeasured={metrics.TransferMeasured} transferSeconds={metrics.TransferSeconds:F1} attacks={metrics.Attacks} hits={metrics.Hits} kills={metrics.Kills} churnCycles={metrics.ChurnCycles} disconnects={JsonSerializer.Serialize(metrics.Disconnects)} rejections={JsonSerializer.Serialize(metrics.Rejections)} failures={JsonSerializer.Serialize(metrics.Failures)} unknown={metrics.Unknown}");
            if (detail)
                Console.WriteLine($"cycles=[{cycles}] leaders=[{leaders}] positions=[{positions}]");
        }

        void BeginDrain(BotSession b)
        {
            if (b.Peer == null)
                return;
            net.Act(b, default);
            b.Draining = true;
            b.DrainUntil = Clock.Now + 6;
        }

        try
        {
            while (!stopping.IsCancellationRequested && (duration == 0 || !runStart.HasValue || Clock.Now - runStart.Value < duration) && (!gate.Stopped || authTask != null))
            {
                double now = Clock.Now;
                net.Poll();
                if (!runStart.HasValue)
                {
                    int requested = sessions.Count(b => !b.Removed);
                    int joined = sessions.Count(b => !b.Removed && b.Accepted && b.World.Owner != 0);
                    if (joined == requested)
                    {
                        runStart = now;
                        foreach (var bot in sessions)
                            bot.BehaviorStarted = now;
                        Console.WriteLine($"run-started joined={joined} requested={requested}");
                    }
                    else if (now >= prepareDeadline || sessions.Any(b => !b.Removed && b.Attempts > profile.MaxReconnectAttempts))
                    {
                        Console.Error.WriteLine($"PreparationIncomplete joined={joined} requested={requested}");
                        preparationFailed = true;
                        break;
                    }
                }
                while (commands.TryDequeue(out var command))
                {
                    var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0)
                        continue;
                    if (parts[0] == "quit")
                    {
                        stopping.Cancel();
                        break;
                    }

                    if (parts[0] == "status")
                    {
                        Status(true);
                        continue;
                    }

                    var g = parts.Length > 1 ? scenario.Groups.FirstOrDefault(x => x.Name == parts[1]) : null;
                    if (g == null)
                    {
                        Console.WriteLine("Unknown group");
                        continue;
                    }

                    if (parts[0] == "set" && parts.Length >= 3 && Config.Behaviors.Contains(parts[2]))
                    {
                        var parameters = new Dictionary<string, string>();
                        bool valid = true;
                        foreach (var p in parts.Skip(3))
                        {
                            int split = p.IndexOf('=');
                            if (split <= 0 || !parameters.TryAdd(p[..split], p[(split + 1)..]))
                            {
                                valid = false;
                                break;
                            }
                        }

                        try
                        {
                            Config.Validate(new Scenario { Groups = [new Group { Name = g.Name, Behavior = parts[2], Params = parameters, Zone = g.Zone }] });
                        }
                        catch (ArgumentException)
                        {
                            valid = false;
                        }

                        if (!valid)
                        {
                            Console.WriteLine("Invalid parameters");
                            continue;
                        }

                        g.Behavior = parts[2];
                        g.Params = parameters;
                        foreach (var b in sessions.Where(b => b.Group == g && !b.Removed))
                        {
                            b.Behavior = BehaviorFactory.Create(g.Behavior, b.Index, g.Params);
                            b.BehaviorStarted = now;
                        }
                    }
                    else if (parts[0] is "add" or "remove" && parts.Length == 3 && int.TryParse(parts[2], out var n) && n > 0)
                    {
                        if (parts[0] == "add")
                        {
                            if (!TryAddSessions(sessions, g, n, max, authenticating, availableIndices, ref index, bots, start))
                            {
                                Console.WriteLine("Bot limit exceeded");
                                continue;
                            }
                        }
                        else
                            foreach (var b in sessions.Where(x => x.Group == g && !x.Removed).Take(n))
                            {
                                b.Removed = true;
                                BeginDrain(b);
                            }
                    }
                    else
                        Console.WriteLine("Invalid command");
                }

                if (authTask?.IsCompleted == true)
                {
                    try
                    {
                        var identity = await authTask;
                        if (!authenticating!.Removed && !stopping.IsCancellationRequested)
                        {
                            string? failure = CompleteAuthentication(authenticating, identity, () => net.Connect(authenticating, profile.GatewayHost, profile.GatewayPort, key), metrics);
                            if (failure != null)
                            {
                                Console.Error.WriteLine($"Connection failed: {failure}");
                                authenticating.AbortChurnCycle();
                                authenticating.Attempts++;
                                authenticating.RetryAt = now + Math.Min(30, Math.Pow(2, authenticating.Attempts));
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (AuthenticationFailureException error)
                    {
                        Console.Error.WriteLine($"Authentication failed: {error.Message}; consecutive failures={gate.Failures}");
                        if (error.IsLoginUnavailable)
                            loginBackoff.ObserveUnavailable(now, gate.LoginFailures);
                        if (authenticating != null)
                        {
                            authenticating.AbortChurnCycle();
                            authenticating.Attempts++;
                            authenticating.RetryAt = now + Math.Min(30, Math.Pow(2, authenticating.Attempts));
                        }
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"Account preparation failed: {error.GetType().Name}");
                        preparationFailed = true;
                        stopping.Cancel();
                    }

                    authTask = null;
                    authenticating = null;
                }

                foreach (var b in sessions.Where(b => b.Peer != null))
                {
                    string? stage = b.ExpiredStage(now, 20);
                    if (stage != null && b.RecordTimeout(metrics, stage))
                    {
                        if (stage == "OwnerTimeout")
                            net.Admission.ObservePressure(now);
                        b.Peer!.Disconnect();
                    }
                }

                if (authTask == null && !stopping.IsCancellationRequested && !gate.Stopped && net.Admission.CanStart(now))
                {
                    bool loginAllowed = loginBackoff.CanStart(now);
                    var candidate = sessions.FirstOrDefault(b => !b.Removed && b.Peer == null &&
                        b.Attempts <= profile.MaxReconnectAttempts && now >= b.RetryAt &&
                        now >= nextRamp.GetValueOrDefault(b.Group.Name) &&
                        (loginAllowed || (profile.PrepareOnlineRun && CanReuseLogin(b, now))));
                    if (candidate != null)
                    {
                        authenticating = candidate;
                        net.Admission.Started(now);
                        nextRamp[candidate.Group.Name] = now + 1 / candidate.Group.RampPerSecond;
                        if (profile.PrepareOnlineRun && RetryRecovery(candidate, now))
                        {
                            authTask = Task.FromResult((candidate.UserId, candidate.Token));
                        }
                        else
                        {
                            int account = candidate.Index;
                            if (profile.PrepareOnlineRun)
                            {
                                candidate.AccountIndex ??= nextAccount++;
                                account = candidate.AccountIndex.Value;
                            }
                            candidate.Token = "";
                            candidate.LoginTime = now;
                            authTask = auth.Login(account, stopping.Token);
                        }
                    }
                }

                foreach (var b in sessions.Where(b => b.Draining && now >= b.DrainUntil))
                {
                    b.Draining = false;
                    net.Disconnect(b);
                    b.RetryAt = now + 2;
                    b.Attempts = 0;
                }

                foreach (var b in sessions.Where(b => b.Draining && now - b.LastInput >= .1))
                {
                    b.LastInput = now;
                    net.Act(b, default);
                }

                ReapRemoved(sessions, authenticating, availableIndices);

                foreach (var b in sessions.Where(b => !b.Removed && !b.Draining && b.World.Owner != 0 && now - b.LastInput >= .1))
                {
                    b.LastInput = now;
                    if (!runStart.HasValue)
                    {
                        net.Act(b, default);
                        continue;
                    }
                    var intent = b.Behavior.Tick(b.World, now - b.BehaviorStarted);
                    if (intent.TargetZone != 0 && intent.TargetZone != b.World.Zone && b.ExpectedZone == 0)
                    {
                        b.ExpectedZone = intent.TargetZone;
                        b.TransferOrigin = b.World.Zone;
                        b.TransferStarted = now;
                    }

                    if (b.ExpectedZone != 0 && now - b.TransferStarted > 60)
                    {
                        metrics.TransferFailures++;
                        b.ExpectedZone = 0;
                        b.TransferStarted = 0;
                    }

                    if (intent.Churn)
                    {
                        b.ChurnPending = true;
                        BeginDrain(b);
                    }
                    else
                        net.Act(b, intent);
                }

                if (now >= nextStatus)
                {
                    if (!runStart.HasValue)
                        Console.WriteLine($"preparing joined={sessions.Count(b => b.Accepted && b.World.Owner != 0)} requested={sessions.Count} attempted={sessions.Count(b => b.AccountIndex.HasValue)}");
                    Status();
                    nextStatus = now + 5;
                }

                await Task.Delay(20);
            }
        }
        finally
        {
            // 終了コードと結果 JSON は、終了処理を始めるこの時点の状態で決める。以後の切断やキャンセルでは変えない。
            var end = EndState.Capture(gate, sessions, profile.MaxReconnectAttempts, Clock.Now, authTask, authenticating);
            authStopped = end.AuthStopped;
            admissionFailureReasons = end.Reasons;
            failedBots = end.FailedBots;
            exhaustedBots = end.ExhaustedBots;
            stopping.Cancel();
            if (authTask != null)
            {
                try
                {
                    await authTask;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"Pending authentication ended: {error.GetType().Name}");
                }
            }

            foreach (var b in sessions)
                if (b.Peer != null)
                    net.Act(b, default);
            double drain = Clock.Now + 6;
            double drainDeadline = Clock.Now + 20;
            while (Clock.Now < drainDeadline && (Clock.Now < drain || sessions.Any(b => b.Peer != null && Clock.Now - b.LastBindingAt < 6)))
            {
                net.Poll();
                foreach (var b in sessions.Where(b => b.Peer != null))
                    net.Act(b, default);
                await Task.Delay(100);
            }
            if (sessions.Any(b => b.Peer != null && Clock.Now - b.LastBindingAt < 6))
                Metrics.Count(metrics.Failures, "DrainStabilityTimeout");

            foreach (var b in sessions)
                net.Disconnect(b);
            drain = Clock.Now + 1;
            while (Clock.Now < drain)
            {
                net.Poll();
                await Task.Delay(20);
            }

            Status();
            if (output != null)
            {
                Directory.CreateDirectory(output);
                File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { metrics.Transfers, metrics.TransferRoutes, metrics.TransferFailures, metrics.TransferMeasured, MeanTravelSeconds = metrics.TransferMeasured > 0 ? metrics.TransferSeconds / metrics.TransferMeasured : (double?)null, metrics.Attacks, metrics.Hits, metrics.Kills, metrics.ChurnCycles, metrics.Unknown, metrics.OldFrames, metrics.Disconnects, metrics.Rejections, metrics.Failures, AuthStopped = authStopped, FailedBots = failedBots, AdmissionFailureReasons = admissionFailureReasons, ExhaustedBots = exhaustedBots }, Config.Json));
            }
        }

        return authStopped || preparationFailed || failedBots > 0 || exhaustedBots > 0 ? 1 : 0;
    }

    // A second login changes the auth session and can invalidate a pending handoff.
    static bool ShouldDeferAccount(BotSession bot) =>
        bot.RecoveryPending && bot.RecoveryRejections >= 2 && !bot.WasAccepted && !bot.EverJoined;

    internal static bool CanReuseLogin(BotSession bot, double now) =>
        bot.Token.Length != 0 && now - bot.LoginTime < 60 &&
        (bot.RecoveryPending ? !ShouldDeferAccount(bot) : !bot.WasAccepted);

    internal static bool RetryRecovery(BotSession bot, double now)
    {
        if (ShouldDeferAccount(bot))
        {
            // Preserve the saved account and its progress. Never swap a playing character.
            bot.RecoveryPending = false;
            bot.Token = "";
            bot.UserId = "";
            bot.AccountIndex = null;
            bot.RecoveryRejections = 0;
            Console.WriteLine($"recovery-wait slot={bot.Index}");
            return false;
        }
        return CanReuseLogin(bot, now);
    }

    internal static string? TryConnect(Action connect, Metrics metrics)
    {
        try
        {
            connect();
            return null;
        }
        catch (Exception error)
        {
            Metrics.Count(metrics.Failures, "ConnectFailure");
            return error.GetType().Name;
        }
    }

    internal static string? CompleteAuthentication(BotSession session, (string UserId, string Token) identity, Action connect, Metrics metrics)
    {
        session.UserId = identity.UserId;
        session.Token = identity.Token;
        return TryConnect(connect, metrics);
    }

    internal static void ReapRemoved(List<BotSession> sessions, BotSession? authenticating, SlotPool slots)
    {
        foreach (var session in sessions.Where(b => b.Removed && b.Peer == null && !b.Draining && !ReferenceEquals(b, authenticating)).ToArray())
        {
            sessions.Remove(session);
            slots.Release(session.Index);
        }
    }

    // ループが結果を処理する前に終了条件が成立した場合に、すでに失敗している認証を終了時の判定へ反映する。
    // まだ実行中で、終了処理がキャンセルする認証は失敗ではないので触らない。
    internal static bool ReflectFailedAuthentication(Task? authTask, BotSession? authenticating)
    {
        if (authTask is not { IsFaulted: true } || authenticating == null)
            return false;
        authenticating.AbortChurnCycle();
        authenticating.Attempts++;
        return true;
    }

    internal sealed record EndState(bool AuthStopped, Dictionary<string, int> Reasons, int FailedBots, int ExhaustedBots)
    {
        // すでに失敗している認証を反映してから、認証停止と未入場の BOT をまとめて固定する。
        internal static EndState Capture(AuthGate gate, IEnumerable<BotSession> sessions, int maxAttempts, double now, Task? authTask, BotSession? authenticating)
        {
            ReflectFailedAuthentication(authTask, authenticating);
            var reasons = AdmissionFailures(sessions, maxAttempts, now);
            return new EndState(gate.Stopped, reasons, reasons.Values.Sum(), reasons.GetValueOrDefault("ReconnectLimit"));
        }
    }

    internal static Dictionary<string, int> AdmissionFailures(IEnumerable<BotSession> sessions, int maxAttempts, double now)
    {
        var reasons = new Dictionary<string, int>();
        foreach (var session in sessions)
        {
            string? reason = AdmissionFailure(session, maxAttempts, now, session.Peer != null);
            if (reason != null)
                Metrics.Count(reasons, reason);
        }
        return reasons;
    }

    internal static string? AdmissionFailure(BotSession session, int maxAttempts, double now, bool connected)
    {
        if (session.Removed || (connected && session.Accepted && session.World.Owner != 0))
            return null;
        // 予定された churn の周回中（切断の準備から再入場して owner を得るまで）は失敗に数えない。
        // 途中で認証・接続・期限のどれかに失敗すると AbortChurnCycle で ChurnPending が外れ、下の通常判定に入る。
        if (session.ChurnPending && session.Attempts <= maxAttempts)
            return null;
        if (connected && session.Accepted && session.TransitionOwnerPending && !session.TimeoutCounted && now - session.OwnerLostAt <= 20)
            return null;
        return session.Attempts > maxAttempts ? "ReconnectLimit" :
            !connected ? "Disconnected" :
            !session.Accepted ? "AwaitingAccepted" :
            session.Binding.Nonce.Length == 0 ? "AwaitingBinding" : "AwaitingOwner";
    }

    internal static bool TryAddSessions(List<BotSession> sessions, Group group, int count, int max, BotSession? authenticating, SlotPool slots, ref int next, HashSet<int> bots, double start)
    {
        ReapRemoved(sessions, authenticating, slots);
        if (count == 0)
            return true;
        if (!Config.CanAdd(sessions.Count, count, max))
            return false;
        for (int i = 0; i < count; i++)
        {
            int slot = slots.Take(ref next, max);
            sessions.Add(new BotSession(bots) { Group = group, Index = slot, InitialZone = group.Zone, Behavior = BehaviorFactory.Create(group.Behavior, slot, group.Params), RetryAt = start });
        }
        return true;
    }
}

internal sealed class SlotPool
{
    private readonly SortedSet<int> _available = [];
    public int Take(ref int next, int max = int.MaxValue)
    {
        if (_available.Count == 0)
        {
            if (next >= max)
                throw new InvalidOperationException("No account slot available");
            return next++;
        }
        int slot = _available.Min;
        _available.Remove(slot);
        return slot;
    }
    public void Release(int slot) => _available.Add(slot);
}
