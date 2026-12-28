using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Movement;
using Prometheus;
using System.Collections.Concurrent;

namespace GatewayServer
{
    internal enum GatewayMetricDirection
    {
        In,
        Out,
    }

    internal enum GatewayMetricSocket
    {
        Client,
        Zone,
    }

    /// <summary>経路図へ出す固定端点です。動的な ID やアドレスをラベルにしません。</summary>
    internal enum GatewayRouteEndpoint { Client, Gateway, Zone, Auth, Progress, Redis, Unknown }

    /// <summary>通信内容を表す固定カテゴリです。ペイロード自体は保存しません。</summary>
    internal enum GatewayRouteCategory { Movement, Combat, Zone, Auth, Progress, Social, Other }

    internal enum GatewayRouteOutcome { Ok, Error, Rejected, Dropped }

    internal readonly record struct GatewayPacketTypeRecorder(
        Counter.Child Client,
        Counter.Child Zone,
        GatewayRouteCategory Category)
    {
        internal void Record(GatewayMetricSocket socket)
        {
            if (socket == GatewayMetricSocket.Client)
                Client.Inc();
            else
                Zone.Inc();
        }
    }

    /// <summary>Gateway の処理遅延と通信量を記録する Prometheus メトリクスです。</summary>
    internal static class GatewayMetrics
    {
        internal static readonly Histogram LoopWorkDuration = Metrics.CreateHistogram(
            "gateway_loop_work_duration_seconds", "Gateway main-loop work duration excluding sleep.", Buckets());
        internal static readonly Histogram LoopInterval = Metrics.CreateHistogram(
            "gateway_loop_interval_seconds", "Elapsed time between Gateway main-loop iterations.", Buckets());
        internal static readonly Counter Packets = Metrics.CreateCounter(
            "gateway_packets_total", "LiteNetLib packets handled by Gateway.", new CounterConfiguration { LabelNames = ["direction", "socket", "channel"] });
        internal static readonly Counter PacketBytes = Metrics.CreateCounter(
            "gateway_packet_bytes_total", "LiteNetLib payload bytes handled by Gateway.", new CounterConfiguration { LabelNames = ["direction", "socket", "channel"] });
        // route_* はアプリの packet/send 境界を表す。LiteNetLib の delivery 完了や RTT ではない。
        internal static readonly Gauge RouteMetricsVersion = Metrics.CreateGauge(
            "gateway_route_metrics_version", "Version of Gateway route metric contract.");
        internal static readonly Counter RoutePackets = Metrics.CreateCounter(
            "gateway_route_packets_total", "Gateway application packets observed at receive or successful send boundaries.",
            new CounterConfiguration { LabelNames = ["from", "to", "category", "outcome"] });
        internal static readonly Counter RouteBytes = Metrics.CreateCounter(
            "gateway_route_bytes_total", "Gateway application payload bytes observed at receive or successful send boundaries.",
            new CounterConfiguration { LabelNames = ["from", "to", "category", "outcome"] });
        internal static readonly Counter RouteOperations = Metrics.CreateCounter(
            "gateway_route_operations_total", "Gateway dependency operations where wire bytes are unavailable.",
            new CounterConfiguration { LabelNames = ["from", "to", "category", "outcome"] });
        internal static readonly Histogram RouteOperationDuration = Metrics.CreateHistogram(
            "gateway_route_operation_duration_seconds", "Gateway dependency operation duration; this is not network RTT.",
            new HistogramConfiguration { LabelNames = ["from", "to", "category"], Buckets = Buckets().Buckets });
        // retransmit は出していない。LiteNetLib 2.1.4 の NetStatistics に専用の値が無く、
        // 「PacketsSent − アプリ層の送信数」で近似しようとしたが実測で成立しなかった
        // （PacketsSent はデータグラム数で、LiteNetLib は複数のアプリ送信を 1 つへ結合するため、
        // 差は常に負になり、損失を注入しても増えない。40 bots・zone socket で −36,735）。
        // 別手段（LiteNetLib へ手を入れる等）を採るまで、この値は測れないものとして扱う。
        internal static readonly Counter ControlPackets = Metrics.CreateCounter(
            "gateway_control_packets_total", "Application-layer control packets handled by Gateway, broken down by packet type.",
            new CounterConfiguration { LabelNames = ["packet_type", "direction", "socket"] });
        internal static readonly Gauge NetPackets = Metrics.CreateGauge(
            "gateway_litenetlib_packets", "Cumulative LiteNetLib packets reported by each socket.", new GaugeConfiguration { LabelNames = ["direction", "socket"] });
        internal static readonly Gauge NetBytes = Metrics.CreateGauge(
            "gateway_litenetlib_bytes", "Cumulative LiteNetLib bytes reported by each socket.", new GaugeConfiguration { LabelNames = ["direction", "socket"] });
        internal static readonly Gauge PacketLoss = Metrics.CreateGauge(
            "gateway_litenetlib_packet_loss", "Cumulative lost packets reported by LiteNetLib for each socket.", new GaugeConfiguration { LabelNames = ["socket"] });
        internal static readonly Gauge PacketLossPercent = Metrics.CreateGauge(
            "gateway_litenetlib_packet_loss_percent", "LiteNetLib packet-loss percentage for each socket.", new GaugeConfiguration { LabelNames = ["socket"] });
        internal static readonly Histogram ZoneManagerGetZoneDuration = Metrics.CreateHistogram(
            "gateway_zonemanager_getzone_duration_seconds", "ZoneManager GetZone gRPC duration.",
            new HistogramConfiguration { LabelNames = ["mode"], Buckets = Buckets().Buckets });
        // outcome="write"|"error" の2値。実際に SQLite へ書いた commit と、失敗して巻き戻した commit を
        // 分ける（失敗は書き込み量も所要時間も正常系と性質が違うため）。
        //
        // 以前は "noop" もあったが到達できない系列だった。保存キューへ投入されるのは
        // TryPrepareSaveItems が保存対象ありを返したときだけで、変更なしの commit はキューに入らない。
        // 常に 0 の系列が「no-op は速い」の証拠として読める状態だったので消した。
        // 変更なしの commit 回数を知りたくなったら、キューではなく判定側で数えること。
        internal static readonly Histogram ProgressCommitDuration = Metrics.CreateHistogram(
            "gateway_progress_commit_duration_seconds", "SQLite player progress commit duration.",
            new HistogramConfiguration { LabelNames = ["outcome"], Buckets = Buckets().Buckets });
        internal static readonly Histogram.Child ProgressCommitDurationWrite =
            ProgressCommitDuration.WithLabels("write");
        internal static readonly Histogram.Child ProgressCommitDurationError =
            ProgressCommitDuration.WithLabels("error");
        internal static readonly Histogram ControlHandlerDuration = Metrics.CreateHistogram(
            "gateway_control_handler_duration_seconds", "Control packet handler duration.", Buckets());
        internal static readonly Histogram GameplayRelayDuration = Metrics.CreateHistogram(
            "gateway_gameplay_relay_duration_seconds", "Gameplay relay duration.", Buckets());
        internal static readonly Gauge DeferredControlSends = Metrics.CreateGauge(
            "gateway_deferred_control_sends", "Control sends pending the current transaction commit.");
        // 上限に当たって捨てた分。0 でない値が出たら、保存が長引いているか
        // クライアントが送りすぎている。どちらも原因の切り分けが要る。
        internal static readonly Counter DroppedPendingControlPackets = Metrics.CreateCounter(
            "gateway_dropped_pending_control_packets_total",
            "Control packets dropped because a session's pending-save queue was full.");
        internal static readonly Counter RealtimeEffectFailures = Metrics.CreateCounter(
            "gateway_realtime_effect_failures_total",
            "Deferred or immediate realtime effects that failed without escaping the main loop.",
            new CounterConfiguration { LabelNames = ["effect", "reason"] });
        internal static readonly Gauge PendingZoneQueries = Metrics.CreateGauge(
            "gateway_pending_zone_queries", "ZoneManager GetZone queries pending completion.");
        internal static readonly Gauge EventAssemblies = Metrics.CreateGauge(
            "gateway_zone_event_assemblies", "Current and peak bounded channel-3 fragment assemblies.",
            new GaugeConfiguration { LabelNames = ["state"] });
        internal static readonly Gauge EventAssemblyBytes = Metrics.CreateGauge(
            "gateway_zone_event_assembly_bytes", "Current and peak reserved channel-3 assembly bytes.",
            new GaugeConfiguration { LabelNames = ["state"] });
        internal static readonly Gauge EventReorderBytes = Metrics.CreateGauge(
            "gateway_zone_event_reorder_bytes", "Current and peak reserved channel-3 reorder-window bytes.",
            new GaugeConfiguration { LabelNames = ["state"] });
        internal static readonly Gauge EventRejects = Metrics.CreateGauge(
            "gateway_zone_event_rejects", "Channel-3 policy rejects since this Gateway host started.");
        internal static readonly Gauge EventExpiries = Metrics.CreateGauge(
            "gateway_zone_event_expiries", "Channel-3 fragment expiries since this Gateway host started.");

        // ---- Zone Transfer (E2E) ----
        internal static readonly Counter ZoneTransfersTotal = Metrics.CreateCounter(
            "gateway_zone_transfers_total", "Zone transfer attempts and outcomes.",
            new CounterConfiguration { LabelNames = ["outcome"] });
        internal static readonly Counter.Child ZoneTransfersSuccess = ZoneTransfersTotal.WithLabels("success");
        internal static readonly Counter.Child ZoneTransfersTimeout = ZoneTransfersTotal.WithLabels("timeout");
        internal static readonly Counter.Child ZoneTransfersError = ZoneTransfersTotal.WithLabels("error");

        internal static readonly Histogram ZoneTransferDuration = Metrics.CreateHistogram(
            "gateway_zone_transfer_duration_seconds", "Total end-to-end duration of zone transfers.",
            new HistogramConfiguration { Buckets = [0.05, 0.1, 0.25, 0.5, 1.0, 2.0, 5.0, 10.0] });

        // ---- Disconnect & Recovery (E2E) ----
        internal static readonly Counter DisconnectsTotal = Metrics.CreateCounter(
            "gateway_disconnects_total", "Total disconnections observed.",
            new CounterConfiguration { LabelNames = ["socket"] });
        internal static readonly Counter.Child ClientDisconnects = DisconnectsTotal.WithLabels("client");
        internal static readonly Counter.Child ZoneDisconnects = DisconnectsTotal.WithLabels("zone");

        /// <summary>
        /// NAT リバインドなどでクライアントの送信元アドレスが変わり、それでも同じ接続として
        /// 維持できた回数。増え続けるなら、モバイル回線の切り替えが実際に起きている合図。
        /// </summary>
        /// <summary>
        /// 進行データ保存キューに滞留している未処理ジョブ数。キューは無制限なので、
        /// SQLite への書き込みが追いつかなくなっても詰まりが表に出ない。ここで見えるようにする。
        /// </summary>
        internal static readonly Gauge PendingProgressSaves = Metrics.CreateGauge(
            "gateway_pending_progress_saves",
            "Progress save jobs queued and not yet written.");

        internal static readonly Counter PeerAddressChanges = Metrics.CreateCounter(
            "gateway_peer_address_changes_total",
            "Client peers whose source address changed while the session was kept.");

        internal static readonly Counter SessionRecoveryAttemptsTotal = Metrics.CreateCounter(
            "gateway_session_recovery_attempts_total", "Session recovery attempts and outcomes.",
            new CounterConfiguration { LabelNames = ["outcome"] });
        internal static readonly Counter.Child SessionRecoverySuccess = SessionRecoveryAttemptsTotal.WithLabels("success");
        internal static readonly Counter.Child SessionRecoveryTimeout = SessionRecoveryAttemptsTotal.WithLabels("timeout");
        internal static readonly Counter.Child SessionRecoveryError = SessionRecoveryAttemptsTotal.WithLabels("error");

        internal static readonly Counter OrphanPlacementClosesTotal = Metrics.CreateCounter(
            "gateway_orphan_placement_closes_total", "Dead-zone orphan placement close attempts and outcomes.",
            new CounterConfiguration { LabelNames = ["outcome"] });
        internal static readonly Counter.Child OrphanPlacementClosed = OrphanPlacementClosesTotal.WithLabels("closed");
        internal static readonly Counter.Child OrphanPlacementRecovery = OrphanPlacementClosesTotal.WithLabels("recovery");
        internal static readonly Counter.Child OrphanPlacementRefused = OrphanPlacementClosesTotal.WithLabels("refused");
        internal static readonly Counter.Child OrphanPlacementTransient = OrphanPlacementClosesTotal.WithLabels("transient");

        // ローカルに居ないセッション宛のゾーン発パケット（#29）。従来は無言で捨てていて、
        // 「知らないセッション」と「他 Gateway が所有」の区別が付かなかった。
        // owned_elsewhere が増え始めたら、それは実装していない Gateway 間転送の分。
        internal static readonly Counter UnroutableTargetedPackets = Metrics.CreateCounter(
            "gateway_unroutable_targeted_packets_total",
            "Zone-originated targeted packets dropped because the session is not held by this Gateway.",
            new CounterConfiguration { LabelNames = ["ownership"] });
        internal static readonly Counter.Child UnroutableSessionUnknown = UnroutableTargetedPackets.WithLabels("unknown");
        internal static readonly Counter.Child UnroutableSessionOwnedElsewhere = UnroutableTargetedPackets.WithLabels("owned_elsewhere");
        internal static readonly Counter TargetedForwardPackets = Metrics.CreateCounter(
            "gateway_targeted_forward_packets_total",
            "Cross-Gateway targeted forwarding outcomes.",
            new CounterConfiguration { LabelNames = ["stage", "outcome"] });

        internal static readonly Histogram SessionRecoveryDuration = Metrics.CreateHistogram(
            "gateway_session_recovery_duration_seconds", "Duration of session recovery from disconnect to restoration.",
            new HistogramConfiguration { Buckets = [0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0, 30.0] });

        private static readonly string[] DirectionLabels = ["in", "out"];
        private static readonly string[] SocketLabels = ["client", "zone"];
        private static readonly Counter.Child[,,] PacketChildren = CreatePacketChildren(Packets);
        private static readonly Counter.Child[,,] PacketByteChildren = CreatePacketChildren(PacketBytes);
        private static readonly Gauge.Child[,] NetPacketChildren = CreateNetChildren(NetPackets);
        private static readonly Gauge.Child[,] NetByteChildren = CreateNetChildren(NetBytes);
        private static readonly Gauge.Child[] PacketLossChildren = CreateSocketChildren(PacketLoss);
        private static readonly Gauge.Child[] PacketLossPercentChildren = CreateSocketChildren(PacketLossPercent);
        private static readonly ConcurrentDictionary<ulong, GatewayRouteCategory> PacketCategories = new();

        static GatewayMetrics()
        {
            RouteMetricsVersion.Set(1);
            RegisterPacketCategory<MoveInputPacket>();
            RegisterPacketCategory<MoveUpdatePacket>();
            RegisterPacketCategory<AttackRequestPacket>();
            RegisterPacketCategory<DodgeRequestPacket>();
            RegisterPacketCategory<CombatActionAcceptedPacket>();
        }

        // mode="sync" は Gateway が同期 GetZone を持っていた頃の系列。全経路を非同期へ寄せたため
        // 出力されなくなったが、ラベル自体は「同期呼び出しが復活していないこと」を読み取れるよう残す。
        internal static readonly Histogram.Child AsyncZoneManagerGetZoneDuration =
            ZoneManagerGetZoneDuration.WithLabels("async");

        internal static void RecordPacket(
            GatewayMetricDirection direction,
            GatewayMetricSocket socket,
            byte channel,
            int byteCount)
        {
            if (channel >= NetChannels.ZonePeerCount)
                return;

            PacketChildren[(int)direction, (int)socket, channel].Inc();
            PacketByteChildren[(int)direction, (int)socket, channel].Inc(Math.Max(0, byteCount));
        }

        internal static void RecordRoutePacket(
            GatewayMetricDirection direction,
            GatewayMetricSocket socket,
            GatewayRouteCategory category,
            GatewayRouteOutcome outcome,
            int byteCount)
        {
            (GatewayRouteEndpoint from, GatewayRouteEndpoint to) = direction switch
            {
                GatewayMetricDirection.In => (SocketEndpoint(socket), GatewayRouteEndpoint.Gateway),
                GatewayMetricDirection.Out => (GatewayRouteEndpoint.Gateway, SocketEndpoint(socket)),
                _ => (GatewayRouteEndpoint.Unknown, GatewayRouteEndpoint.Unknown),
            };
            string outcomeLabel = RouteOutcomeLabel(outcome);
            RoutePackets.WithLabels(RouteEndpointLabel(from), RouteEndpointLabel(to), RouteCategoryLabel(category), outcomeLabel).Inc();
            RouteBytes.WithLabels(RouteEndpointLabel(from), RouteEndpointLabel(to), RouteCategoryLabel(category), outcomeLabel)
                .Inc(Math.Max(0, byteCount));
        }

        internal static void RecordRouteOperation(
            GatewayRouteEndpoint to,
            GatewayRouteCategory category,
            GatewayRouteOutcome outcome,
            double durationSeconds)
        {
            string fromLabel = RouteEndpointLabel(GatewayRouteEndpoint.Gateway);
            string toLabel = RouteEndpointLabel(to);
            string categoryLabel = RouteCategoryLabel(category);
            RouteOperations.WithLabels(fromLabel, toLabel, categoryLabel, RouteOutcomeLabel(outcome)).Inc();
            RouteOperationDuration.WithLabels(fromLabel, toLabel, categoryLabel).Observe(Math.Max(0, durationSeconds));
        }

        internal static GatewayRouteCategory CategoryForChannel(byte channel) => channel switch
        {
            NetChannels.MovementSnapshot => GatewayRouteCategory.Movement,
            NetChannels.ZoneEvent => GatewayRouteCategory.Zone,
            _ => GatewayRouteCategory.Other,
        };

        internal static GatewayRouteCategory CategoryForControlPacket<T>() where T : class, new()
            => RegisterPacketCategory<T>();

        internal static GatewayRouteCategory CategoryForPacketPayload(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < sizeof(ulong))
                return GatewayRouteCategory.Other;
            ulong header = BitConverter.ToUInt64(payload[..sizeof(ulong)]);
            return PacketCategories.TryGetValue(header, out GatewayRouteCategory category)
                ? category
                : GatewayRouteCategory.Other;
        }

        internal static GatewayRouteCategory CategoryForControlPayload(ReadOnlySpan<byte> payload)
            => CategoryForPacketPayload(payload);

        internal static GatewayPacketTypeRecorder GetInboundPacketTypeRecorder<T>() where T : class
            => InboundPacketTypeChildren<T>.Recorder;

        internal static GatewayPacketTypeRecorder GetOutboundPacketTypeRecorder<T>() where T : class
            => OutboundPacketTypeChildren<T>.Recorder;

        internal static void UpdateNetStatistics(NetStatistics statistics, GatewayMetricSocket socket)
        {
            int socketIndex = (int)socket;
            NetPacketChildren[(int)GatewayMetricDirection.Out, socketIndex].Set(statistics.PacketsSent);
            NetPacketChildren[(int)GatewayMetricDirection.In, socketIndex].Set(statistics.PacketsReceived);
            NetByteChildren[(int)GatewayMetricDirection.Out, socketIndex].Set(statistics.BytesSent);
            NetByteChildren[(int)GatewayMetricDirection.In, socketIndex].Set(statistics.BytesReceived);
            PacketLossChildren[socketIndex].Set(statistics.PacketLoss);
            PacketLossPercentChildren[socketIndex].Set(statistics.PacketLossPercent);
        }

        private static class InboundPacketTypeChildren<T> where T : class
        {
            internal static readonly GatewayPacketTypeRecorder Recorder =
                CreatePacketTypeRecorder(typeof(T), DirectionLabels[(int)GatewayMetricDirection.In]);
        }

        private static class OutboundPacketTypeChildren<T> where T : class
        {
            internal static readonly GatewayPacketTypeRecorder Recorder =
                CreatePacketTypeRecorder(typeof(T), DirectionLabels[(int)GatewayMetricDirection.Out]);
        }

        private static GatewayPacketTypeRecorder CreatePacketTypeRecorder(Type packetType, string direction) =>
            new(
                ControlPackets.WithLabels(packetType.Name, direction, SocketLabels[(int)GatewayMetricSocket.Client]),
                ControlPackets.WithLabels(packetType.Name, direction, SocketLabels[(int)GatewayMetricSocket.Zone]),
                CategoryForPacketType(packetType));

        private static Counter.Child[,,] CreatePacketChildren(Counter metric)
        {
            var children = new Counter.Child[DirectionLabels.Length, SocketLabels.Length, NetChannels.ZonePeerCount];
            for (var direction = 0; direction < DirectionLabels.Length; direction++)
            for (var socket = 0; socket < SocketLabels.Length; socket++)
            for (byte channel = 0; channel < NetChannels.ZonePeerCount; channel++)
            {
                children[direction, socket, channel] =
                    metric.WithLabels(DirectionLabels[direction], SocketLabels[socket], channel.ToString());
            }

            return children;
        }

        private static Gauge.Child[,] CreateNetChildren(Gauge metric)
        {
            var children = new Gauge.Child[DirectionLabels.Length, SocketLabels.Length];
            for (var direction = 0; direction < DirectionLabels.Length; direction++)
            for (var socket = 0; socket < SocketLabels.Length; socket++)
            {
                children[direction, socket] =
                    metric.WithLabels(DirectionLabels[direction], SocketLabels[socket]);
            }

            return children;
        }

        private static Gauge.Child[] CreateSocketChildren(Gauge metric)
        {
            var children = new Gauge.Child[SocketLabels.Length];
            for (var socket = 0; socket < SocketLabels.Length; socket++)
                children[socket] = metric.WithLabels(SocketLabels[socket]);

            return children;
        }

        private static GatewayRouteEndpoint SocketEndpoint(GatewayMetricSocket socket) => socket switch
        {
            GatewayMetricSocket.Client => GatewayRouteEndpoint.Client,
            GatewayMetricSocket.Zone => GatewayRouteEndpoint.Zone,
            _ => GatewayRouteEndpoint.Unknown,
        };

        private static GatewayRouteCategory CategoryForPacketType(Type packetType)
        {
            string name = packetType.Name;
            if (name.Contains("Movement", StringComparison.Ordinal) || name.StartsWith("Move", StringComparison.Ordinal)) return GatewayRouteCategory.Movement;
            if (name.Contains("Party", StringComparison.Ordinal) || name.Contains("Guild", StringComparison.Ordinal) || name.Contains("Chat", StringComparison.Ordinal)) return GatewayRouteCategory.Social;
            if (name.Contains("Skill", StringComparison.Ordinal) || name.Contains("Combat", StringComparison.Ordinal) || name.Contains("Attack", StringComparison.Ordinal) || name.Contains("Dodge", StringComparison.Ordinal) || name.Contains("Vitals", StringComparison.Ordinal)) return GatewayRouteCategory.Combat;
            if (name.Contains("Session", StringComparison.Ordinal) || name.Contains("GatewayHello", StringComparison.Ordinal)) return GatewayRouteCategory.Auth;
            if (name.Contains("Quest", StringComparison.Ordinal) || name.Contains("Inventory", StringComparison.Ordinal) || name.Contains("Equipment", StringComparison.Ordinal) || name.Contains("Shop", StringComparison.Ordinal) || name.Contains("Craft", StringComparison.Ordinal) || name.Contains("Gather", StringComparison.Ordinal) || name.Contains("CharacterClass", StringComparison.Ordinal) || name.Contains("Status", StringComparison.Ordinal) || name.Contains("Currency", StringComparison.Ordinal) || name.Contains("Recipe", StringComparison.Ordinal) || name.Contains("Compendium", StringComparison.Ordinal) || name.Contains("Adventure", StringComparison.Ordinal) || name.Contains("Progress", StringComparison.Ordinal)) return GatewayRouteCategory.Progress;
            if (name.Contains("Zone", StringComparison.Ordinal) || name.Contains("Transfer", StringComparison.Ordinal) || name.Contains("Entity", StringComparison.Ordinal) || name.Contains("Npc", StringComparison.Ordinal) || name.Contains("Ghost", StringComparison.Ordinal)) return GatewayRouteCategory.Zone;
            return GatewayRouteCategory.Other;
        }

        private static GatewayRouteCategory RegisterPacketCategory<T>() where T : class, new()
        {
            PacketCategories.TryAdd(PacketCategoryMetadata<T>.Header, PacketCategoryMetadata<T>.Category);
            return PacketCategoryMetadata<T>.Category;
        }

        private static class PacketCategoryMetadata<T> where T : class, new()
        {
            internal static readonly GatewayRouteCategory Category = CategoryForPacketType(typeof(T));
            // LiteNetLib の type header は packet の値に依らない。型ごとに一度だけ直列化し、
            // receive hot path では固定 hash の辞書参照だけにする。
            internal static readonly ulong Header = PacketTypeHeader<T>();
        }

        private static ulong PacketTypeHeader<T>() where T : class, new()
        {
            var writer = new NetDataWriter();
            var processor = new NetPacketProcessor();
            processor.Write(writer, new T());
            return BitConverter.ToUInt64(writer.CopyData(), 0);
        }

        private static string RouteEndpointLabel(GatewayRouteEndpoint endpoint) => endpoint.ToString().ToLowerInvariant();
        private static string RouteCategoryLabel(GatewayRouteCategory category) => category.ToString().ToLowerInvariant();
        private static string RouteOutcomeLabel(GatewayRouteOutcome outcome) => outcome.ToString().ToLowerInvariant();

        private static HistogramConfiguration Buckets() => new()
        {
            Buckets = [0.001, 0.0025, 0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1.0]
        };
    }
}
