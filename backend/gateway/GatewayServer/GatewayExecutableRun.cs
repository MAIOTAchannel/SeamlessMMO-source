using System.Net.Http;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using GatewayServer.ZoneManager.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;

namespace GatewayServer;

/// <summary>
/// Explicit startup inputs shared by the executable and the integration host.  The executable supplies the
/// compiled protocol capability; tests may use protocol 2, an HTTP handler, and bounded coordinator settings.
/// A composition or a prebuilt lifecycle is deliberately not an input: both paths construct Redis composition
/// and the remote runtime through the production factories used by the executable.
/// </summary>
internal sealed record GatewayStartupOptions(
    GatewaySecurityOptions Security,
    GatewayIdentity Identity,
    RedisRealtimeOptions RealtimeOptions,
    DateTime BootUtc,
    Uri ZoneManagerAddress,
    GatewayProgressStartupPath StartupPath,
    int ClientPort,
    int ZonePort,
    int ClientProtocol,
    HttpMessageHandler? ProgressHttpMessageHandler = null,
    RemoteProgressCoordinatorOptions? CoordinatorOptions = null,
    int BridgeMaximumTrackedUsers = 32768,
    IZoneManagerGatewayClient? ZoneManagerClient = null,
    Func<object, bool>? RemoteGuildFrameShouldFailForTesting = null,
    // Test-only negative gate: it may reject an already-authorized source-retire confirmation, but it can
    // never turn a failed production send into success.  The host clears it on every lifecycle reset.
    Func<ZoneSourceRetireConfirm2Packet, bool>? RejectSourceRetireConfirmEnqueueForTesting = null,
    Func<IGuildInviteStore, IGuildInviteStore>? GuildInviteStoreWrapperForTesting = null,
    int ZoneOutboxMaximumActivePlacements = 0,
    int GatewayMaximumRegisteredZones = 0,
    // 位置引数で作っている既存の呼び出しを壊さないよう、末尾に置く。
    NormalProgressClientTimeouts? ProgressClientTimeouts = null)
{
    internal void Validate()
    {
        if (ClientPort is < 0 or > 65535 || ZonePort is < 0 or > 65535 || BridgeMaximumTrackedUsers is < 1 or > 32768 || ZoneOutboxMaximumActivePlacements < 0 || GatewayMaximumRegisteredZones < 0)
            throw new ArgumentOutOfRangeException(nameof(ClientPort));
    }

    internal void ValidateEventCapacity(GatewayProgressStartupPath selected)
    {
        if (selected != GatewayProgressStartupPath.Remote)
        {
            if (ZoneOutboxMaximumActivePlacements != 0 || GatewayMaximumRegisteredZones != 0)
                throw new InvalidOperationException("non-remote progress requires zero event channel capacity.");
            return;
        }
        if (ZoneOutboxMaximumActivePlacements <= 0 || GatewayMaximumRegisteredZones <= 0)
            throw new InvalidOperationException("remote progress requires positive ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS and GATEWAY_MAX_REGISTERED_ZONES.");
        _ = new Seamless.Networking.BoundedEventChannelCapacity(ZoneOutboxMaximumActivePlacements, GatewayMaximumRegisteredZones);
    }
}

/// <summary>Owns the sockets and remote runtime started by <see cref="GateWayServer.StartGatewayCore"/>.</summary>
internal sealed class GatewayRunHandle : IDisposable
{
    private Action? _stop;
    private readonly Action _tick;
    private readonly Func<string, GatewaySession?> _lookup;
    private readonly Func<string?> _lastAdmissionOutcome;
    private readonly Func<int> _pendingZoneAdmissionCommitCount;
    private readonly Func<int> _pendingZoneEventCompletionPermitCount;
    private readonly Func<string, bool> _isCurrentZoneManagerRegistered;
    private readonly Action<int> _setClientNetworkUpdateTimeForTesting;

    internal GatewayRunHandle(int clientPort, int zonePort, int catalogVersion, string catalogFingerprint, Action tick, Func<string, GatewaySession?> lookup, Func<string?> lastAdmissionOutcome, Func<int> pendingZoneAdmissionCommitCount, Func<int> pendingZoneEventCompletionPermitCount, Func<string, bool> isCurrentZoneManagerRegistered, Action<int> setClientNetworkUpdateTimeForTesting, Action stop)
    {
        ClientPort = clientPort;
        ZonePort = zonePort;
        CatalogVersion = catalogVersion;
        CatalogFingerprint = catalogFingerprint;
        _tick = tick;
        _lookup = lookup;
        _lastAdmissionOutcome = lastAdmissionOutcome;
        _pendingZoneAdmissionCommitCount = pendingZoneAdmissionCommitCount;
        _pendingZoneEventCompletionPermitCount = pendingZoneEventCompletionPermitCount;
        _isCurrentZoneManagerRegistered = isCurrentZoneManagerRegistered;
        _setClientNetworkUpdateTimeForTesting = setClientNetworkUpdateTimeForTesting;
        _stop = stop;
    }

    internal int ClientPort { get; }
    internal int ZonePort { get; }
    internal int CatalogVersion { get; }
    internal string CatalogFingerprint { get; }
    internal void Tick() => _tick();
    internal void SetClientNetworkUpdateTimeForTesting(int milliseconds)
    {
        if (milliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        _setClientNetworkUpdateTimeForTesting(milliseconds);
    }
    internal string? LastRemoteAdmissionOutcome => _lastAdmissionOutcome();
    internal int PendingZoneAdmissionCommitCount => _pendingZoneAdmissionCommitCount();
    internal int PendingZoneEventCompletionPermitCount => _pendingZoneEventCompletionPermitCount();
    internal bool IsCurrentZoneManagerRegistered(string managerId) => _isCurrentZoneManagerRegistered(managerId);
    internal bool TryGetSession(string authSessionId, out GatewaySession? session)
    {
        session = _lookup(authSessionId);
        return session is not null;
    }
    public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke();
}

internal partial class GateWayServer
{
    private static GatewayRunHandle? _gatewayRun;
    private static string? _lastRemoteAdmissionOutcome;
    private static long _activeHostGeneration;
    private static long _nextHostGeneration;
    private static long _nextZoneConnectionAttempt;
    private static GatewayZoneEventRuntime? _zoneEventRuntime;
    private static ProgressEventClient? _zoneEventProgressClient;
    private static ZoneOutboxLeaseValidationClient? _zoneEventLeaseClient;
    private static LifecycleRecoveryProgressClient? _lifecycleRecoveryClient;
    private static ZoneEventTransportBridge? _zoneEventBridge;
    private static Seamless.Networking.BoundedEventChannelPolicy? _zoneEventNetworkPolicy;

    /// <summary>
    /// The one executable startup route: catalog load, selected progress runtime, handlers, UDP listen, then an
    /// actual main-loop tick. Listener event subscriptions are installed before either UDP socket starts listening.
    /// </summary>
    internal static GatewayRunHandle StartGatewayCore(GatewayStartupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        long generation = Interlocked.Increment(ref _nextHostGeneration);
        if (Interlocked.CompareExchange(ref _activeHostGeneration, generation, 0) != 0)
            throw new InvalidOperationException("Only one Gateway host may run at a time.");
        try
        {
        ResetHostTransientState();
        _remoteGuildFrameShouldFailForTesting = options.RemoteGuildFrameShouldFailForTesting;
        _rejectSourceRetireConfirmEnqueueForTesting = options.RejectSourceRetireConfirmEnqueueForTesting;
        _security = options.Security ?? throw new ArgumentNullException(nameof(options.Security));
        _lastRemoteAdmissionOutcome = null;
        GatewayProgressStartupPath selected = RemoteProgressProtocolCapability.SelectStartupPath(options.Security.ProgressMode, options.ClientProtocol);
        if (selected != options.StartupPath || selected == GatewayProgressStartupPath.Reject)
            throw new InvalidOperationException("Gateway startup path does not match the selected protocol capability.");
        options.ValidateEventCapacity(selected);

        _composition = GatewayComposition.Create(options.Identity ?? throw new ArgumentNullException(nameof(options.Identity)), options.BootUtc,
            options.RealtimeOptions ?? throw new ArgumentNullException(nameof(options.RealtimeOptions)), options.GuildInviteStoreWrapperForTesting);
        _zoneManagerClient = options.ZoneManagerClient ?? CreateZoneManagerClient(options.ZoneManagerAddress);
        var clientListener = new EventBasedNetListener();
        var zoneListener = new EventBasedNetListener();
        _clientNet = CreateNetManager(clientListener);
        _clientNet.AllowPeerAddressChange = true;
        if (selected == GatewayProgressStartupPath.Remote)
        {
            _zoneEventNetworkPolicy = new Seamless.Networking.BoundedEventChannelPolicy(
                new Seamless.Networking.BoundedEventChannelCapacity(options.ZoneOutboxMaximumActivePlacements, options.GatewayMaximumRegisteredZones),
                Seamless.Networking.BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>());
            _zoneNet = GatewayNetManagerFactory.CreateZoneEvent(zoneListener, _zoneEventNetworkPolicy);
        }
        else
        {
            _zoneEventNetworkPolicy = null;
            _zoneNet = CreateNetManager(zoneListener);
        }
        WireNetworkListeners(clientListener, zoneListener);

        LoadQuestCatalog();
        LoadItemCatalog();
        LoadSkillCatalog();
        if (!GatewayRunCore.Start(
                selected,
                initializeRemote: () =>
                {
                    if (!RemoteGatewayStartup.TryCreateLifecycle(_security.ProgressMode, options.ClientProtocol, () =>
                        {
                            _remoteProgressRuntime = RemoteProgressRuntime.Create(_security, _composition,
                                options.ProgressHttpMessageHandler, options.CoordinatorOptions, options.BridgeMaximumTrackedUsers,
                                options.ZoneOutboxMaximumActivePlacements, options.GatewayMaximumRegisteredZones, new GatewayGatherPermitHostControlSink(),
                                options.ProgressClientTimeouts);
                            _remoteCommands = _remoteProgressRuntime.Commands;
                            _remoteGatherPermits = _remoteProgressRuntime.GatherPermits;
                            _remoteGuildRuntime = RemoteGuildRuntime.Create(_security, _composition, options.ProgressHttpMessageHandler);
                            _remoteFriendRuntime = RemoteFriendRuntime.Create(_security, _composition, options.ProgressHttpMessageHandler);
                            _remotePlacementAdmissions = _remoteProgressRuntime.Placements;
                            _zoneEventRuntime = new GatewayZoneEventRuntime(IsCurrentZoneEventAuthority, ResolveCurrentZoneAdmissionCommitTransport,
                                TrySendZoneAdmissionCommit, maximumActivePlacementsPerZone: options.ZoneOutboxMaximumActivePlacements,
                                maximumRegisteredZones: options.GatewayMaximumRegisteredZones);
                            _normalReplacementLocal = new GatewayNormalReplacementLocalRuntime(_remoteGatherPermits!, _remotePlacementAdmissions,
                                _zoneEventRuntime, DetachNormalReplacementSourceSession,
                                checked(2 * checked(options.ZoneOutboxMaximumActivePlacements * options.GatewayMaximumRegisteredZones)));
                            _normalReplacements = new GatewayNormalReplacementCoordinator(_remoteGatherPermits!, _remotePlacementAdmissions,
                                new GatewayNormalReplacementHostControlSink(), _normalReplacementLocal,
                                new GatewayNormalReplacementOptions(options.ZoneOutboxMaximumActivePlacements, options.GatewayMaximumRegisteredZones));
                            _freshAuthPlacementDrains = new GatewayFreshAuthPlacementDrainCoordinator(_remotePlacementAdmissions, _zoneEventRuntime,
                                new GatewayNormalReplacementHostControlSink(), checked(options.ZoneOutboxMaximumActivePlacements * options.GatewayMaximumRegisteredZones));
                            InitializeTransferOrchestration(options.ZoneOutboxMaximumActivePlacements, options.GatewayMaximumRegisteredZones);
                            _zoneEventProgressClient = new ProgressEventClient(_security.ProgressServiceAddress!, _security.ProgressServiceSecret!, options.ProgressHttpMessageHandler);
                            _zoneEventLeaseClient = new ZoneOutboxLeaseValidationClient(options.ZoneManagerAddress, _security.ZoneOutboxLeaseValidatorSecret!, options.ProgressHttpMessageHandler);
                            _gatherPermitRecovery = new GatewayGatherPermitRecoveryCoordinator(
                                new GatewayGatherPermitRecoveryTransport(_remoteProgressRuntime.ProgressClient, _zoneEventLeaseClient),
                                new GatewayGatherPermitRecoveryOptions(options.ZoneOutboxMaximumActivePlacements, options.GatewayMaximumRegisteredZones));
                            _lifecycleRecoveryClient = new LifecycleRecoveryProgressClient(_security.ProgressServiceAddress!, _security.ProgressServiceSecret!, options.ProgressHttpMessageHandler);
                            _lifecycleRecovery = new GatewayLifecycleRecoveryBootstrapCoordinator(
                                new GatewayLifecycleRecoveryVerifiedAuthorityFactory(new GatewayLifecycleRecoveryHostAuthoritySource(
                                    ResolveCurrentLifecycleRecoveryRegistration, _composition.SessionOwners, _composition.Identity.Id, SessionLeaseDuration)),
                                new GatewayLifecycleRecoveryProgressTransport(_lifecycleRecoveryClient),
                                new GatewayLifecycleRecoveryLeaseValidator(_zoneEventLeaseClient),
                                new GatewayLifecycleRecoveryBootstrapOptions(options.ZoneOutboxMaximumActivePlacements, options.GatewayMaximumRegisteredZones));
                            _zoneEventBridge = new ZoneEventTransportBridge(new GatewayZoneEventAuthorityValidator(), new ZoneEventLeaseValidatorAdapter(_zoneEventLeaseClient), new ProgressEventTransportAdapter(_zoneEventProgressClient));
                            return new RemoteGatewayLifecycle(_composition, _remoteProgressRuntime.Admissions,
                                ownershipLease: GatewaySessionLease.AdmissionLease(SessionLeaseDuration));
                        }, out _remoteLifecycle))
                        throw new InvalidOperationException("Remote progress startup was rejected.");
                },
                initializeLegacy: () => { },
                initializeNetwork: RegisterControlHandlers,
                listen: () =>
                {
                    if (!_clientNet.Start(options.ClientPort) || !_zoneNet.Start(options.ZonePort))
                    {
                        _clientNet.Stop();
                        _zoneNet.Stop();
                        throw new InvalidOperationException("Gateway UDP socket could not listen.");
                    }
                },
                tick: TickGatewayCore))
            throw new InvalidOperationException("Gateway startup was rejected.");

        return new GatewayRunHandle(_clientNet.LocalPort, _zoneNet.LocalPort,
            CurrentItemCatalog.CatalogVersion,
            ProgressCatalogBundleFingerprint.Create(CurrentItemCatalog, CurrentQuestCatalog, CurrentSkillCatalog),
            TickGatewayCoreAndFlushNetworkUpdates,
            sessionId => Sessions.TryGetSession(sessionId, out GatewaySession? session) ? session : null,
            () => _lastRemoteAdmissionOutcome,
            () => _zoneEventRuntime?.PendingCommitCount ?? 0,
            () => _zoneEventBridge?.OutstandingCompletionPermits ?? 0,
            managerId => ZonesByManagerId.TryGetValue(managerId, out ZoneConnection? zone) && IsCurrentZoneRegistration(zone),
            milliseconds => _clientNet.UpdateTime = milliseconds,
            () => StopGatewayCore(generation));
        }
        catch
        {
            StopGatewayCore(generation);
            throw;
        }
    }

    private static void StopGatewayCore(long generation)
    {
        // Keep this generation published for the complete teardown.  Clearing it before stopping the old
        // sockets/runtime let a second Start install static state which this cleanup then destroyed.
        if (Volatile.Read(ref _activeHostGeneration) != generation)
            return;
        try
        {
            // Admissions have not entered Sessions yet, so TerminateSession alone cannot see them.  Cancel and
            // release those owner leases before disposing the remote runtime/composition.
            _remoteLifecycle?.Shutdown();
            // Fence new E2a requests and C2 sends before sockets are stopped. Late workers release permits but
            // cannot enqueue a terminal or commit against this host generation.
            _normalReplacements?.Dispose();
            _freshAuthPlacementDrains?.Dispose();
            _normalReplacementLocal?.Dispose();
            DisposeGatherPermitRecovery();
            DisposeLifecycleRecovery();
            _zoneEventRuntime?.Dispose();
            _zoneEventBridge?.Dispose();
            foreach (NetPeer peer in ZonesByPeer.Keys.ToArray()) InvalidateZoneEventCapability(peer);
            if (_composition is not null)
            {
                foreach (GatewaySession session in Sessions.AllSessions.ToArray())
                    TerminateSession(session);
            }
        }
        finally
        {
            try { _clientNet?.Stop(); }
            finally
            {
                try { _zoneNet?.Stop(); }
                finally
                {
                    try { DrainLegacyProgressPersistence(); }
                    finally
                    {
                        try { _remoteFriendRuntime?.Dispose(); }
                        finally
                        {
                        try { _remoteGuildRuntime?.Dispose(); }
                        finally
                        {
                            try { _zoneEventBridge?.Dispose(); }
                            finally
                            {
                                try { _zoneEventLeaseClient?.Dispose(); }
                                finally
                                {
                                    try { _zoneEventProgressClient?.Dispose(); }
                                    finally
                                    {
                                        try { _zoneEventRuntime?.Dispose(); }
                                        finally
                                        {
                                            try { DisposeGatherPermitRecovery(); }
                                            finally
                                            {
                                                try { DisposeLifecycleRecovery(); }
                                                finally
                                                {
                                                try { _remoteProgressRuntime?.Dispose(); }
                                                finally
                                                {
                                                    try { (_zoneManagerClient as IDisposable)?.Dispose(); }
                                                    finally
                                                    {
                                                        _zoneEventBridge = null; _zoneEventLeaseClient = null; _zoneEventProgressClient = null; _zoneEventRuntime = null; _zoneEventNetworkPolicy = null;
                                                        _normalReplacements = null; _freshAuthPlacementDrains = null; _normalReplacementLocal = null;
                                                        _remoteGatherPermits = null; _gatherPermitRecovery = null; _remoteFriendRuntime = null; _remoteGuildRuntime = null; _remoteProgressRuntime = null; _remoteLifecycle = null; _zoneManagerClient = null!; _clientNet = null!; _zoneNet = null!;
                                                        try { _composition?.Dispose(); }
                                                        finally { _composition = null!; _security = null!; ResetHostTransientState(); Interlocked.CompareExchange(ref _activeHostGeneration, 0, generation); }
                                                    }
                                                }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        }
                    }
                }
            }
        }
    }

    /// <summary>The frozen registration behind a lifecycle recovery peer; null once the peer or registration is replaced.</summary>
    private static ZoneConnection? ResolveCurrentLifecycleRecoveryRegistration(object peer) =>
        peer is NetPeer netPeer && ZonesByPeer.TryGetValue(netPeer, out ZoneConnection? zone) && IsCurrentZoneRegistration(zone) ? zone : null;

    private static void DisposeLifecycleRecovery()
    {
        GatewayLifecycleRecoveryBootstrapCoordinator? recovery = _lifecycleRecovery;
        _lifecycleRecovery = null;
        try { recovery?.Dispose(); }
        finally
        {
            LifecycleRecoveryProgressClient? client = _lifecycleRecoveryClient;
            _lifecycleRecoveryClient = null;
            client?.Dispose();
        }
    }

    private static void DisposeGatherPermitRecovery()
    {
        GatewayGatherPermitRecoveryCoordinator? recovery = _gatherPermitRecovery;
        GatewaySession[] targets = recovery?.TargetSessions ?? [];
        foreach (RecoveryGatherRefreshContext context in RecoveryGatherProjectionContexts.Values.ToArray())
            context.Dispose();
        RecoveryGatherProjectionContexts.Clear();
        foreach (GatewaySession target in targets)
        {
            recovery?.RemoveTarget(target);
            _remoteLifecycle?.Disconnect(target);
        }
        recovery?.Dispose();
    }

    private static void ResetHostTransientState()
    {
        SetRemoteZoneReadyDeadlineUtcNowForTests(null);
        _nextLifecycleRecoveryConnectUtc = DateTime.MinValue;
        _controlTransactionDepth = 0;
        _executingPartyControlHandler = false;
        _clientFlushPending = false;
        _zoneFlushPending = false;
        DeferredControlSends.Clear();
        DeferredRemoteExhaustedDisconnects.Clear();
        foreach (GatewayNormalReplacementCoordinator.SuccessorLease successor in NormalReplacementSuccessors.Values)
            successor.Dispose();
        NormalReplacementSuccessors.Clear();
        foreach (GatewayFreshAuthPlacementDrainCoordinator.IncomingLease lease in FreshAuthDrainSessions.Values)
            lease.Dispose();
        FreshAuthDrainSessions.Clear();
        PendingNormalReplacements.Clear();
        RetainedNormalReplacementSources.Clear();
        PendingNormalDisconnects.Clear();
        ReplacementOnlyRetainedSources.Clear();
        SessionsByClient.Clear();
        RemoteGameplayBindings.Clear();
        PlayerSessionsByZoneEntity.Clear();
        PendingStarterTownServiceEntries.Clear();
        ZonePeers.Clear();
        foreach (ZoneConnection zone in ZonesById.Values) Volatile.Write(ref zone.RegistrationIsCurrent, 0);
        ZonesById.Clear();
        ZonesByName.Clear();
        ZonesByManagerId.Clear();
        ZonesByPeer.Clear();
        ZoneIdsByPeer.Clear();
        ZonesByAddress.Clear();
        PendingHandoffs.Clear();
        PendingRemoteZoneAdmissions.Clear();
        ResetTransferOrchestration();
        RemoteInitialCleanupTombstones.Clear();
        PendingNpcRelays.Clear();
        PendingZonesByAddress.Clear();
        PendingZoneEventCapabilityActivations.Clear();
        OutboundZonePeers.Clear();
        OutboundZoneHelloSent.Clear();
        PendingGatherRecoveryControlZones.Clear();
        PendingZoneQueryVersions.Clear();
        while (CompletedZoneQueries.TryDequeue(out _)) { }
        while (CompletedNpcZoneQueries.TryDequeue(out _)) { }
        _remoteGuildFrameShouldFailForTesting = null;
        _rejectSourceRetireConfirmEnqueueForTesting = null;
    }

    private static IZoneManagerGatewayClient CreateZoneManagerClient(Uri address)
    {
        if (address is null || !address.IsAbsoluteUri) throw new ArgumentException("A ZoneManager address is required.", nameof(address));
        var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
        });
        return new GrpcZoneManagerGatewayClient(channel, new GatewayAndZoneManager.GatewayAndZoneManagerClient(channel));
    }

    private static void WireNetworkListeners(EventBasedNetListener clientListener, EventBasedNetListener zoneListener)
    {
        clientListener.PeerAddressChangedEvent += (peer, previousAddress) =>
        {
            GatewayMetrics.PeerAddressChanges.Inc();
            string sessionId = SessionsByClient.TryGetValue(peer, out GatewaySession? moved) ? moved.SessionId : "<none>";
            Console.WriteLine($"Client address changed: session={sessionId}, {previousAddress} -> {peer.Address}:{peer.Port}");
        };
        clientListener.ConnectionRequestEvent += request =>
        {
            if (_clientNet.ConnectedPeersCount < MaxConnections) request.AcceptIfKey(ConnectionKey);
            else request.Reject();
        };
        zoneListener.ConnectionRequestEvent += request => request.Reject();
        clientListener.PeerConnectedEvent += peer => Console.WriteLine("Client peer connected: {0}", peer);
        zoneListener.PeerConnectedEvent += peer =>
        {
            ZonePeers.Add(peer);
            TrySendGatewayHello(peer);
        };
        void disconnected(NetPeer peer, DisconnectInfo info)
        {
            try { RemovePeer(peer); }
            catch (Exception exception) { Console.WriteLine($"[ERROR] PeerDisconnectedEvent: {exception.GetType().Name}"); }
        }
        clientListener.PeerDisconnectedEvent += (peer, info) =>
        {
            Console.WriteLine($"[DBG-CLIENT-DISCONNECTED] peer={peer} reason={info.Reason} socketError={info.SocketErrorCode}\n{Environment.StackTrace}");
            GatewayMetrics.ClientDisconnects.Inc(); disconnected(peer, info);
        };
        zoneListener.PeerDisconnectedEvent += (peer, info) =>
        {
            Console.WriteLine($"Zone peer disconnected: {peer.Address}:{peer.Port}, reason={info.Reason}, socketError={info.SocketErrorCode}");
            GatewayMetrics.ZoneDisconnects.Inc();
            disconnected(peer, info);
        };
        void received(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod delivery, GatewayMetricSocket socket)
        {
            int byteCount = reader.AvailableBytes;
            GatewayRouteCategory category = channel is NetChannels.Control or NetChannels.Gameplay
                ? GatewayMetrics.CategoryForPacketPayload(reader.RawData.AsSpan(reader.Position, byteCount))
                : GatewayMetrics.CategoryForChannel(channel);
            GatewayMetrics.RecordPacket(GatewayMetricDirection.In, socket, channel, byteCount);
            try
            {
                if (channel != NetChannels.ZoneEvent && IsZoneEventWirePacket(reader))
                {
                }
                else if (channel == NetChannels.ZoneEvent)
                {
                    if (socket == GatewayMetricSocket.Zone && delivery == DeliveryMethod.ReliableOrdered)
                        HandleZoneEventPackets(peer, reader);
                }
                else if (channel == NetChannels.Control) HandleControlPackets(peer, reader, socket);
                else if (channel == NetChannels.MovementSnapshot && socket == GatewayMetricSocket.Zone) HandleMovementSnapshotPackets(peer, reader, socket);
                else RelayGameplay(peer, reader, channel, delivery, category);

                GatewayMetrics.RecordRoutePacket(
                    GatewayMetricDirection.In, socket, category, GatewayRouteOutcome.Ok, byteCount);
            }
            catch (Exception exception)
            {
                GatewayMetrics.RecordRoutePacket(
                    GatewayMetricDirection.In, socket, category, GatewayRouteOutcome.Error, byteCount);
                Console.WriteLine(
                    $"[ERROR] NetworkReceiveEvent: {exception.GetType().Name} socket={socket} channel={channel} " +
                    $"delivery={delivery} peer={peer} message={exception.Message}");
                if (channel == NetChannels.ZoneEvent) FailClosedZoneEventPeer(peer);
            }
            finally { reader.Recycle(); }
        }
        clientListener.NetworkReceiveEvent += (peer, reader, channel, delivery) => received(peer, reader, channel, delivery, GatewayMetricSocket.Client);
        zoneListener.NetworkReceiveEvent += (peer, reader, channel, delivery) => received(peer, reader, channel, delivery, GatewayMetricSocket.Zone);
    }

    private static bool IsZoneEventWirePacket(NetDataReader reader)
    {
        if (reader is null || reader.AvailableBytes < sizeof(ulong)) return false;
        ulong hash = reader.PeekULong();
        return hash == Seamless.Networking.BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>() ||
               hash == Seamless.Networking.BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>();
    }
}

/// <summary>Only the external ZoneManager RPC boundary is substitutable; host composition remains production.</summary>
internal interface IZoneManagerGatewayClient
{
    Task<GetZoneReply> GetZoneAsync(GetZoneRequest request, Grpc.Core.Metadata headers, DateTime deadline);
    Task<RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(RuntimeZoneTopologyRequest request, DateTime deadline);
    Task<ReleaseZoneReply> ReleaseZoneAsync(ReleaseZoneRequest request, Grpc.Core.Metadata headers);
}

internal sealed class GrpcZoneManagerGatewayClient(
    GrpcChannel channel,
    GatewayAndZoneManager.GatewayAndZoneManagerClient client) : IZoneManagerGatewayClient, IDisposable
{
    public Task<GetZoneReply> GetZoneAsync(GetZoneRequest request, Grpc.Core.Metadata headers, DateTime deadline)
        => client.GetZoneAsync(request, headers, deadline: deadline).ResponseAsync;
    public Task<RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(RuntimeZoneTopologyRequest request, DateTime deadline)
        => client.GetRuntimeZoneTopologyAsync(request, deadline: deadline).ResponseAsync;
    public Task<ReleaseZoneReply> ReleaseZoneAsync(ReleaseZoneRequest request, Grpc.Core.Metadata headers)
        => client.ReleaseZoneAsync(request, headers).ResponseAsync;

    public void Dispose() => channel.Dispose();
}
