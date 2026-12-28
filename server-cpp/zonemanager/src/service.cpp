#include <seamless/zonemanager/service.hpp>
#include <seamless/common/grpc_web.hpp>
#include <seamless/common/log.hpp>
#include "gateway.pb.h"
#include "zone.pb.h"
#include <boost/json.hpp>
#include <arpa/inet.h>
#include <algorithm>
#include <cmath>
#include <ctime>
#include <iomanip>
#include <sstream>

namespace seamless::zonemanager {
namespace gw = ::gateway::zone_manager::v1;
namespace zn = ::zone::zone_manager::v1;
namespace json = boost::json;
namespace http = common::http;
using common::GrpcContext;
using common::GrpcStatus;


namespace {
constexpr auto gw_path = "/gateway.zone_manager.v1.GatewayAndZoneManager/";
constexpr auto zn_path = "/zone.zone_manager.v1.ZoneAndZoneManager/";
const std::vector<double> buckets{0.001, 0.0025, 0.005, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 1.0};

std::optional<std::string_view> header(const http::fields& fields, const char* name) {
    const auto value = fields.find(name);
    if (value == fields.end()) return {};
    return value->value();
}

std::optional<Fence> fence(const http::fields& fields) {
    const auto owner = header(fields, "ownership-fencing-token");
    const auto version = header(fields, "zone-query-version");
    if (!owner && !version) return Fence{};
    const auto a = owner ? decimal(*owner).value_or(0) : 0;
    const auto b = version ? decimal(*version).value_or(0) : 0;
    if (!a || !b) return {};
    return Fence{a, b};
}

std::string peer_ip(const GrpcContext& context) {
    return context.connection ? context.connection->remote_address.to_string() : "";
}

std::optional<std::string> advertised_ip(std::string address) {
    boost::system::error_code error;
    if (address.starts_with('[') && address.ends_with(']')) address = address.substr(1, address.size() - 2);
    const auto parsed = boost::asio::ip::make_address(address, error);
    if (!error) {
        if (parsed.is_v6() && parsed.to_v6().is_v4_mapped())
            return boost::asio::ip::make_address_v4(boost::asio::ip::v4_mapped, parsed.to_v6()).to_string();
        return parsed.to_string();
    }
    // IPAddress.TryParse also accepts shortened, octal and hex IPv4 notation.
    in_addr legacy{};
    char output[INET_ADDRSTRLEN];
    if (address.find_first_of(" \t\r\n") == std::string::npos &&
        address.find('\0') == std::string::npos &&
        inet_aton(address.c_str(), &legacy) && inet_ntop(AF_INET, &legacy, output, sizeof(output))) return output;
    return {};
}

bool ghost(const Zone& zone, Number now) {
    return zone.expiry > now && zone.runtime_id && *zone.runtime_id >= 1 && *zone.runtime_id <= 255;
}

std::string utc_string(Number now) {
    const auto seconds = static_cast<std::time_t>(now / 1000);
    std::tm time{};
    gmtime_r(&seconds, &time);
    std::ostringstream result;
    result << std::put_time(&time, "%FT%T") << '.' << std::setw(3) << std::setfill('0') << now % 1000 << 'Z';
    return result.str();
}

common::HttpResponse json_reply(json::object body, http::status status = http::status::ok) {
    return common::response(status, json::serialize(body), "application/json; charset=utf-8");
}

template <class Request, class Reply, class Callback>
void route_rpc(common::HttpServer& server, std::string path, Callback callback) {
    common::register_grpc_unary<Request, Reply>(server, std::move(path),
        [callback = std::move(callback)](const Request& request, Reply& reply, GrpcContext& context) {
            callback(request, reply, context);
            return GrpcStatus{};
        }, {}, common::GrpcReceiveOptions{4 * 1024 * 1024});
}

void log(std::string text) { common::plain_log("INFO", text); }

std::string_view status_name(Status status) {
    constexpr std::string_view names[] = {"Committed", "DuplicateZoneId", "DuplicateEndpoint", "DuplicateRuntimeZoneId",
        "NotFound", "Stale", "NoCandidate", "LineageMismatch", "GenerationOverflow", "Invalid"};
    return names[static_cast<unsigned>(status)];
}
}

Service::Service(Registry& registry, Redis* redis, bool require_runtime, common::RandomSource random, Clock clock)
    : registry_(registry), redis_(redis), require_runtime_(require_runtime), random_(std::move(random)), clock_(std::move(clock)),
      observed_zones_(std::make_shared<const std::vector<Zone>>()),
      zone_names_(metrics_.gauge("zonemanager_zones_total", "Distinct online zone names.")),
      servers_(metrics_.gauge("zonemanager_zone_servers_total", "Online registered zone servers.")),
      players_(metrics_.gauge("zonemanager_players_total", "Total players across online zones.")),
      registered_(metrics_.gauge("zonemanager_registered_zones", "Registered zone server entries, including expired entries before cleanup.")),
      heartbeats_(metrics_.counter("zonemanager_heartbeats_total", "Received zone heartbeat updates.")),
      expired_(metrics_.counter("zonemanager_expired_zones_total", "Zone registry entries removed after heartbeat expiry.")),
      query_duration_(metrics_.histogram("zonemanager_getzone_duration_seconds", "GetZone request duration.", buckets)),
      query_wait_(metrics_.histogram("zonemanager_global_lock_wait_duration_seconds", "Wait time to acquire the GetZone global assignment lock.", buckets)) {
    if (redis_) {
        redis_operations_ = metrics_.gauge("zonemanager_redis_operations_total",
            "Cumulative Redis multiplexer operations, including registry, lease and monitoring reads; not network bytes.");
        redis_connected_ = metrics_.gauge("zonemanager_redis_connected", "Whether the Redis multiplexer currently has a connection.");
    }
}

std::string Service::new_id() const {
    auto id = common::make_guid(random_);
    if (!id) throw std::runtime_error("Could not generate zone identity");
    std::erase(*id, '-');
    return *id;
}

void Service::sweep() {
    const auto count = registry_.sweep();
    if (count > 0) {
        expired_.add(count);
        log("Expired zones removed: count=" + std::to_string(count));
    }
}

void Service::refresh_metrics() {
    if (redis_)
        observed_zones_.store(std::make_shared<const std::vector<Zone>>(registry_.snapshot().zones));
}

void Service::routes(common::HttpServer& server) {
    route_rpc<zn::RegisterRequest, zn::RegisterReply>(server, std::string(zn_path) + "Register",
        [this](const zn::RegisterRequest& request, zn::RegisterReply& reply, const GrpcContext& ctx) {
            auto ip = peer_ip(ctx);
            auto source = "peer";
            if (request.has_advertise_host() && !blank(request.advertise_host())) {
                auto parsed = advertised_ip(request.advertise_host());
                if (!parsed) {
                    log("Zone registration rejected: advertise_host is not a valid IP address: '" +
                        common::sanitize(request.advertise_host()) + "'.");
                    return;
                }
                ip = *parsed;
                source = "advertised";
            }
            if (require_runtime_ && !request.has_runtime_zone_id()) {
                log("Zone registration rejected: runtime ZoneId is required for multi-Gateway topology.");
                return;
            }
            Zone zone{};
            zone.id = new_id();
            zone.name = request.zone_name();
            zone.port = request.port();
            zone.ip = ip;
            zone.generation = 1;
            if (request.has_runtime_zone_id()) zone.runtime_id = request.runtime_zone_id();
            else {
                std::uint64_t random{};
                if (!random_(std::span(reinterpret_cast<unsigned char*>(&random), sizeof(random))))
                    throw std::runtime_error("Could not generate zone generation");
                zone.generation = 1 + static_cast<Number>(random % (maximum_generation - 1));
            }
            std::optional<Resume> resume;
            if (zone.runtime_id && request.has_resume_zone_id() && request.has_resume_zone_generation())
                resume = Resume{request.resume_zone_id(), request.resume_zone_generation()};
            const auto result = registry_.register_zone(zone, online_ttl, zone.runtime_id.has_value(), resume);
            if (result.status != Status::committed || !result.zone) return;
            const auto& registered = *result.zone;
            if (resume) {
                const bool kept = registered.id == resume->id && registered.generation == resume->generation;
                log(std::string(kept ? "Zone registration resumed its generation: " : "Zone registration could not resume: ") +
                    "name=" + common::sanitize(zone.name) + ", requested=" + std::to_string(resume->generation) +
                    ", generation=" + std::to_string(registered.generation));
            }
            log("Zone registered: name=" + common::sanitize(zone.name) + ", runtime=" +
                (zone.runtime_id ? std::to_string(*zone.runtime_id) : "legacy") +
                ", " + ip + ":" + std::to_string(zone.port) + " (id: " + registered.id + ", source=" + source + ")");
            reply.set_success(true);
            reply.set_zone_id(registered.id);
            reply.set_zone_generation(registered.generation);
        });
    route_rpc<zn::UpdateStatusRequest, zn::UpdateStatusReply>(server, std::string(zn_path) + "UpdateStatus",
        [this](const zn::UpdateStatusRequest& request, zn::UpdateStatusReply& reply, const GrpcContext& ctx) {
            heartbeats_.add();
            if (request.active_session_ids_size() > 0) {
                std::set<std::string> sessions;
                for (const auto& id : request.active_session_ids()) if (!blank(id)) sessions.insert(id);
                if (request.active_session_ids_size() != request.player_count() ||
                    sessions.size() != static_cast<std::size_t>(request.active_session_ids_size())) {
                    log("UpdateStatus: active session snapshot is inconsistent with player-count.");
                    return;
                }
            }
            const auto id = header(ctx.metadata, "zone-id").value_or("");
            const auto ip = peer_ip(ctx);
            std::optional<Zone> zone;
            if (!id.empty()) {
                // An expired entry of the same generation is revived rather than forcing a re-registration:
                // the zone is evidently alive, its heartbeats only failed to land (storage or network stall).
                zone = registry_.get_retained(std::string(id));
                if (zone && (zone->runtime_id || request.zone_generation() > 0) &&
                    zone->generation != request.zone_generation()) zone.reset();
            } else {
                auto snapshot = registry_.snapshot();
                const auto found = std::ranges::find_if(snapshot.zones, [&](const auto& entry) {
                    return !entry.runtime_id && entry.ip == ip;
                });
                if (found != snapshot.zones.end()) zone = *found;
            }
            const bool expired = zone && zone->expiry <= clock_();
            const auto accepted = zone && registry_.heartbeat(zone->id, zone->generation,
                request.snapshot_sequence(), request.player_count(), online_ttl).status == Status::committed;
            reply.set_accepted(accepted);
            if (accepted && expired)
                log("UpdateStatus revived an expired zone (zone-id='" + common::sanitize(id) + "', generation=" +
                    std::to_string(zone->generation) + ").");
            if (!accepted)
                log("UpdateStatus rejected (zone-id='" + common::sanitize(id) + "', generation=" +
                    std::to_string(request.zone_generation()) + ", ip=" + ip + "). Re-registration required.");
        });
    route_rpc<gw::GetZoneRequest, gw::GetZoneReply>(server, std::string(gw_path) + "GetZone",
        [this](const gw::GetZoneRequest& request, gw::GetZoneReply& reply, const GrpcContext& ctx) {
            const auto start = std::chrono::steady_clock::now();
            struct Observation {
                const common::Metrics::Metric& wait;
                const common::Metrics::Metric& duration;
                std::chrono::steady_clock::time_point start;
                ~Observation() {
                    wait.observe(0);
                    duration.observe(std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count());
                }
            } observation{query_wait_, query_duration_, start};
            const auto parsed = fence(ctx.metadata);
            if (!parsed) {
                log("GetZone rejected: invalid query fence metadata.");
                return;
            }
            Query query{};
            query.session = header(ctx.metadata, "session-id").value_or("");
            if (blank(query.session)) query.session = new_id();
            query.fence = *parsed;
            query.preferred = request.preferred_zone_name();
            query.excluded = request.excluded_zone_name();
            const auto [begin, end] = ctx.metadata.equal_range("excluded-zone-id");
            for (auto it = begin; it != end; ++it)
                if (!blank(it->value())) query.excluded_ids.emplace(it->value());
            const auto result = registry_.select(query);
            if (result.status != Status::committed || !result.zone) {
                log("GetZone found no candidate: result=" + std::string(status_name(result.status)) +
                    ", preferred=" + common::sanitize(query.preferred) + ".");
                return;
            }
            reply.set_found(true);
            auto* info = reply.mutable_zone();
            info->set_zone_id(result.zone->id);
            info->set_zone_name(result.zone->name);
            info->set_ip(result.zone->ip);
            info->set_port(result.zone->port);
        });
    route_rpc<gw::ReleaseZoneRequest, gw::ReleaseZoneReply>(server, std::string(gw_path) + "ReleaseZone",
        [this](const gw::ReleaseZoneRequest& request, gw::ReleaseZoneReply& reply, const GrpcContext& ctx) {
            if (blank(request.session_id())) return;
            auto parsed = fence(ctx.metadata);
            if (!parsed) return;
            if (parsed->version == 0) {
                const auto current = registry_.reservation(request.session_id());
                if (!current) return;
                parsed = current->fence;
            }
            reply.set_released(registry_.release(request.session_id(), *parsed) ? 1 : 0);
        });
    route_rpc<gw::RuntimeZoneTopologyRequest, gw::RuntimeZoneTopologyReply>(server,
        std::string(gw_path) + "GetRuntimeZoneTopology",
        [this](const gw::RuntimeZoneTopologyRequest&, gw::RuntimeZoneTopologyReply& reply, const GrpcContext&) {
            auto data = registry_.snapshot();
            std::ranges::sort(data.zones, [](const auto& left, const auto& right) {
                return std::tie(left.runtime_id, left.id) < std::tie(right.runtime_id, right.id);
            });
            const auto now = clock_();
            for (const auto& zone : data.zones) {
                if (!ghost(zone, now)) continue;
                auto* info = reply.add_zones();
                info->set_manager_zone_id(zone.id);
                info->set_runtime_zone_id(*zone.runtime_id);
                info->set_generation(zone.generation);
                info->set_zone_name(zone.name);
                info->set_ip(zone.ip);
                info->set_port(zone.port);
                info->set_expires_unix_time_ms(zone.expiry);
            }
        });
    const common::HttpRouteOptions health_route{{}, true, {}};
    server.route_with_options(http::verb::get, "/", [](const auto&, const auto&) {
        return common::response(http::status::ok, "ZoneManagerServer gRPC is running.", "text/plain; charset=utf-8");
    }, health_route);
    server.route_with_options(http::verb::get, "/metrics", [this](const auto&, const auto&) {
        const auto zones = redis_ ? observed_zones_.load()
            : std::make_shared<const std::vector<Zone>>(registry_.snapshot().zones);
        std::set<std::string> names;
        Number total = 0, online = 0;
        const auto now = clock_();
        for (const auto& zone : *zones) {
            if (zone.expiry <= now) continue;
            names.insert(zone.name);
            total += zone.players;
            ++online;
        }
        zone_names_.set(static_cast<double>(names.size()));
        servers_.set(static_cast<double>(online));
        players_.set(static_cast<double>(total));
        registered_.set(static_cast<double>(zones->size()));
        if (redis_) {
            redis_operations_->set(static_cast<double>(redis_->operations()));
            redis_connected_->set(redis_->connected() ? 1 : 0);
        }
        return common::response(http::status::ok, metrics_.render() + common::render_process_metrics(), "text/plain; version=0.0.4; charset=utf-8");
    }, health_route);
    server.route(http::verb::get, "/api/zones", [this](const auto&, const auto&) {
        sweep();
        const auto data = registry_.snapshot();
        const auto now = clock_();
        struct Group { json::array entries; Number players{}; };
        std::map<std::string, Group> groups;
        Number players = 0;
        for (const auto& zone : data.zones) {
            auto& group = groups[zone.name];
            group.players += zone.players;
            players += zone.players;
            group.entries.emplace_back(json::object{
                {"zoneId", zone.id}, {"zoneName", zone.name}, {"ip", zone.ip}, {"port", zone.port},
                {"runtimeZoneId", zone.runtime_id ? json::value(*zone.runtime_id) : json::value(nullptr)},
                {"distributedGhostEligible", ghost(zone, now)}, {"playerCount", zone.players}, {"draining", zone.draining},
                {"expiresInSec", std::nearbyint(static_cast<double>(zone.expiry - now) / 100.0) / 10.0}});
        }
        json::array zones;
        for (auto& [name, group] : groups)
            zones.emplace_back(json::object{{"zoneName", name}, {"serverCount", group.entries.size()},
                {"playerCount", group.players}, {"servers", std::move(group.entries)}});
        return json_reply({{"generatedAtUtc", utc_string(now)}, {"zoneCount", zones.size()},
            {"serverCount", data.zones.size()}, {"totalPlayers", players}, {"zones", std::move(zones)}});
    });
    for (bool enabled : {true, false}) {
        server.route(http::verb::post, enabled ? "/api/zones/{id}/drain" : "/api/zones/{id}/undrain",
            [this, enabled](const auto&, const common::PathParameters& params) {
                const auto& id = params.at("id");
                const auto entry = registry_.get(id);
                if (entry) {
                    const auto result = registry_.drain(id, entry->generation, entry->revision, enabled);
                    if (result.status == Status::stale)
                        return json_reply({{"ok", false}, {"zoneId", id}, {"error", "zone changed; retry"}}, http::status::conflict);
                    if (result.zone) {
                        const auto& zone = *result.zone;
                        log(std::string(enabled ? "Zone drain requested: name=" : "Zone drain cancelled: name=") +
                            common::sanitize(zone.name) + ", " + zone.ip + ":" + std::to_string(zone.port) + " (id: " + id + ")");
                        return json_reply({{"ok", true}, {"zoneId", id}, {"zoneName", entry->name}, {"draining", enabled}});
                    }
                }
                return json_reply({{"ok", false}, {"zoneId", id}, {"error", "unknown zone id"}}, http::status::not_found);
            });
    }
    server.route(http::verb::get, "/api/zones/{id}/drain", [this](const auto&, const common::PathParameters& params) {
        const auto& id = params.at("id");
        const auto zone = registry_.get(id);
        if (!zone) return json_reply({{"zoneId", id}, {"error", "unknown zone id"}}, http::status::not_found);
        return json_reply({{"zoneId", id}, {"zoneName", zone->name}, {"draining", zone->draining},
            {"playerCount", zone->players}, {"online", zone->expiry > clock_()}});
    });
}
}
