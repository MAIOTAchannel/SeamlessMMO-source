# Observability metrics implementation

Implemented for the P0 measurement items in `performance-cost-investigation_20260901.md` §§7 and 8.1. Histogram durations are seconds, with explicit buckets at 1ms, 2.5ms, 5ms, 10ms, 20ms, 50ms, 100ms, 250ms, 500ms, and 1s.

## Scope

§8.1 lists five measurement areas. This change covers only the first:

- **Gateway / Auth / ZoneManager (backend, this document's main subject) — implemented.** Prometheus metrics on all three services, plus a load-test harness (`backend/gateway/LoadTest`) that drives them and judges the §7 SLOs from a real run.
- **ZoneServer (Unity) — implemented.** Lightweight in-process HTTP `/metrics` listener with lock-free atomic collectors on main thread. See "ZoneServer implementation" below.
- **Infrastructure (Pod CPU, CPU throttling, PVC latency, UDP drop) — implemented.** Configured via kube-prometheus-stack (cAdvisor, kubelet volume stats, node-exporter netstat, kube-state-metrics) and PodMonitor for ZoneServer. See "Infrastructure metrics" below.
- **Cost (Billing export) — out of scope.** This is a billing/cloud-console configuration task, not application instrumentation, and is not attempted here.

The "Not covered" rows in the §7 table below are all within the first area (backend); they are gaps in this implementation, not the three areas listed as out of scope above.

| Service | Metric | Type | Labels | Unit |
|---|---|---|---|---|
| Gateway | `gateway_loop_work_duration_seconds`, `gateway_loop_interval_seconds` | Histogram | none | seconds |
| Gateway | `gateway_packets_total`, `gateway_packet_bytes_total` | Counter | direction, socket, channel | packets / bytes |
| Gateway | `gateway_control_packets_total` | Counter | packet_type, direction, socket | packets |
| Gateway | `gateway_litenetlib_packets`, `gateway_litenetlib_bytes` | Gauge | direction, socket | cumulative packets / bytes |
| Gateway | `gateway_litenetlib_packet_loss`, `gateway_litenetlib_packet_loss_percent` | Gauge | socket | packets / percent |
| Gateway | `gateway_zonemanager_getzone_duration_seconds` | Histogram | mode (`sync` / `async`) | seconds |
| Gateway | `gateway_progress_commit_duration_seconds` | Histogram | outcome (`write` / `noop` / `error`) | seconds |
| Gateway | `gateway_control_handler_duration_seconds`, `gateway_gameplay_relay_duration_seconds` | Histogram | none | seconds |
| Gateway | `gateway_deferred_control_sends`, `gateway_pending_zone_queries` | Gauge | none | entries |
| Gateway | `gateway_zone_transfers_total`, `gateway_zone_transfer_duration_seconds` | Counter / Histogram | outcome (`success` / `timeout` / `error`) | transfers / seconds |
| Gateway | `gateway_disconnects_total` | Counter | socket (`client` / `zone`) | disconnects |
| Gateway | `gateway_session_recovery_attempts_total`, `gateway_session_recovery_duration_seconds` | Counter / Histogram | outcome (`success` / `timeout` / `error`) | attempts / seconds |
| Gateway | `gateway_peer_address_changes_total` | Counter | none | changes |
| Gateway | `gateway_pending_progress_saves` | Gauge | none | jobs |
| Auth | `auth_operations_total`, `auth_operation_duration_seconds` | Counter / Histogram | operation, outcome | operations / seconds |
| Auth | `auth_pbkdf2_duration_seconds` | Histogram | none | seconds |
| Auth | `auth_sqlite_operation_duration_seconds` | Histogram | operation | seconds |
| ZoneManager | `zonemanager_getzone_duration_seconds`, `zonemanager_global_lock_wait_duration_seconds` | Histogram | none | seconds |
| ZoneManager | `zonemanager_registered_zones` | Gauge | none | entries |
| ZoneManager | `zonemanager_heartbeats_total`, `zonemanager_expired_zones_total` | Counter | none | updates / entries |
| ZoneServer | `zoneserver_frame_interval_seconds` | Gauge | stat (`last` / `max`) | seconds |
| ZoneServer | `zoneserver_ticks_total` | Counter | none | ticks (frames) |
| ZoneServer | `zoneserver_tick_duration_seconds` | Gauge | stat (`last` / `max`) | seconds |
| ZoneServer | `zoneserver_interest_refresh_duration_seconds`, `zoneserver_interest_pairs` | Gauge | none | seconds / pairs |
| ZoneServer | `zoneserver_ghost_broadcast_duration_seconds`, `zoneserver_ghost_entities` | Gauge | type (`player` / `npc`) | seconds / entities |
| ZoneServer | `zoneserver_physics_casts_total` | Counter | type (`capsule` / `sphere` / `ray` / `check`) | queries |
| ZoneServer | `zoneserver_gateway_packets_total`, `zoneserver_gateway_bytes_total` | Counter | none | packets / bytes |
| ZoneServer | `zoneserver_connected_gateways`, `zoneserver_active_players`, `zoneserver_active_npcs` | Gauge | none | peers / entities |

`direction` is `in` or `out`; `socket` is `client` or `zone`; `channel` is the LiteNetLib channel number. `gateway_control_packets_total` adds `packet_type=typeof(T).Name` for control-packet traffic, but deliberately does not cross it with `channel`. One distinct packet type has a theoretical maximum of four series (2 directions × 2 sockets). The current Gateway has 39 inbound registrations and a known inbound/outbound union of approximately 68 packet types, but direction-specific lazy caches materialize only two socket series for each type-direction combination that is actually registered or used. Consequently the metric has no additional channel multiplier. The existing `gateway_packets_total` and `gateway_packet_bytes_total` retain their original low-cardinality labels and remain the source for whole-traffic packet and byte totals. Auth operation labels are `login` / `register` and SQLite labels are `insert` / `select` / `update`; outcomes are `success` / `failure` / `rate_limited` / `error`. `rate_limited` is split out from `failure` because a request rejected by the login/register rate limiter never reaches PBKDF2 or SQLite: lumping the two together both hides a credential-stuffing burst inside the ordinary failure rate and drags the failure-path duration histogram down towards zero. `auth_operation_duration_seconds` buckets run to 5s (…, 1.0, 1.5, 2.5, 5.0) so that the §7 login SLO of 1.5s is representable — with a 1.0s top bucket `histogram_quantile` saturates at 1.0 and can never report a violation. `error` is recorded from a `try`/`finally` around the whole RPC handler so an exception thrown from PBKDF2, SQLite, or the audit log (any point after the normal `success`/`failure` recording sites) is still counted exactly once, instead of silently dropping out of the operation count and duration histogram. `gateway_progress_commit_duration_seconds{outcome="write"}` only includes commits that actually wrote to SQLite; `outcome="noop"` covers commits where the dirty flag was set but the value was unchanged (or nothing was dirty), so a large share of fast no-ops can no longer dilute the write-path p99. `outcome="error"` covers commits that failed and rolled back; these are split out because a failed commit does not raise `SaveCount` (or raises it only for the users written before the exception), so without the split a slow failure would land in `noop` or `write` and misrepresent both.

Retransmits are still not measured, and an estimate was tried and rejected. LiteNetLib 2.1.4 exposes no retransmit counter, so `PacketsSent - (application-layer outbound packets)` was implemented as an approximation on the assumption that a retransmitted packet shows up in `PacketsSent` but not in the application counter. Measured, it does not work: the difference is *negative* and does not grow under injected loss (40 bots, zone socket: -36,735 without loss, -35,752 with 2% loss; client socket: -455 and -478). `PacketsSent` counts datagrams, and LiteNetLib merges several application sends into one datagram, so the merge term dominates any retransmit term. The gauge was removed rather than shipped, because a metric that reads -36,735 and does not respond to the thing it claims to measure is worse than an acknowledged gap. Measuring this needs instrumentation inside LiteNetLib's reliable channel, or a workload that isolates reliable traffic.

## §7 SLO mapping

| SLO | Metrics | Coverage |
|---|---|---|
| Gateway loop lag p99 | `gateway_loop_interval_seconds`; work duration is diagnostic | Covered |
| — | Note: the loop no longer sleeps a fixed 15ms. It polls every `GATEWAY_LOOP_SLEEP_MS` (default 1) and runs the sweeps and gauge updates on a 15ms cadence, so `gateway_loop_interval_seconds` is now the *poll* cadence (~2ms measured) and `gateway_loop_work_duration_seconds` covers a poll rather than a poll-plus-housekeeping. Values from before 2026-09-03 are not comparable with values after. | — |
| Gateway relay RTT p95/p99 | `gateway_gameplay_relay_duration_seconds` measures Gateway-side work only. Client-inclusive RTT (Client → Gateway → Zone → Gateway → Client) is measured by `backend/gateway/LoadTest`'s `RelayRtt` sample set and judged against the same p95/p99 thresholds during a load run. | Covered by load-test harness; not covered as a standing (always-on) metric |
| UDP packet loss | `gateway_litenetlib_packet_loss{socket="client"}` over `gateway_litenetlib_packets{direction="out",socket="client"}` (LiteNetLib cumulative counters). `backend/gateway/LoadTest` computes the §7 ratio from the delta between a step's start/end `/metrics` snapshots (`GatewayMetricsSnapshot.DeltaExact`), not from the raw cumulative gauges directly, so it reflects loss during that step's window rather than since process start. The denominator is packets *sent*, matching LiteNetLib 2.1.4's own `NetStatistics.PacketLossPercent` (`PacketLoss * 100 / PacketsSent`): `PacketLoss` is a send-side statistic, and retransmits are themselves counted in `PacketsSent`. The harness's own probe-echo loss is a *different*, application-level number (see below) and is not used for this SLO. | Covered by load-test harness |
| SQLite commit p99 | `gateway_progress_commit_duration_seconds{outcome="write"}` | Covered |
| Zone frame budget / visible pairs | `zoneserver_ticks_total`, `zoneserver_interest_pairs`; `zoneserver_frame_interval_seconds` is diagnostic only | Covered |
| — | Note: `zoneserver_tick_duration_seconds` wraps `NetManager.PollEvents` only, **not** the frame. Measured at 0.6μs with 20 moving bots on a real zone (2026-09-06), so comparing it with the 33.3ms budget can never fire. Judge the budget from the mean frame interval, `1 / rate(zoneserver_ticks_total[5m])`; the counter increases once per `Server.Update`. `zoneserver_frame_interval_seconds{stat="last"}` is one frame and naturally fluctuates around the 30FPS pacing boundary, while `stat="max"` is the never-reset worst frame since process start, so both are diagnostic rather than standing-alert inputs. | — |
| Auth login E2E p95 | `backend/gateway/LoadTest`'s `LoginLatency` sample set times the Login RPC only (Register is timed separately as `RegisterLatency` and excluded from this SLO, since it only runs once per bot and isn't part of steady-state login traffic). Server-side `auth_operation_duration_seconds{operation="login"}` remains handler-only and is not what's judged against this SLO. | Covered by load-test harness; not covered as a standing (always-on) metric |
| ZoneManager GetZone p99 | `zonemanager_getzone_duration_seconds` | Covered |
| Zone transfer success & duration | `gateway_zone_transfers_total`, `gateway_zone_transfer_duration_seconds` (and harness `LoadTransferTracker`) | Covered |
| Disconnect & Recovery | `gateway_disconnects_total`, `gateway_session_recovery_attempts_total`, `gateway_session_recovery_duration_seconds` | Covered |
| CPU throttling / availability | `container_cpu_cfs_throttled_periods_total` / `container_cpu_cfs_periods_total` (cAdvisor) | Covered (Infrastructure) |

Note: `backend/gateway/LoadTest` also tracks an application-level probe-echo loss ratio (`StepResult.ApplicationProbeLossRatio`, computed per-step by `LoadTestMeasurement.ComputeWindowedProbeLossRatio`). The probe uses the movement-snapshot channel's `Unreliable` delivery so it measures the end-to-end tradeoff directly: avoiding retransmission and ordered waiting permits missing samples. The harness therefore always reports probe loss beside relay RTT, and excludes probe loss from SLO judgement only while `--net-loss` or `--net-latency-ms` intentionally impairs the path. It remains separate from the §7 LiteNetLib UDP packet loss SLO, which is still judged during impairment runs.

## ZoneServer implementation (completed)

Implemented using the recommended lightweight in-process HTTP `/metrics` listener (`ZoneServerMetricsHttpServer.cs`), backed by a thread-safe lock-free collector (`ZoneServerMetrics.cs`).
Metrics are updated via `Interlocked` / `Volatile` primitives from the main Unity game loop without adding allocation or lock contention:
- **Tick timing**: Measured in `Server.cs:Update()` around `base.Update()` via `Stopwatch.GetTimestamp()`.
- **Interest calculation**: Measured in `GatewayConnector.cs:RefreshAllInterests()` along with active visible pair count.
- **Ghost entity broadcast**: Measured in `GhostEntitySystem.cs:BroadcastOwnedEntities()`, tracking duration and player/NPC entity counts.
- **Physics casts**: Counted in `PlayerMovement.cs` (`CapsuleCast` and `CheckCapsule`).
- **Gateway egress**: Counted in `GatewayConnector.cs:SendTargetedPayload` and `SendTargetedMovementSnapshot`.
- **Metrics port**: Configured via command-line argument `-metricsPort <port>`, environment variable `ZONESERVER_METRICS_PORT`, or default `listenPort + 1000`. Can be disabled via `-metricsDisabled` or `ZONESERVER_METRICS_DISABLED=true`. Responds to `GET /metrics` (Prometheus 0.0.4 text format) and `GET /healthz`.

## Infrastructure metrics (TODO #7 implementation)

Implemented for the P0 measurement items in `performance-cost-investigation_20260901.md` §8.1 item 4 ("Infrastructure: Pod CPU/memory/GC, CPU throttling, network receive/transmit, PVC read/write/latency, UDP socket drop") and §7 SLOs.

### Architecture & Metric Sources

| Area | Collector / Exporter | Key Series | Purpose |
|---|---|---|---|
| Pod CPU & CFS Throttling | cAdvisor (kubelet embedded) | `container_cpu_usage_seconds_total`, `container_cpu_cfs_throttled_periods_total`, `container_cpu_cfs_periods_total` | Tracks CPU consumption and quota throttling ratio. Throttling spikes directly cause game tick drops and relay lag. |
| Pod Memory | cAdvisor & kube-state-metrics | `container_memory_working_set_bytes`, `kube_pod_container_resource_limits{resource="memory"}` | Evaluates working set against cgroup memory limits to prevent sudden OOMKill termination. |
| Pod Network I/O | cAdvisor | `container_network_receive_bytes_total`, `container_network_transmit_bytes_total` | Measures per-Pod ingress/egress network bandwidth. |
| PVC Storage Capacity | kubelet volume manager | `kubelet_volume_stats_available_bytes`, `kubelet_volume_stats_capacity_bytes` | Evaluates disk free space for SQLite PVCs (`auth.db`, `gateway.db`). |
| Node Disk Latency | node-exporter | `node_disk_read_time_seconds_total`, `node_disk_write_time_seconds_total`, `node_disk_writes_completed_total` | Measures storage I/O completion latency for detecting storage saturation that delays SQLite fsync. |
| UDP Socket Drops | node-exporter (`--collector.netstat`) | `node_netstat_Udp_RcvbufErrors`, `node_netstat_Udp_InErrors`, `node_netstat_Udp_InDatagrams` | Tracks kernel UDP receive buffer overflow (`SO_RCVBUF`) on Gateway (port 9050) and ZoneServer (port 10000). |
| .NET GC & Runtime | prometheus-net | `dotnet_gc_collection_count_total`, `dotnet_total_memory_bytes`, `process_cpu_seconds_total` | Built-in .NET runtime metrics exposed by Auth, Gateway, and ZoneManager `/metrics`. |
| ZoneServer Scraping | Prometheus Operator `PodMonitor` | `zoneserver_*` | Directly scrapes Agones GameServer Pods (`port: metrics`, 11000/TCP) via `deploy/k8s/servicemonitors.yaml`. |

### §7 SLO and Alert PromQL Reference Table

| Target | SLO / Alert Condition | PromQL Query | Rationale / Threshold Basis |
|---|---|---|---|
| 共通 | CPU throttling比率 1%未満 | `(sum by (namespace, pod, container) (rate(container_cpu_cfs_throttled_periods_total{container!="", container!="POD"}[5m])) / sum by (namespace, pod, container) (rate(container_cpu_cfs_periods_total{container!="", container!="POD"}[5m]))) * 100 > 1` | `performance-cost-investigation_20260901.md` §7. Throttling induces tail latency in tick processing and packet forwarding. |
| 共通 | Pod メモリ使用率 > 90% | `(container_memory_working_set_bytes{container!="", container!="POD"} / on (namespace, pod, container) group_left kube_pod_container_resource_limits{resource="memory"}) * 100 > 90` | cgroup working set hitting 100% triggers instant kernel OOMKill. 90% provides early warning to intervene. |
| PVC | 残容量 < 15% (warning) | `(kubelet_volume_stats_available_bytes / kubelet_volume_stats_capacity_bytes) * 100 < 15` | Auth and Gateway persist user progress and accounts in SQLite on PVC. Disk exhaustion leads to corruption and write failures. |
| PVC | 残容量 < 5% (critical) | `(kubelet_volume_stats_available_bytes / kubelet_volume_stats_capacity_bytes) * 100 < 5` | Critical threshold for imminent capacity exhaustion. |
| Disk | 書き込み完了レイテンシ > 50ms | `(rate(node_disk_write_time_seconds_total[5m]) / rate(node_disk_writes_completed_total[5m])) > 0.05` | 暫定 (Provisional). Storage I/O stalls cause SQLite WAL checkpoint and commit delays (`gateway_progress_commit_duration_seconds`). |
| UDP | 受信バッファドロップ率 > 0 (RcvbufErrors) | `rate(node_netstat_Udp_RcvbufErrors[5m]) > 0` | 暫定 (Provisional). Indicates kernel socket receive buffer overflow before user-space packet read, causing immediate packet loss on Gateway 9050 or ZoneServer 10000. |
| UDP | 入力エラー率 > 0 (InErrors) | `rate(node_netstat_Udp_InErrors[5m]) > 0` | Detects UDP receive errors reported by the kernel. |
| Gateway | loop lag p99 20ms未満 | `histogram_quantile(0.99, sum by (le) (rate(gateway_loop_interval_seconds_bucket[5m]))) > 0.020` | `performance-cost-investigation_20260901.md` §7. Loop poll interval p99 exceeding 20ms degrades packet relay responsiveness. |
| ZoneServer | 5分平均フレーム間隔 > 35.0ms（30FPS予算 + 5%許容） | `1 / rate(zoneserver_ticks_total[5m]) > 0.035` | The tick counter increases once per frame, so its rate is the effective FPS and its reciprocal is the mean frame interval. This avoids both the never-reset `stat="max"` and the pacing noise of one `stat="last"` sample; 35.0ms is equivalent to approximately 28.6FPS. |
| Progress | 進行データ保存失敗 > 0 | `sum(increase(progress_save_failures_total[5m])) > 0`（アラート `ProgressSaveFailures`） | `docs/operations-runbook.md` §4. ProgressServer の保存トランザクションが失敗しロールバックされた。旧 `gateway_progress_save_failures_total` は Legacy 専用。 |
| 共通 | コンテナ起動不能 | `kube_pod_container_status_waiting_reason{reason=~"CreateContainerConfigError|CreateContainerError|CrashLoopBackOff|ImagePullBackOff|ErrImagePull|InvalidImageName"} > 0` | Detects containers that have never started, which cannot be found from a restart counter. |
| 共通 | Pod CrashLooping (再起動頻発) | `increase(kube_pod_container_status_restarts_total[10m]) >= 3` | `docs/operations-runbook.md` §4. Pod restarted 3+ times in 10 minutes. |

### Manifests

- **PrometheusRule**: Defined in [`deploy/k8s/monitoring/prometheus-rules.yaml`](file:///p:/UnityProjects/SeamlessMMO/deploy/k8s/monitoring/prometheus-rules.yaml) (`release: kube-prom`).
- **ZoneServer PodMonitor**: Defined in [`deploy/k8s/servicemonitors.yaml`](file:///p:/UnityProjects/SeamlessMMO/deploy/k8s/servicemonitors.yaml) (`release: kube-prom`, matching `app: seamless-zoneserver`).
- **ZoneServer Port Declaration**: Configured in [`deploy/agones/fleet-zoneserver.yaml`](file:///p:/UnityProjects/SeamlessMMO/deploy/agones/fleet-zoneserver.yaml) (`containerPort: 11000`, `name: metrics`, `protocol: TCP`).
- **Grafana Dashboard**: Expanded in [`deploy/k8s/monitoring/grafana-dashboard.yaml`](file:///p:/UnityProjects/SeamlessMMO/deploy/k8s/monitoring/grafana-dashboard.yaml) with panels 7-16 covering CPU, throttling, memory, PVC, disk latency, UDP buffer drops, Pod network, ZoneServer ticks, and .NET GC.
