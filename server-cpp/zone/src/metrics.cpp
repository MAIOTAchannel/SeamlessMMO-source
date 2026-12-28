#include <algorithm>
#include <iomanip>
#include <seamless/common/metrics.hpp>
#include <seamless/zone/metrics.hpp>
#include <seamless/zone/outbox_retirement_diagnostics.hpp>
#include <sstream>
namespace seamless::zone {
ZoneMetrics::ZoneMetrics()
    : families_{
          {"zoneserver_ticks_total", "counter", "Total number of server ticks executed.", {""}},
          {"zoneserver_frame_interval_seconds",
           "gauge",
           "Wall time between consecutive frames. This is the 30FPS budget figure; "
           "zoneserver_tick_duration_seconds is network polling only. stat=max is the worst frame since "
           "process start and is never reset, so a single startup hitch keeps it above budget forever - "
           "alert on stat=last instead.",
           {"{stat=\"last\"}", "{stat=\"max\"}"}},
          {"zoneserver_tick_duration_seconds",
           "gauge",
           "Duration of NetManager.PollEvents only. Not the frame time - use "
           "zoneserver_frame_interval_seconds for the 30FPS budget.",
           {"{stat=\"last\"}", "{stat=\"max\"}"}},
          {"zoneserver_frame_phase_seconds_total",
           "counter",
           "Cumulative time spent in each phase of the frame. Take the difference across a window and divide "
           "by the frames in that window (zoneserver_ticks_total) to get the per-frame cost of a phase. "
           "Phases do not nest, so the frame time they do not account for is the difference against "
           "zoneserver_frame_interval_seconds.",
           {"{phase=\"poll\"}", "{phase=\"movement_input\"}", "{phase=\"movement_publish\"}",
            "{phase=\"interest\"}", "{phase=\"vitals\"}", "{phase=\"ghost\"}", "{phase=\"npc\"}",
            "{phase=\"send_flush\"}", "{phase=\"simulate\"}"}},
          {"zoneserver_frame_span_seconds_total",
           "counter",
           "Cumulative time spent inside a region of the frame. Unlike the phases these DO contain the "
           "phases, so never add the two together: a span minus the phases inside it is MonoBehaviour work "
           "with no timer on it, and the frame interval minus the spans is Unity's own physics step, engine "
           "work and 30FPS wait.",
           {"{span=\"update_to_lateupdate\"}", "{span=\"fixedupdate\"}", "{span=\"update\"}",
            "{span=\"between_update_and_lateupdate\"}", "{span=\"lateupdate\"}"}},
          {"zoneserver_gc_heap_bytes", "gauge", "Managed heap in use, from GC.GetTotalMemory.", {""}},
          {"zoneserver_gc_collections_total",
           "counter",
           "Garbage collections since process start.",
           {"{generation=\"0\"}"}},
          {"zoneserver_interest_refresh_duration_seconds",
           "gauge",
           "Duration of interest calculation in seconds.",
           {""}},
          {"zoneserver_interest_pairs", "gauge", "Total number of visible entity pairs evaluated.", {""}},
          {"zoneserver_ghost_broadcast_duration_seconds",
           "gauge",
           "Duration of ghost entity broadcast in seconds.",
           {""}},
          {"zoneserver_ghost_entities",
           "gauge",
           "Number of owned entities being broadcast as ghosts.",
           {"{type=\"player\"}", "{type=\"npc\"}"}},
          {"zoneserver_physics_casts_total",
           "counter",
           "Total number of physics queries executed.",
           {"{type=\"capsule\"}", "{type=\"sphere\"}", "{type=\"ray\"}", "{type=\"check\"}"}},
          {"zoneserver_gateway_packets_total", "counter", "Total packets sent to Gateways.", {""}},
          {"zoneserver_gateway_bytes_total", "counter", "Total bytes sent to Gateways.", {""}},
          {"zoneserver_connected_gateways", "gauge", "Number of connected Gateway peers.", {""}},
          {"zoneserver_active_players", "gauge", "Number of active player sessions in this zone.", {""}},
          {"zoneserver_active_npcs", "gauge", "Number of active NPC entities in this zone.", {""}},
          {"zoneserver_zone_event_assemblies",
           "gauge",
           "Current and peak bounded channel-3 fragment assemblies.",
           {"{state=\"current\"}", "{state=\"peak\"}"}},
          {"zoneserver_zone_event_assembly_bytes",
           "gauge",
           "Current and peak reserved channel-3 assembly bytes.",
           {"{state=\"current\"}", "{state=\"peak\"}"}},
          {"zoneserver_zone_event_reorder_bytes",
           "gauge",
           "Current and peak reserved channel-3 reorder-window bytes.",
           {"{state=\"current\"}", "{state=\"peak\"}"}},
          {"zoneserver_zone_event_rejects",
           "gauge",
           "Channel-3 policy rejects since this Zone process started.",
           {""}},
          {"zoneserver_zone_event_expiries",
           "gauge",
           "Channel-3 fragment expiries since this Zone process started.",
           {""}},
      } {}
void ZoneMetrics::set(std::string key, double value) {
    std::lock_guard lock(mutex_);
    values_[std::move(key)] = value;
}
void ZoneMetrics::add(std::string key, double value) {
    std::lock_guard lock(mutex_);
    values_[std::move(key)] += value;
}
void ZoneMetrics::publish_retirement(std::optional<std::array<int, 16>> stages, std::size_t leaves,
                                     std::size_t receipts) {
    std::lock_guard lock(mutex_);
    ++sequence_;
    stages_ = stages;
    leaves_ = leaves;
    receipts_ = receipts;
    published_ = std::chrono::steady_clock::now();
}
std::string ZoneMetrics::render() const {
    std::lock_guard lock(mutex_);
    std::ostringstream text;
    text << std::setprecision(9);
    const auto sample = [&](const std::string &key) {
        auto it = values_.find(key);
        text << key << ' ' << (it == values_.end() ? 0. : it->second) << '\n';
    };
    for (const auto &family : families_) {
        text << "# HELP " << family.name << ' ' << family.help << '\n';
        text << "# TYPE " << family.name << ' ' << family.kind << '\n';
        for (const auto &suffix : family.suffixes)
            sample(family.name + suffix);
    }
    auto events = SourceRetirementDiagnostics::snapshot();
    for (std::size_t i = 0; i < events.size(); ++i)
        text << "zoneserver_source_retire_events_total{event=\"" << source_retirement_event_labels[i]
             << "\"} " << events[i] << '\n';
    text << "zoneserver_source_retire_schema 1\n";
    text << "zoneserver_source_retire_snapshot_available " << int(stages_.has_value()) << '\n';
    if (stages_) {
        static constexpr std::array labels{"Legacy",
                                           "LifecycleRecordedDeferred",
                                           "LifecycleRecordedPending",
                                           "LifecycleRecordedDurable",
                                           "RetirementAcceptedDeferred",
                                           "RetirementAcceptedPending",
                                           "RetirementAcceptedDurable",
                                           "PhysicalPending",
                                           "PhysicalDurable",
                                           "ReceiptReadyDeferred",
                                           "ReceiptReadyPending",
                                           "ReceiptReadyDurable",
                                           "ConfirmedDeferred",
                                           "ConfirmedPending",
                                           "ConfirmedDurable",
                                           "RecoveryRequired"};
        text << "zoneserver_source_retire_snapshot_sequence " << sequence_ << '\n';
        text << "zoneserver_source_retire_snapshot_age_seconds "
             << std::chrono::duration<double>(std::chrono::steady_clock::now() - published_).count() << '\n';
        for (std::size_t i = 0; i < labels.size(); ++i)
            text << "zoneserver_source_retire_obligations{stage=\"" << labels[i] << "\"} " << (*stages_)[i]
                 << '\n';
        text << "zoneserver_source_retire_local_leaves " << leaves_ << '\n';
        text << "zoneserver_source_retire_receipt_retries " << receipts_ << '\n';
    }
    return text.str();
}
unsigned short ZoneMetrics::listen(unsigned short port) {
    common::HttpServerOptions options;
    options.address = "0.0.0.0";
    options.port = port;
    auto http = std::make_unique<common::HttpServer>(options);
    http->use([this](const common::HttpRequest& request) -> std::optional<common::HttpResponse> {
        const std::string_view target(request.target().data(), request.target().size());
        const auto path = target.substr(0, target.find('?'));
        const auto matches = [path](std::string_view expected) {
            return std::ranges::equal(path, expected, [](char received, char lower) {
                if (received >= 'A' && received <= 'Z') received += 'a' - 'A';
                return received == lower;
            });
        };
        if (matches("/metrics"))
            return common::response(common::http::status::ok, render() + common::render_process_metrics(), "text/plain; version=0.0.4; charset=utf-8");
        if (path == "/" || matches("/healthz"))
            return common::response(common::http::status::ok, "OK\n", "text/plain; charset=utf-8");
        return common::response(common::http::status::not_found);
    });
    const auto actual_port = http->start();
    server_ = std::move(http);
    return actual_port;
}
ZoneMetrics::~ZoneMetrics() {
    if (server_) {
        server_->stop();
        server_->wait_for_handlers();
    }
}
} // namespace seamless::zone
