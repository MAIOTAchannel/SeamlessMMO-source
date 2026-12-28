#nullable enable
using System.Numerics;
using System.Reflection;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Movement;
using NetworkPackets.Combat;
using NetworkPackets.Zone;
using Seamless.Networking;

namespace Seamless.BotClient;
internal sealed class Metrics
{
    public long Transfers, Attacks, Hits, Kills, Unknown, OldFrames, ChurnCycles, TransferFailures, TransferMeasured;
    public double TransferSeconds;
    public readonly Dictionary<string, int> TransferRoutes = [];
    public readonly Dictionary<string, int> Disconnects = [], Rejections = [], Failures = [];
    public static void Count(Dictionary<string, int> map, string key) => map[key] = map.GetValueOrDefault(key) + 1;
}

internal sealed class BindingState
{
    public string Nonce = "", Boot = "";
    public int Zone;
    public ZoneCoordinateFrame Frame;
    public bool Apply(ZoneTransferredPacket p)
    {
        if (string.IsNullOrWhiteSpace(p.BindingNonce) || string.IsNullOrWhiteSpace(p.BootLifecycleId) || !ZoneCoordinateFrame.TryCreate(p.CoordinateProtocolVersion, p.OriginX, p.OriginY, p.OriginZ, out var frame))
            return false;
        if (Nonce == p.BindingNonce)
            return Zone == p.ZoneId && Boot == p.BootLifecycleId && Frame.Equals(frame);
        Nonce = p.BindingNonce;
        Boot = p.BootLifecycleId;
        Zone = p.ZoneId;
        Frame = frame;
        return true;
    }

    public bool Accept(string nonce) => Nonce.Length > 0 && Nonce == nonce;
}

internal sealed class BotSession
{
    public readonly WorldView World;
    public readonly BindingState Binding = new();
    public AdmissionSnapshot Admission = new();
    public readonly ClientProgressCommandState Progress = new();
    public required Group Group;
    public required int Index;
    public required IBotBehavior Behavior;
    public NetPeer? Peer;
    public NetManager? Manager;
    public bool Accepted, BatchOpen, Snapshot, TimeoutCounted;
    public bool EverJoined;
    public bool RecoveryPending;
    public bool WasAccepted;
    public int? AccountIndex;
    public int RecoveryRejections;
    public double LoginTime;
    public double AcceptedAt;
    public string? DisconnectCause;
    public long BatchId, BatchRevision;
    public bool Planned;
    public int Attempts;
    public double RetryAt, Started, BehaviorStarted, LastInput;
    public string UserId = "", Token = "";
    public int InitialZone;
    public bool Removed;
    public double TransferStarted, DrainUntil;
    public double LastBindingAt;
    public double OwnerLostAt;
    public bool TransitionOwnerPending;
    public bool Draining, ChurnPending;
    public int ChurnCompleted;
    public int ExpectedZone, TransferOrigin;
    public Vector2 FirstPosition;
    public bool HasFirstPosition;
    public float MaxDisplacement;
    public int OwnerUpdates;
    public BotSession(HashSet<int> bots) => World = new(bots);

    // 予定された churn の 1 周は「正常切断を始めた時点」から「再入場して owner を得た時点」まで。
    // 途中で認証・接続・期限のどれかに失敗したら周回を打ち切り、通常の失敗として扱う。
    public void CompleteChurnCycle(Metrics metrics)
    {
        if (!ChurnPending)
            return;
        metrics.ChurnCycles++;
        ChurnCompleted++;
        ChurnPending = false;
    }

    public void AbortChurnCycle() => ChurnPending = false;

    public bool RecordTimeout(Metrics metrics, string reason = "HandshakeTimeout")
    {
        if (TimeoutCounted)
            return false;
        TimeoutCounted = true;
        AbortChurnCycle();
        DisconnectCause = reason;
        if (reason == "OwnerTimeout")
            RecoveryPending = true;
        Metrics.Count(metrics.Failures, reason);
        return true;
    }

    public string? ExpiredStage(double now, double timeout) => TimeoutStage(now, timeout, Peer != null);

    internal string? TimeoutStage(double now, double timeout, bool connected)
    {
        if (TimeoutCounted || !connected || Draining)
            return null;
        if (!Accepted)
            return now - Started > timeout ? "AcceptedTimeout" : null;
        if (Binding.Nonce.Length == 0)
            return now - AcceptedAt > timeout ? "BindingTimeout" : null;
        return World.Owner == 0 && now - OwnerLostAt > timeout ? "OwnerTimeout" : null;
    }

    public void LoseOwner(double now, bool transition)
    {
        World.Owner = 0;
        OwnerLostAt = now;
        TransitionOwnerPending = transition;
    }

    internal double ReconnectDelay(string reason)
    {
        double backoff = Math.Pow(2, Math.Min(Attempts, 5));
        if (AdmissionPacer.IsPressure(reason))
            return Math.Clamp(backoff * 2, 5, 30);
        return RecoveryPending && !WasAccepted ? 2 : Math.Min(30, backoff);
    }
}

internal sealed class AdmissionPacer
{
    double nextAdmission;
    double paceUntil;

    public bool CanStart(double now) => now >= nextAdmission;

    public void ObservePressure(double now)
    {
        // Let the gateway finish cleanup, then spread out the next wave of admissions.
        nextAdmission = Math.Max(nextAdmission, now + 5);
        paceUntil = Math.Max(paceUntil, now + 30);
    }

    public void Started(double now)
    {
        if (now < paceUntil)
            nextAdmission = now + 1;
    }

    public static bool IsPressure(string? reason) => reason is
        "OwnerTimeout" or "ZoneReadyTimeout" or "ProgressUnavailable" or "Busy" or "Unavailable" or
        "AdmissionUnavailable" or "PresenceUnavailable" or "ZoneUnavailable" or "ZoneRestarting";
}

internal sealed class NetworkHub : IDisposable
{
    public AdmissionPacer Admission { get; } = new();
    readonly EventBasedNetListener listener = new();
    readonly BotPacketProcessor processor = new();
    readonly Dictionary<NetPeer, BotSession> peers = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<NetManager> managers = [];
    readonly HashSet<NetManager> closedManagers = [];
    readonly Dictionary<int, double> retiredBotIds = [];
    double lastPoll = Clock.Now;
    readonly HashSet<int> bots;
    readonly Metrics metrics;
    BotSession? current;
    bool framed;
    public NetworkHub(HashSet<int> bots, Metrics metrics)
    {
        this.bots = bots;
        this.metrics = metrics;
        var method = GetType().GetMethod(nameof(Register), BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var type in typeof(SessionAcceptedPacket).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && t.Name.EndsWith("Packet") && t.GetConstructor(Type.EmptyTypes) != null))
        {
            try
            {
                method.MakeGenericMethod(type).Invoke(this, null);
            }
            catch (TargetInvocationException ex)
            {
                Console.Error.WriteLine($"Packet registration failed: {type.FullName} ({ex.InnerException?.GetType().Name})");
            }
        }

        listener.PeerConnectedEvent += peer =>
        {
            if (peers.TryGetValue(peer, out var b))
                Send(b, new SessionHello2Packet { ProtocolVersion = 2, AuthToken = b.Token, UserId = b.UserId, InitialZoneId = b.InitialZone, InitialZoneName = Zones.Name(b.InitialZone) }, 1, DeliveryMethod.ReliableOrdered);
        };
        listener.PeerDisconnectedEvent += (peer, info) =>
        {
            if (!peers.Remove(peer, out var b))
                return;
            if (b.Manager != null)
            {
                closedManagers.Add(b.Manager);
                b.Manager = null;
            }
            b.Peer = null;
            b.Accepted = false;
            b.TransitionOwnerPending = false;
            RetireBotId(b.World.Owner);
            b.World.Owner = 0;
            b.World.Entities.Clear();
            b.Binding.Nonce = "";
            if (b.ExpectedZone != 0 && !b.Planned)
            {
                metrics.TransferFailures++;
            }
            b.ExpectedZone = 0;
            b.TransferStarted = 0;
            if (!b.Planned)
            {
                b.AbortChurnCycle();
                string cause = b.DisconnectCause ?? info.Reason.ToString();
                Metrics.Count(metrics.Disconnects, cause);
                b.Attempts++;
                b.RetryAt = Clock.Now + b.ReconnectDelay(cause);
            }
        };
        listener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            if (!peers.TryGetValue(peer, out var b))
                return;
            current = b;
            try
            {
                processor.ReadAllPackets(reader);
            }
            catch (UnknownPacketException ex)
            {
                metrics.Unknown++;
                processor.ReportUnknown(ex);
            }
            catch (ParseException)
            {
                Metrics.Count(metrics.Failures, "MalformedPacket");
            }
            finally
            {
                current = null;
                framed = false;
            }
        };
    }

    void Register<T>()
        where T : class, new() => processor.Register<T>(p => Handle(p));
    public void Connect(BotSession b, string host, int port, string key)
    {
        b.Planned = false;
        b.DisconnectCause = null;
        b.Admission = new AdmissionSnapshot();
        b.Accepted = b.BatchOpen = b.Snapshot = b.TimeoutCounted = false;
        b.Binding.Nonce = "";
        if (b.Manager != null)
        {
            managers.Remove(b.Manager);
            b.Manager.Stop();
        }

        b.Manager = new NetManager(listener)
        {
            ChannelsCount = 3,
            AutoRecycle = true
        };
        try
        {
            if (!b.Manager.StartInManualMode(0))
                throw new InvalidOperationException("UDP start failed");
            managers.Add(b.Manager);
            b.Peer = b.Manager.Connect(host, port, key) ?? throw new InvalidOperationException("UDP connect failed");
            peers.Add(b.Peer, b);
            b.Started = Clock.Now;
            b.BehaviorStarted = b.Started;
        }
        catch
        {
            if (b.Peer != null)
                peers.Remove(b.Peer);
            managers.Remove(b.Manager);
            b.Manager.Stop();
            b.Manager = null;
            b.Peer = null;
            throw;
        }
    }

    public void Poll()
    {
        double now = Clock.Now;
        float elapsed = (float)Math.Clamp((now - lastPoll) * 1000, 0, 1000);
        lastPoll = now;
        foreach (var manager in managers.ToArray())
        {
            manager.PollEvents();
            manager.ManualUpdate(elapsed);
        }
        foreach (var manager in closedManagers)
        {
            managers.Remove(manager);
            manager.Stop();
        }
        closedManagers.Clear();
        foreach (int id in retiredBotIds.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
        {
            retiredBotIds.Remove(id);
            if (!peers.Values.Any(session => session.World.Owner == id))
                bots.Remove(id);
        }
    }

    internal void RetireBotId(int id)
    {
        if (id == 0)
            return;
        bots.Add(id);
        retiredBotIds[id] = Clock.Now + 10;
    }

    void Handle(object p)
    {
        var b = current!;
        var w = b.World;
        if (!framed && !b.Accepted && !b.Admission.Observe(p))
        {
            b.DisconnectCause = "InvalidSnapshot";
            Metrics.Count(metrics.Failures, "InvalidSnapshot");
            b.Peer?.Disconnect();
            return;
        }
        switch (p)
        {
            case ProgressStateBatchBeginPacket x when !framed && !b.Accepted:
                if (!b.Admission.Begin(x))
                {
                    b.DisconnectCause = "InvalidSnapshot";
                    Metrics.Count(metrics.Failures, "InvalidSnapshot");
                    b.Peer?.Disconnect();
                    break;
                }
                b.BatchOpen = true;
                b.BatchId = x.BatchSequence;
                b.BatchRevision = x.ProgressRevision;
                break;
            case ProgressStateBatchEndPacket x when !framed && !b.Accepted:
                b.Snapshot = b.BatchOpen && b.Admission.End(x);
                b.BatchOpen = false;
                if (!b.Snapshot)
                {
                    b.DisconnectCause = "InvalidSnapshot";
                    Metrics.Count(metrics.Failures, "InvalidSnapshot");
                    b.Peer?.Disconnect();
                }
                break;
            case SessionAcceptedPacket x when !framed:
                b.Accepted = b.Snapshot && b.Admission.Accept(b.UserId, x, b.Progress);
                if (!b.Accepted)
                {
                    b.DisconnectCause = "InvalidSnapshot";
                    Metrics.Count(metrics.Failures, "InvalidSnapshot");
                    b.Peer?.Disconnect();
                }
                else
                {
                    b.RecoveryPending = false;
                    b.WasAccepted = true;
                    b.AcceptedAt = Clock.Now;
                }

                break;
            case SessionRejectedPacket x when !framed:
                string rejection = RejectionCategory(x.Reason);
                Metrics.Count(metrics.Rejections, rejection);
                ApplyRejection(b, rejection);
                if (!b.Planned && AdmissionPacer.IsPressure(rejection))
                    Admission.ObservePressure(Clock.Now);
                b.Peer?.Disconnect();
                break;
            case ZoneTransferredPacket x when !framed:
                string previous = b.Binding.Nonce;
                int oldZone = b.Binding.Zone;
                if (!b.Binding.Apply(x))
                {
                    b.DisconnectCause = "InvalidBinding";
                    Metrics.Count(metrics.Failures, "InvalidBinding");
                    b.Peer?.Disconnect();
                    break;
                }

                if (previous != x.BindingNonce)
                {
                    b.LastBindingAt = Clock.Now;
                    if (b.Draining)
                        b.DrainUntil = Math.Max(b.DrainUntil, b.LastBindingAt + 6);
                    if (previous.Length > 0 && oldZone != x.ZoneId)
                    {
                        metrics.Transfers++;
                        Metrics.Count(metrics.TransferRoutes, $"{oldZone}->{x.ZoneId}");
                        if (b.ExpectedZone == x.ZoneId && b.TransferStarted > 0)
                        {
                            metrics.TransferSeconds += Clock.Now - b.TransferStarted;
                            metrics.TransferMeasured++;
                            b.ExpectedZone = 0;
                            b.TransferStarted = 0;
                        }
                    }

                    RetireBotId(w.Owner);
                    b.LoseOwner(b.LastBindingAt, previous.Length > 0);
                    w.Entities.Clear();
                    w.Zone = x.ZoneId;
                }

                Send(b, new ZoneBindingAcknowledgedPacket { ZoneId = x.ZoneId, BootLifecycleId = x.BootLifecycleId, BindingNonce = x.BindingNonce }, 1, DeliveryMethod.ReliableOrdered);
                break;
            case ZoneFramePayloadPacket x when !framed:
                if (!b.Binding.Accept(x.BindingNonce))
                {
                    metrics.OldFrames++;
                    break;
                }

                if (x.Payload.Length == 0 || x.Payload.Length > 1024 * 1024)
                {
                    metrics.Unknown++;
                    break;
                }

                framed = true;
                try
                {
                    processor.ReadAllPackets(new NetDataReader(x.Payload));
                }
                catch (UnknownPacketException ex)
                {
                    metrics.Unknown++;
                    processor.ReportUnknown(ex);
                }
                catch (ParseException)
                {
                    Metrics.Count(metrics.Failures, "MalformedFrame");
                }
                finally
                {
                    framed = false;
                }

                break;
            case SpawnEntityPacket x when framed:
                var e = new Entity
                {
                    Id = x.EntityId,
                    Type = x.EntityType,
                    Position = Pos(b, x.X, x.Z)
                };
                w.Entities[e.Id] = e;
                if (x.IsOwner)
                {
                    RetireBotId(w.Owner);
                    w.Owner = x.EntityId;
                    b.TransitionOwnerPending = false;
                    b.EverJoined = true;
                    b.RecoveryRejections = 0;
                    b.Attempts = 0;
                    b.CompleteChurnCycle(metrics);
                    bots.Add(w.Owner);
                    retiredBotIds.Remove(w.Owner);
                    w.Position = e.Position;
                    if (!b.HasFirstPosition)
                    {
                        b.FirstPosition = w.Position;
                        b.HasFirstPosition = true;
                    }

                    Send(b, new PlayerInterestSettingsPacket { EntityId = w.Owner, VisibilityDistance = 80, MaxOtherPlayers = 50 }, 0, DeliveryMethod.ReliableOrdered);
                }

                break;
            case DespawnEntityPacket x when framed:
                w.Entities.Remove(x.EntityId);
                if (w.Owner == x.EntityId)
                {
                    RetireBotId(w.Owner);
                    b.LoseOwner(Clock.Now, false);
                }

                break;
            case MoveUpdatePacket x when framed:
                if (w.Entities.TryGetValue(x.EntityId, out var moved))
                {
                    moved.Position = Pos(b, x.PositionX, x.PositionZ);
                    if (x.EntityId == w.Owner)
                    {
                        w.Position = moved.Position;
                        b.OwnerUpdates++;
                        b.MaxDisplacement = Math.Max(b.MaxDisplacement, Vector2.Distance(w.Position, b.FirstPosition));
                    }
                }

                break;
            case EntityHealthPacket x when framed:
                if (w.Entities.TryGetValue(x.EntityId, out var hp))
                {
                    hp.Hp = x.CurrentHealth;
                    hp.MaxHp = x.MaxHealth;
                    hp.Dead = x.CurrentHealth <= 0;
                }

                break;
            case EntityDamagedPacket x when framed:
                if (x.AttackerEntityId == w.Owner)
                    metrics.Hits++;
                if (w.Entities.TryGetValue(x.EntityId, out var hurt))
                {
                    hurt.Hp = x.RemainingHealth;
                    hurt.Dead = x.RemainingHealth <= 0;
                }

                break;
            case EntityDiedPacket x when framed:
                if (w.Entities.TryGetValue(x.EntityId, out var dead))
                    dead.Dead = true;
                if (x.KillerEntityId == w.Owner)
                    metrics.Kills++;
                break;
            case CombatActionAcceptedPacket x when framed:
                if (x.EntityId == w.Owner && x.ActionKind == 0)
                    metrics.Attacks++;
                break;
        }
    }

    static Vector2 Pos(BotSession b, float x, float z) => new((float)(b.Binding.Frame.OriginX + x), (float)(b.Binding.Frame.OriginZ + z));
    internal static void ApplyRejection(BotSession bot, string rejection)
    {
        bot.DisconnectCause = rejection;
        bot.RecoveryPending = rejection is "RecoveryRequired" or "SessionRetiring" or "ZoneReadyTimeout";
        if (rejection is "RecoveryRequired" or "SessionRetiring")
            bot.RecoveryRejections++;
        if (!bot.RecoveryPending)
            bot.Token = "";
    }

    internal static string RejectionCategory(string? reason) => reason switch
    {
        "ProgressUnavailable" or "RecoveryRequired" or "SessionRetiring" or "ZoneReadyTimeout" or
        "Busy" or "Unavailable" or "Canceled" or "ConsumerSuperseded" or "SessionExpired" or
        "RemoteGuildUnavailable" => reason,
        "ProtocolMismatch" or "ProtocolMismatch: trade proof mode is not enabled." => "ProtocolMismatch",
        "Invalid remote authentication." => "InvalidRemoteAuthentication",
        "Remote admission is unavailable." => "AdmissionUnavailable",
        "Session presence could not be established." => "PresenceUnavailable",
        "Failed to connect to zone." or "No available zone." or "Zone connection failed." => "ZoneUnavailable",
        "Zone is restarting." => "ZoneRestarting",
        "Zone recovery cannot determine the previous zone. Please reconnect." => "ZoneRecoveryUnknown",
        "Zone recovery timed out. Please reconnect." => "ZoneRecoveryTimeout",
        "Adventure permit refresh requires reconnect." or "Adventure permit recovery requires reconnect." => "AdventurePermitReconnect",
        "Adventure permit refresh response could not be delivered." => "AdventurePermitUnavailable",
        _ => "Other"
    };
    public void Act(BotSession b, BotIntent intent)
    {
        int id = b.World.Owner;
        if (!b.Accepted || id == 0 || b.Peer == null)
            return;
        Send(b, new MoveInputPacket { EntityId = id, InputX = intent.Movement.X, InputY = intent.Movement.Y, IsSprinting = intent.Sprint }, 0, DeliveryMethod.Unreliable);
        if (intent.Attack != Vector2.Zero)
            Send(b, new AttackRequestPacket { EntityId = id, DirX = intent.Attack.X, DirZ = intent.Attack.Y }, 0, DeliveryMethod.ReliableOrdered);
        if (intent.Dodge && intent.Movement != Vector2.Zero)
            Send(b, new DodgeRequestPacket { EntityId = id, DirX = intent.Movement.X, DirZ = intent.Movement.Y }, 0, DeliveryMethod.ReliableOrdered);
    }

    public void Disconnect(BotSession b)
    {
        b.Planned = true;
        Act(b, default);
        b.Peer?.Disconnect();
    }

    void Send<T>(BotSession b, T value, byte channel, DeliveryMethod method)
        where T : class, new()
    {
        if (b.Peer == null)
            return;
        var writer = new NetDataWriter();
        processor.Write(writer, value);
        b.Peer.Send(writer, channel, method);
    }

    public void Dispose()
    {
        foreach (var manager in managers)
            manager.Stop();
    }
}

internal static class Clock
{
    public static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
}
