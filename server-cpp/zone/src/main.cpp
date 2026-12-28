#include <cmath>
#include <fstream>
#include <iostream>
#include <seamless/common/crypto.hpp>
#include <seamless/common/log.hpp>
#include <seamless/common/shutdown.hpp>
#include <seamless/zone/admin_world.hpp>
#include <seamless/zone/admin_objects.hpp>
#include <seamless/zone/agones.hpp>
#include <seamless/zone/drain.hpp>
#include <seamless/zone/enemy_field.hpp>
#include <seamless/zone/guardian_outbox.hpp>
#include <seamless/zone/metrics.hpp>
#include <seamless/zone/movement_batcher.hpp>
#include <seamless/zone/npc_director.hpp>
#include <seamless/zone/outbox_gather_permit.hpp>
#include <seamless/zone/outbox_normal_close.hpp>
#include <seamless/zone/outbox_recovery_transport.hpp>
#include <seamless/zone/outbox_runtime_host.hpp>
#include <seamless/zone/outbox_source_retirement.hpp>
#include <seamless/zone/outbox_transfer_catalog.hpp>
#include <seamless/zone/outbox_transfer_drain.hpp>
#include <seamless/zone/projectile.hpp>
#include <seamless/zone/registration.hpp>
#include <seamless/zone/send_queue_gateway.hpp>
#include <seamless/zone/skill_combat.hpp>
#include <seamless/zone/visibility_settings.hpp>
#include <seamless/zone/world_origin.hpp>
#include <seamless/zone/world_scene.hpp>
#include <seamless/zone/zone_loop.hpp>
#include <strings.h>
#include <thread>
#include <seamless/zone/prefab_movement.hpp>
#include <seamless/zone/host_outbox_probe.hpp>
#include <seamless/zone/connector_settings.hpp>
#include <seamless/zone/throttled_log.hpp>
#include <unistd.h>

namespace seamless::zone {
namespace {
using Steady = std::chrono::steady_clock;
using namespace std::chrono_literals;
std::string env(const char *name) {
    const char *value = std::getenv(name);
    return value ? value : "";
}
struct Args {
    std::span<char *> args;
    bool has(const char *name) const {
        return std::any_of(args.begin(), args.end(), [name](auto v) { return strcasecmp(v, name) == 0; });
    }
    std::string get(const char *name, std::string fallback = {}) const {
        for (std::size_t i = 0; i + 1 < args.size(); ++i)
            if (strcasecmp(args[i], name) == 0)
                return args[i + 1];
        return fallback;
    }
};
std::int64_t number(std::string_view input, std::int64_t fallback) {
    const auto begin = input.find_first_not_of(" \r\t\n");
    if (begin == input.npos)
        return fallback;
    input = input.substr(begin, input.find_last_not_of(" \r\t\n") - begin + 1);
    if (input.starts_with('+')) {
        input.remove_prefix(1);
        if (input.starts_with('-')) return fallback;
    }
    std::int64_t value{};
    const auto end = input.data() + input.size();
    const auto [stop, ec] = std::from_chars(input.data(), end, value);
    return ec == std::errc{} && stop == end ? value : fallback;
}
std::string trimmed(std::string value) {
    auto first = value.find_first_not_of(" \t\r\n");
    if (first == value.npos)
        return {};
    return value.substr(first, value.find_last_not_of(" \t\r\n") - first + 1);
}
std::string setting(Args args, const char *flag, const char *variable, std::string fallback) {
    auto value = trimmed(args.get(flag));
    if (value.empty())
        value = trimmed(env(variable));
    return value.empty() ? fallback : value;
}
int signed_integer(std::string_view text, int fallback) {
    const auto n = number(text, INT64_MIN);
    return std::in_range<int>(n) ? static_cast<int>(n) : fallback;
}
std::int64_t utc_ticks() {
    return 621355968000000000LL +
           std::chrono::duration_cast<std::chrono::duration<std::int64_t, std::ratio<1, 10000000>>>(
               std::chrono::system_clock::now().time_since_epoch())
               .count();
}
std::int64_t unix_ms() { return (utc_ticks() - 621355968000000000LL) / 10000; }
Vec3 vec(const boost::json::value &v) {
    const auto &a = v.as_array();
    return {a.at(0).to_number<float>(), a.at(1).to_number<float>(), a.at(2).to_number<float>()};
}
// C# counts these four query entry points in movement, AI, spawning and projectiles.
class MeasuredPhysics final : public PhysicsQueries {
  public:
    explicit MeasuredPhysics(const PhysicsQueries &queries) : queries_(queries) {}
    mutable std::array<std::uint64_t, 4> casts{};
    std::optional<Hit> ray(Vec3 o, Vec3 d, float length, QueryFilter f) const override {
        ++casts[2];
        return queries_.ray(o, d, length, f);
    }
    std::optional<Hit> sweep(Capsule c, Vec3 d, float length, QueryFilter f) const override {
        ++casts[0];
        return queries_.sweep(c, d, length, f);
    }
    bool overlaps(Capsule c, QueryFilter f) const override {
        ++casts[3];
        return queries_.overlaps(c, f);
    }
    std::size_t sphere_hits(Vec3 o, float r, Vec3 d, float length, QueryFilter f,
                            std::span<Hit> out) const override {
        ++casts[1];
        return queries_.sphere_hits(o, r, d, length, f, out);
    }
    std::size_t oriented_box_overlaps(Vec3 o, Vec3 h, Quat r, QueryFilter f,
                                      std::span<ShapeId> out) const override {
        return queries_.oriented_box_overlaps(o, h, r, f, out);
    }

  private:
    const PhysicsQueries &queries_;
};
template<class Packet>
Packet guardian_packet(const GuardianAction& a, float now) {
    Packet p;
    p.entity_id = a.entity.value;
    p.boot_lifecycle_id = a.boot;
    p.spawn_generation = a.generation;
    p.action_id = a.action_id;
    p.server_started_at = a.started;
    p.origin_x = a.origin.x; p.origin_y = a.origin.y; p.origin_z = a.origin.z;
    p.direction_x = a.direction.x; p.direction_y = a.direction.y; p.direction_z = a.direction.z;
    p.range = a.range; p.half_angle_degrees = a.half_angle;
    if constexpr (requires { p.server_releases_at; }) {
        p.server_releases_at = a.planned_release;
        p.duration_seconds = a.duration;
        p.remaining_seconds = a.remaining;
    } else {
        p.server_planned_release_at = a.planned_release;
    }
    if constexpr (requires { p.is_active; }) p.is_active = true;
    if constexpr (requires { p.server_released_at; }) p.server_released_at = now;
    if constexpr (requires { p.server_cancelled_at; }) {
        p.server_cancelled_at = now;
        p.reason = "Interrupted";
    }
    return p;
}
std::vector<ZoneBoundary> load_boundaries(const world_pack &pack, std::string_view guid) {
    std::vector<ZoneBoundary> result;
    for (const auto &[id, node] : pack.nodes) {
        if (node.scope != guid || !node.active_in_hierarchy)
            continue;
        for (const auto &script : node.properties.at("scripts").as_array()) {
            if (script.at("type").as_string() != "ZoneBoundaryTrigger" || !script.at("enabled").as_bool())
                continue;
            auto shape = std::ranges::find(node.shapes, "BoxCollider", &world_shape::type);
            if (shape == node.shapes.end())
                continue;
            ZoneBoundary boundary;
            const auto &fields = script.at("fields");
            boundary.target = fields.at("targetZoneName").as_string();
            boundary.allow_npcs = fields.at("allowNpcTransfer").as_bool();
            auto &box = boundary.box;
            box.min_exit = fields.at("minExitDistance").to_number<float>();
            box.direction = vec(fields.at("transferExitDirection"));
            box.center = vec(shape->dimensions.at("center"));
            box.size = vec(shape->dimensions.at("size"));
            const auto &m = node.matrix;
            Vec3 x{m[0], m[4], m[8]}, y{m[1], m[5], m[9]}, z{m[2], m[6], m[10]}, t{m[3], m[7], m[11]};
            box.lossy_scale = {magnitude(x), magnitude(y), magnitude(z)};
            box.rotation = look_rotation(z, y);
            for (int row = 0; row < 4; ++row)
                for (int col = 0; col < 4; ++col)
                    box.local_to_world.columns[4 * col + row] = m[4 * row + col];
            const float determinant = dot(x, cross(y, z));
            if (determinant != 0) {
                auto a = cross(y, z) / determinant, b = cross(z, x) / determinant,
                     c = cross(x, y) / determinant;
                box.world_to_local.columns = {a.x, b.x, c.x, 0, a.y,        b.y,        c.y,        0,
                                              a.z, b.z, c.z, 0, -dot(a, t), -dot(b, t), -dot(c, t), 1};
            }
            result.push_back(std::move(boundary));
        }
    }
    return result;
}
// Management writes ISO 8601 DateTimeOffset values to the shared full-targets file.
class FullTargets {
  public:
    explicit FullTargets(std::filesystem::path path)
        : path_(std::move(path)), server_(common::resolve_server_id("zoneserver", {"POD_NAME"})) {}
    bool empty() const { return targets_.empty(); }
    bool active(const std::string &user, std::int64_t now) const {
        auto it = targets_.find(user);
        return it != targets_.end() && it->second > now;
    }
    void poll(std::int64_t now) {
        if (now < next_)
            return;
        next_ = now + 50000000;
        std::error_code ec;
        const bool exists = std::filesystem::exists(path_, ec);
        if (ec)
            return;
        std::map<std::string, std::int64_t> updated;
        if (exists) {
            auto write = std::filesystem::last_write_time(path_, ec);
            if (ec)
                return;
            auto bytes = std::filesystem::file_size(path_, ec);
            if (ec || (length_ == bytes && write == modified_))
                return;
            std::ifstream input(path_, std::ios::binary);
            if (!input)
                return;
            std::string data{std::istreambuf_iterator<char>(input), {}};
            std::string_view raw(data);
            if (raw.starts_with("\xef\xbb\xbf"))
                raw.remove_prefix(3);
            boost::system::error_code parse_error;
            auto json = boost::json::parse(raw, parse_error);
            if (parse_error || !json.is_object())
                return;
            const auto *values = json.as_object().if_contains("targets");
            if (values && values->is_array())
                for (const auto &row : values->as_array()) {
                    if (updated.size() >= 10)
                        break;
                    if (!row.is_object())
                        continue;
                    auto user = row.as_object().if_contains("playerId"),
                         expires = row.as_object().if_contains("expiresAtUtc");
                    if (!user || !user->is_string() || !expires || !expires->is_string())
                        continue;
                    auto name = trimmed(std::string(user->as_string()));
                    auto time = timestamp(std::string(expires->as_string()));
                    if (!name.empty() && time && *time > now)
                        updated[name] = std::min<std::int64_t>(*time, now + 864000000000LL);
                }
            length_ = bytes;
            modified_ = write;
        } else
            length_.reset();
        if (targets_ == updated)
            return;
        boost::json::array added, removed;
        for (const auto &[user, expiry] : updated)
            if (!targets_.contains(user))
                added.emplace_back(user);
        for (const auto &[user, expiry] : targets_)
            if (!updated.contains(user))
                removed.emplace_back(user);
        targets_ = std::move(updated);
        common::StructuredEvent event;
        event.source = "zoneserver";
        event.server_id = server_;
        event.event = "management.full_targets_changed";
        event.outcome = "applied";
        event.extra = {{"activeCount", targets_.size()},
                       {"addedCount", added.size()},
                       {"removedCount", removed.size()},
                       {"addedPlayers", std::move(added)},
                       {"removedPlayers", std::move(removed)}};
        common::write_event(event);
    }
    void position(const MovementEmission &value) const {
        common::StructuredEvent event;
        event.level = "full";
        event.source = "zoneserver";
        event.server_id = server_;
        event.event = "Zone.TickPosition";
        event.outcome = "sampled";
        event.session_id = value.session_id;
        event.player_id = value.player_id;
        auto p = value.position, v = value.velocity;
        event.extra = {{"entityId", value.entity},
                       {"x", p.x},
                       {"y", p.y},
                       {"z", p.z},
                       {"vx", v.x},
                       {"vy", v.y},
                       {"vz", v.z}};
        common::write_event(event);
    }

  private:
    static std::optional<std::int64_t> timestamp(std::string text) {
        std::tm calendar{};
        char *end = strptime(text.c_str(), "%Y-%m-%dT%H:%M:%S", &calendar);
        if (!end)
            return {};
        std::int64_t fraction = 0;
        if (*end == '.') {
            ++end;
            int digits = 0;
            while (*end >= '0' && *end <= '9') {
                if (digits < 7)
                    fraction = fraction * 10 + (*end - '0');
                ++digits;
                ++end;
            }
            if (!digits)
                return {};
            while (digits++ < 7)
                fraction *= 10;
        }
        long offset = 0;
        if (*end == 'Z' || *end == 'z')
            ++end;
        else if (*end) {
            std::tm zone{};
            end = strptime(end, "%z", &zone);
            if (!end)
                return {};
            offset = zone.tm_gmtoff;
        }
        if (*end)
            return {};
        return (static_cast<std::int64_t>(timegm(&calendar)) - offset) * 10000000 + 621355968000000000LL +
               fraction;
    }
    std::filesystem::path path_;
    std::string server_;
    std::map<std::string, std::int64_t> targets_;
    std::optional<std::uintmax_t> length_;
    std::filesystem::file_time_type modified_;
    std::int64_t next_{};
};
struct Outbox {
    std::unique_ptr<LeaseClient> leases;
    std::unique_ptr<PlacementOutboxRuntime> runtime;
    std::unique_ptr<OutboxLifecycleRegistry> lifecycle;
    std::unique_ptr<DurableAdmissionCoordinator> admission;
    std::unique_ptr<PlacementGatherPermitRegistry> gather;
    std::unique_ptr<PlacementNormalCloseCoordinator> close;
    std::unique_ptr<OutboxEventSender> sender;
    std::unique_ptr<PlacementSourceRetirementCoordinator> retirement;
    std::unique_ptr<PlacementTransferDrainCoordinator> transfer;
    std::unique_ptr<PlacementRecoveryTransportCoordinator> recovery;
    std::unique_ptr<OutboxRuntimeHost> host;
    void compose(GatewayHooks &hooks, int placements, int peers, GatewaySession *&gateway,
                 const std::string &connection_key, const std::string &secret, const ConnectorSettings& connector) {
        auto root = env("ZONE_OUTBOX_STORAGE_ROOT"), address = env("ZONE_OUTBOX_LEASE_ADDRESS");
        auto active = env("ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"),
             recover = env("ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL");
        auto encoded = env("ZONE_TRANSFER_HANDOFF_SECRET");
        std::array<std::string_view, 4> existing{connection_key, secret, active, recover};
        auto key = gameshared::decode_handoff_secret(encoded);
        auto catalog = load_transfer_skill_catalog(env("SKILL_CATALOG_PATH"));
        auto count = connector.limit("zoneOutboxMaximumPendingEvents", number(env("ZONE_OUTBOX_MAX_PENDING_EVENTS"), 0));
        auto bytes = connector.limit("zoneOutboxMaximumPendingPayloadBytes", number(env("ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES"), 0));
        auto age = connector.limit("zoneOutboxMaximumOldestAgeSeconds", number(env("ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS"), 0));
        auto journal = connector.limit("zoneOutboxMaximumJournalBytes", number(env("ZONE_OUTBOX_MAX_JOURNAL_BYTES"), 0));
        if (root.empty() || address.empty() || active.empty() || recover.empty() || !key || !catalog ||
            !gameshared::valid_remote_handoff_secret(encoded, existing) || count <= 0 || count > INT32_MAX ||
            bytes <= 0 || age <= 0 || age > INT32_MAX || journal <= 0)
            throw std::runtime_error("invalid outbox settings");
        const auto threads_setting = env("ZONE_PERSISTENCE_WORKER_THREADS");
        const auto threads = number(threads_setting, threads_setting.empty() ? 4 : 0);
        if (threads < 1 || threads > 16)
            throw std::runtime_error("ZONE_PERSISTENCE_WORKER_THREADS must be between 1 and 16");
        probe_outbox_storage(root);
        leases = std::make_unique<LeaseClient>(address, active, recover, 3s);
        auto acquire = [this](const auto &id, LeaseMode mode) {
            return journal_authority(leases->acquire(id, mode), id);
        };
        runtime = std::make_unique<PlacementOutboxRuntime>(
            root, JournalLimits{int(count), bytes, age * 10000000, journal}, placements,
            3 * std::size_t(placements) + 1,
            [acquire](const auto &id) { return acquire(id, LeaseMode::active); },
            std::chrono::steady_clock::now, std::nullopt, nullptr, std::size_t(threads));
        runtime->enable_lease_keepalive();
        lifecycle = std::make_unique<OutboxLifecycleRegistry>(placements);
        admission = std::make_unique<DurableAdmissionCoordinator>(*runtime, *lifecycle, placements, *key,
                                                                  *catalog, utc_ticks);
        gather = std::make_unique<PlacementGatherPermitRegistry>(*runtime, *lifecycle, placements, unix_ms);
        close = std::make_unique<PlacementNormalCloseCoordinator>(*runtime, *lifecycle, placements);
        recovery = std::make_unique<PlacementRecoveryTransportCoordinator>(
            *runtime,
            PlacementRecoveryTransportCoordinator::Options{root, std::size_t(placements),
                                                           29130ULL * std::uint64_t(placements)},
            [acquire](const auto &id) { return acquire(id, LeaseMode::recovery); });
        OutboxEventSender::Transport transport{
            [&gateway](const auto &c) { return gateway && gateway->event_transport().capacity(c); },
            [&gateway](const auto &c, const auto &p) {
                return gateway && gateway->event_transport().send(c, p);
            }};
        sender = std::make_unique<OutboxEventSender>(*runtime, *lifecycle, std::move(transport),
                                                     OutboxEventSender::packet_validation(), peers, unix_ms,
                                                     [] { return common::make_guid().value(); });
        retirement = std::make_unique<PlacementSourceRetirementCoordinator>(*runtime, *lifecycle, *gather,
                                                                            sender.get(), placements);
        transfer =
            std::make_unique<PlacementTransferDrainCoordinator>(*runtime, *lifecycle, *key, placements);
        host = std::make_unique<OutboxRuntimeHost>(
            *runtime, *lifecycle,
            OutboxRuntimeHost::Coordinators{admission.get(), gather.get(), close.get(), retirement.get(),
                                            transfer.get(), recovery.get(), sender.get()});
        hooks.transfers = std::make_shared<TransferControl>(*admission, placements, *key, *catalog);
        hooks.maximum_active_placements = std::size_t(placements);
        hooks.admission = admission.get();
        hooks.gather = gather.get();
        hooks.normal_close = close.get();
        hooks.retirement = retirement.get();
        hooks.drain = transfer.get();
        hooks.recovery = recovery.get();
        hooks.lifecycle = lifecycle.get();
    }
};
int run(Args args) {
    common::ShutdownSignal stop;
    const std::filesystem::path pack_root = args.get("-worldPack", env("ZONE_WORLD_PACK"));
    auto pack = load_pack(pack_root);
    auto zone_name = args.get("-zoneName", "StarterTown");
    const auto &scenes = pack.manifest.at("scenes").as_array();
    auto zone_scene = std::find_if(scenes.begin(), scenes.end(), [&](const auto &v) {
        return v.at("logicalZone").as_string() == zone_name;
    });
    if (zone_scene == scenes.end())
        throw std::runtime_error("logical zone absent from world pack");
    const std::string guid(zone_scene->at("guid").as_string());
    const int fallback = zone_scene->at("defaultId").to_number<int>();
    const int cli_id = signed_integer(args.get("-zoneIntId"), INT_MIN);
    const int zone_id =
        std::clamp(cli_id == INT_MIN ? signed_integer(env("ZONE_INT_ID"), fallback) : cli_id, 0, 255);
    auto &origins = zone_scene->at("origin").as_array();
    WorldOrigin origin{
        parse_origin(args.get("-zoneOriginX", env("ZONE_ORIGIN_X")), origins.at(0).to_number<double>()),
        parse_origin(args.get("-zoneOriginY", env("ZONE_ORIGIN_Y")), origins.at(1).to_number<double>()),
        parse_origin(args.get("-zoneOriginZ", env("ZONE_ORIGIN_Z")), origins.at(2).to_number<double>())};
    if (!translate_scene_roots({}, origin) ||
        ((origin.x || origin.y || origin.z) && zone_scene->at("bakedNavMesh").as_bool()))
        throw std::runtime_error("unsupported scene origin");
    Vec3 translation{-float(origin.x), -float(origin.y), -float(origin.z)};
    // load_pack already expresses node matrices and connector respawn fields relative to
    // the authored origin. Only command-line origin overrides require another translation.
    const Vec3 pack_offset = vec(zone_scene->at("origin")) + translation;
    for (auto &[connection_key, node] : pack.nodes)
        if (node.scope == guid) {
            node.matrix[3] += pack_offset.x;
            node.matrix[7] += pack_offset.y;
            node.matrix[11] += pack_offset.z;
        }
    int scene_listen_port = 10000;
    std::string scene_connection_key = "SomeConnectionKey";
    const boost::json::object empty_fields;
    const auto* connector_fields = &empty_fields;
    for (const auto& [key, node] : pack.nodes)
        if (node.scope == guid && node.active_in_hierarchy) {
            for (const auto& script : node.properties.at("scripts").as_array()) {
                if (script.at("type") == "GatewayConnector")
                    connector_fields = &script.at("fields").as_object();
                else if (script.at("type") == "Server") {
                    if (const auto* configured_port = script.at("fields").as_object().if_contains("listenPort"))
                        scene_listen_port = configured_port->to_number<int>();
                    if (const auto* configured_key = script.at("fields").as_object().if_contains("connectionKey"))
                        scene_connection_key = configured_key->as_string();
                }
            }
        }
    const ConnectorSettings connector(*connector_fields);
    for (auto [flag, variable] : {std::pair{"zoneOutboxStorageRootConfigured", "ZONE_OUTBOX_STORAGE_ROOT"},
                                  std::pair{"zoneOutboxLeaseAddressConfigured", "ZONE_OUTBOX_LEASE_ADDRESS"}})
        if (connector.configured(flag) && env(variable).find_first_not_of(" \r\n\t") == std::string::npos)
            throw std::runtime_error(std::string(variable) + " is required by this scene");
    PhysxScene physics;
    AdminColliders admin_colliders(physics);
    MeasuredPhysics queries(physics);
    auto geometry = build_scene(pack, physics, guid);
    if (!geometry)
        throw std::runtime_error(geometry.error);
    MovementSystem movement;
    const auto &markers = zone_scene->at("markers").as_array();
    if (markers.size() == 1)
        movement.bake_spawn(vec(markers[0].at("position")), markers[0].at("threshold").to_number<float>(), 1,
                            true);
    movement.apply_coordinate_origin(translation);
    const auto port = signed_integer(args.get("-zonePort"), scene_listen_port);
    if (port <= 0 || port > 65535)
        throw std::runtime_error("invalid zone port");
    auto secret = setting(args, "-serverSecret", "GATEWAY_SERVER_SECRET", "SomeServerSecret");
    auto connection_key = setting(args, "-connectionKey", "GATEWAY_CONNECTION_KEY", scene_connection_key);
    for (auto [field, value] : {std::pair<std::string_view,std::string_view>{"connectionKey", connection_key},
                                {"serverSecret", secret}}) {
        if (value == "SomeConnectionKey" || value == "SomeServerSecret")
            std::cerr << field << " uses the repository development default. Override -connectionKey / -serverSecret "
                         "or GATEWAY_CONNECTION_KEY / GATEWAY_SERVER_SECRET.\n";
    }
    GatewayHooks hooks;
    GatewaySession *gateway{};
    Outbox outbox;
    lnl::Settings settings;
    // The gateway relays every client's input over this socket. With the 8,192 default a one
    // second zone tick stall at 400 clients x 20 Hz fills the backlog. Past the limit the
    // transport drops data before acknowledging it and the gateway retransmits; the peer stays
    // connected. Worst case about 100 MiB of pooled buffers against the 1 GiB pod limit.
    settings.max_receive_events = 65536;
    auto placements = env("ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"),
         peers = env("ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS");
    settings.channels_count = 3;
    const bool requires_admission =
        connector.has_limits() || !placements.empty() || !peers.empty() ||
        !env("ZONE_OUTBOX_STORAGE_ROOT").empty() || !env("ZONE_OUTBOX_LEASE_ADDRESS").empty() ||
        !env("ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL").empty() || !env("ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL").empty();
    if (requires_admission) {
        auto cap = resolve_event_capacity(placements, peers, connector.read("zoneOutboxMaximumActivePlacements", 0));
        hooks.event_channel = std::make_shared<ZoneEventChannel>(cap);
        settings.channels_count = 4;
        settings.channel_three_policy = hooks.event_channel;
        settings.mtu_override = gameshared::BoundedEventChannelCapacity::fixed_mtu;
        try {
            outbox.compose(hooks, cap.maximum_active_placements, cap.maximum_current_peers, gateway,
                           connection_key, secret, connector);
        } catch (const std::exception &) {
            std::cerr << "Remote admission configuration unavailable\n";
        }
    }
    auto event_policy = hooks.event_channel;
    lnl::NetManager manager(settings);
    if (!manager.start(static_cast<std::uint16_t>(port), false))
        throw std::runtime_error("cannot bind UDP");
    ZoneMetrics metrics;
    if (!args.has("-metricsDisabled") &&
        strcasecmp(env("ZONESERVER_METRICS_DISABLED").c_str(), "true") != 0) {
        const auto mp = signed_integer(env("ZONESERVER_METRICS_PORT"), signed_integer(args.get("-metricsPort"), port + 1000));
        try {
            if (mp < 1 || mp > 65535)
                throw std::runtime_error("port");
            metrics.listen(static_cast<std::uint16_t>(mp));
        } catch (const std::exception &) {
            std::cerr << "Metrics listener unavailable\n";
        }
    }
    wire::ZoneRegister4Packet registration;
    registration.zone_name = zone_name;
    registration.zone_id = zone_id;
    registration.server_secret = secret;
    registration.boot_lifecycle_id = common::make_guid().value();
    std::erase(registration.boot_lifecycle_id, '-');
    registration.coordinate_protocol_version = 1;
    registration.origin_x = origin.x;
    registration.origin_y = origin.y;
    registration.origin_z = origin.z;
    auto address = args.get("-zoneManagerAddress", env("ZONEMANAGER_ADDRESS"));
    if (address.empty())
        address = "http://localhost:7060";
    Registration registrar(address, zone_name, int(port), zone_id,
                           args.get("-zoneAdvertiseHost", env("ZONE_ADVERTISE_HOST")));
    Agones agones(env("AGONES_SDK_HTTP_PORT"));
    std::error_code executable_error;
    auto executable=std::filesystem::read_symlink("/proc/self/exe",executable_error);
    if(executable_error)executable=std::filesystem::absolute(args.args.front());
    const auto admin_path=args.get("-adminWorld",(executable.parent_path()/"StreamingAssets/AdminWorld/world.json").string());
    AdminWorldRuntime admin(admin_path);
    hooks.admin_client_scene = [&] { return admin.client_scene(); };
    auto config_home = env("XDG_CONFIG_HOME");
    if (config_home.empty())
        config_home = (std::filesystem::path(env("HOME")) / ".config").string();
    GuardianOutbox guardian(guardian_outbox_path(std::filesystem::path(config_home) / "unity3d" /
                                                     "DefaultCompany" / "SeamlessServer",
                                                 zone_name, std::to_string(zone_id)));
    hooks.guardian_outbox = &guardian;
    hooks.guardian_instance_key = std::to_string(zone_id);
    hooks.ghost_source_instance = [&]() -> std::optional<std::string> {
        if (registrar.id().empty())
            return {};
        return registrar.id();
    };
    Drain drain(address);
    InterestGrid grid;
    connector.apply(grid);
    EntityRegistry entities;
    entities.configure_zone(zone_id);
    std::map<int, std::unique_ptr<PlayerMovement>> players;
    std::map<int, SceneRegistration> shapes;
    std::vector<std::function<void()>> completions;
    FrameTime frame;
    CombatSystem combat;
    SkillCombat skills;
    EnemyField enemies;
    bool has_scene_spawner = false;
    std::vector<EnemyPlacement> scene_spawners;
    std::optional<std::string> layout;
    std::string connector_layout, marker_layout;
    Vec3 respawn_position = Vec3{0, 1.5f, 0} + translation;
    int player_max_health = 100;
    float respawn_delay = 3.f;
    for (const auto &[key, node] : pack.nodes)
        if (node.scope == guid && node.active_in_hierarchy) {
            for (const auto &script : node.properties.at("scripts").as_array()) {
                const auto &fields = script.at("fields").as_object();
                const auto type = script.at("type").as_string();
                if (type == "EnemySpawner") {
                    has_scene_spawner = true;
                    if (script.at("enabled").as_bool() && !fields.at("definition").is_null()) {
                        EnemyPlacement entry;
                        entry.definition_id = fields.at("definition").at("reference").as_string();
                        entry.label = node.properties.at("name").as_string();
                        auto& spawner = entry.spawner;
                        spawner.origin = {node.matrix[3], node.matrix[7], node.matrix[11]};
                        spawner.max_alive = fields.at("maxAlive").to_number<int>();
                        spawner.radius = fields.at("spawnRadius").to_number<float>();
                        spawner.initial_delay = fields.at("initialSpawnDelaySec").to_number<float>();
                        spawner.interval = fields.at("spawnIntervalSec").to_number<float>();
                        spawner.ground_mask = static_cast<std::uint32_t>(fields.at("groundMask").to_number<std::int32_t>());
                        spawner.respawn_delay = pack.assets.at(entry.definition_id).at("fields").at("respawnDelaySec").to_number<float>();
                        spawner.start(0.f);
                        scene_spawners.push_back(std::move(entry));
                    }
                }
                if (type == "GatewayConnector") {
                    if (auto p = fields.if_contains("playerRespawnPosition"))
                        respawn_position = vec(*p) + pack_offset;
                    if (auto p = fields.if_contains("playerRespawnDelaySec")) respawn_delay = p->to_number<float>();
                    if (auto p = fields.if_contains("playerMaxHealth"))
                        player_max_health = p->to_number<int>();
                    if (auto p = fields.if_contains("adventureWorldLayout"); p && !p->is_null())
                        connector_layout = p->at("reference").as_string();
                }
                if (type == "AdventureTrailNodeMarker" && marker_layout.empty()) {
                    if (auto p = fields.if_contains("layout"); p && !p->is_null())
                        marker_layout = p->at("reference").as_string();
                }
                if (type == "EnemyFieldDirector") {
                    const auto &assigned = script.at("fields").at("layout");
                    if (!assigned.is_null())
                        layout = std::string(assigned.at("reference").as_string());
                }
            }
        }
    const auto &adventure = connector_layout.empty() ? marker_layout : connector_layout;
    std::map<std::string, AdventureNode> adventure_nodes;
    if (!adventure.empty()) {
        const auto &fields = pack.assets.at(adventure).at("fields");
        std::map<std::string, int> zones;
        std::map<int, std::string> names;
        for (int i = 0; i < fields.at("zones.Array.size").to_number<int>(); ++i) {
            const auto prefix = "zones.Array.data[" + std::to_string(i) + "].";
            std::string name(fields.at(prefix + "zoneName").as_string());
            int id = fields.at(prefix + "zoneIntId").to_number<int>();
            zones.try_emplace(name, id);
            names.try_emplace(id, name);
        }
        registration.is_adventure_mode = names.contains(zone_id) && names.at(zone_id) == zone_name;
        for (int i = 0; i < fields.at("nodes.Array.size").to_number<int>(); ++i) {
            const auto prefix = "nodes.Array.data[" + std::to_string(i) + "].";
            auto zone = zones.find(std::string(fields.at(prefix + "zoneName").as_string()));
            adventure_nodes.try_emplace(std::string(fields.at(prefix + "nodeId").as_string()),
                AdventureNode{fields.at(prefix + "interactionKind").to_number<int>(),
                    zone == zones.end() ? -1 : zone->second, vec(fields.at(prefix + "worldPosition")),
                    fields.at(prefix + "radius").to_number<float>()});
        }
    }
    hooks.adventure_node = [&](const std::string &id) -> std::optional<AdventureNode> {
        auto it = adventure_nodes.find(id);
        if (it == adventure_nodes.end()) return {};
        return it->second;
    };
    auto configure_projectile = [](Projectile& arrow, const boost::json::object& fields) {
        arrow.speed = fields.at("speed").to_number<float>();
        arrow.remaining_lifetime = fields.at("lifetimeSec").to_number<float>();
        arrow.hit_mask = static_cast<std::uint32_t>(fields.at("hitMask").to_number<std::int32_t>());
    };
    auto boundaries = load_boundaries(pack, guid);
    VisibilitySet<std::string> suppressed;
    enemies.build(pack, layout, zone_id, {float(origin.x), float(origin.y), float(origin.z)});
    for (auto &placement : enemies.placements)
        placement.spawner.start(0);
    SeededRandom random(std::random_device{}());
    NpcDirector npcs;
    SendQueue send_queue;
    std::map<int, EntityHealth> health;
    std::map<int, PlayerCombatState> stats;
    std::map<int, int> reported;
    std::map<int, std::unique_ptr<EnemyBrain>> brains;
    std::map<int, Projectile> projectiles;
    std::map<int, EnemySpawner *> origin_spawners;
    std::map<int, std::pair<std::string, int>> enemy_rewards;
    std::map<int, std::string> npc_prefabs;
    std::vector<std::pair<int, float>> respawns;
    float next_vitals{};
    auto health_packet = [&](int e) {
        const auto &h = health.at(e);
        return encode_gameplay(wire::NetworkPackets::Combat::EntityHealthPacket{e, h.current, h.maximum});
    };
    GhostSystem streams(utc_ticks());
    std::map<int, int> admin_entities;
    std::map<int, wire::AdminObjectStatePacket> admin_poses;
    std::map<int, AdminPlacement> admin_placements;
    std::map<int, EnemyPlacement> admin_spawners;
    auto lookup = [&](int entity) -> std::optional<InterestActor> {
        if (auto pose = admin_poses.find(entity); pose != admin_poses.end() && !players.contains(entity)) {
            const auto &p = pose->second;
            return InterestActor{
                entity, VisibleKind::npc, {p.x, p.y, p.z}, p.prefab_id, {}, false};
        }
        auto found = players.find(entity);
        if (found == players.end()) {
            if (auto ghost = streams.display(entity))
                return InterestActor{
                    entity, VisibleKind::ghost, {ghost->x, ghost->y, ghost->z}, ghost->entity_type, {}};
            auto arrow = projectiles.find(entity);
            std::string prefab;
            if (arrow != projectiles.end() && gateway->entities().npcs.try_get_value(entity, prefab))
                return InterestActor{entity, VisibleKind::npc, arrow->second.position, prefab, {}, false};
            if (gateway->entities().npcs.try_get_value(entity, prefab))
                if (const auto* state = entities.find({entity}))
                    return InterestActor{entity, VisibleKind::npc, state->position, prefab, {}};
            return {};
        }
        const auto npc = npc_prefabs.find(entity);
        const bool is_npc = npc != npc_prefabs.end();
        const auto brain = brains.find(entity);
        const bool enemy = brain != brains.end();
        return InterestActor{entity,
                             is_npc ? VisibleKind::npc : VisibleKind::player,
                             found->second->position,
                             is_npc ? npc->second : "Entity/Player",
                             {},
                             !enemy || !brain->second->is_guardian(),
                             enemy ? brain->second->target.value : -1};
    };
    // Admin state, health and guardian telegraph, in that order, for actors that become visible.
    grid.spawn_snapshot_source = [&](const InterestActor &actor, std::vector<Payload> &out) {
        if (actor.kind == VisibleKind::ghost)
            return;
        if (auto pose = admin_poses.find(actor.id); pose != admin_poses.end())
            out.push_back(encode_gameplay(pose->second));
        if (!players.contains(actor.id))
            return;
        if (health.contains(actor.id))
            out.push_back(health_packet(actor.id));
        if (auto brain = brains.find(actor.id); brain != brains.end())
            if (auto action = brain->second->guardian.snapshot(frame.unscaled_time))
                out.push_back(encode_gameplay(
                    guardian_packet<wire::NetworkPackets::Combat::GuardianTelegraphSnapshotPacket>(*action, frame.unscaled_time)));
    };
    std::unique_ptr<GhostPresentation> ghosts;
    std::unique_ptr<GatewayInterest> interest;
    auto refresh = [&](float now) {
        const auto started = Steady::now();
        interest->refresh_interest(lookup, now);
        std::size_t pairs = 0;
        const auto &state = gateway->entities();
        for (const auto &[session_id, entity] : state.sessions)
            if (!state.prewarmed.contains(session_id))
                pairs += grid.visible_count(session_id);
        const auto seconds = std::chrono::duration<double>(Steady::now() - started).count();
        metrics.set("zoneserver_interest_refresh_duration_seconds", seconds);
        metrics.add("zoneserver_frame_phase_seconds_total{phase=\"interest\"}", seconds);
        metrics.set("zoneserver_interest_pairs", static_cast<double>(pairs));
        metrics.set("zoneserver_active_players", double(state.sessions.count()));
        metrics.set("zoneserver_active_npcs", double(state.npcs.count()));
        metrics.set("zoneserver_connected_gateways", double(gateway->visibility_gateway_peers().size()));
    };
    std::function<bool(EntityId, int, EntityId, CombatFaction, AttackOrigin)> damage_with_origin;
    auto audit_origin = [&](EntityId id) {
        const auto sid = gateway->exact_player_session(id.value);
        return AttackOrigin{id, sid && !gateway->entities().prewarmed.contains(*sid)
                                      ? gateway->player_user(*sid).value_or("") : ""};
    };
    auto damage = [&](EntityId target, int amount, EntityId from, CombatFaction side) {
        return damage_with_origin(target, amount, from, side, audit_origin(from));
    };
    auto setup_player_combat = [&](int e, const auto& join) {
        auto& h = health[e];
        h.faction = CombatFaction::player;
        h.initialize(join.max_health > 0 ? join.max_health : player_max_health, join.current_health);
        auto& state = stats[e];
        state.attack = std::max(1, join.attack);
        state.defense = std::max(0, join.flat_defense);
        state.max_health = h.maximum;
        h.filter = [&, e](int amount, EntityId attacker, CombatFaction) {
            const auto result = stats.at(e).incoming(amount, frame.unscaled_time);
            if (result.countered && attacker.value >= 0 && health.contains(attacker.value) &&
                health.at(attacker.value).current > 0)
                damage(attacker, result.reflected, {e}, CombatFaction::player);
            return result.health;
        };
        combat.register_health({e}, &h);
    };
    // before_announce runs after the player is registered and before the owner spawn is sent, so the
    // spawn packet carries the caught-up transfer position (GatewayConnector.cs sends it last).
    auto spawn = [&](const auto &join, Vec3 position, Vec3 velocity, bool prewarm, auto bind,
                     const std::function<void(int)> &before_announce = {}) -> std::optional<int> {
        const auto &session = join.session_id;
        auto allocated = entities.allocate();
        if (!allocated)
            return {};
        auto body = register_prefab(pack, physics, "Entity/Player", *allocated, {position, {}});
        if (!body || !bind(*allocated)) {
            if (body)
                remove_prefab(physics, body);
            entities.release(*allocated);
            return {};
        }
        auto mover = std::make_unique<PlayerMovement>(queries);
        mover->teleport(position);
        mover->set_velocity(velocity);
        mover->pause(prewarm);
        const auto &root = pack.nodes.at(pack.prefabs.at("Entity/Player"));
        mover->config = prefab_movement(root);
        if (!body.registered.empty())
            mover->config.filter.ignore = body.ids.at(body.registered.begin()->first);
        shapes.emplace(allocated->value, std::move(body));
        players.emplace(allocated->value, std::move(mover));
        const int e = allocated->value;
        setup_player_combat(e, join);
        if (prewarm)
            return e;
        if (before_announce)
            before_announce(e);
        ghosts->remove_session(session);
        auto actor = lookup(e).value();
        send_targeted(*gateway, grid.join(session, actor, health_packet(e)));
        refresh(frame.unscaled_time);
        return e;
    };
    hooks.spawn = [&](SpawnRequest req) {
        if (req.packet.is_zone_transfer)
            suppressed.add(req.packet.session_id);
        completions.push_back([&, req] {
            if (!gateway->current(req))
                return;
            int previous{};
            if (gateway->entities().prewarmed.contains(req.packet.session_id) &&
                gateway->entities().sessions.try_get_value(req.packet.session_id, previous) &&
                players.contains(previous)) {
                auto &mover = *players.at(previous);
                if (!req.packet.is_prewarm) setup_player_combat(previous, req.packet);
                mover.teleport(req.position);
                mover.set_velocity({req.packet.velocity_x, req.packet.velocity_y, req.packet.velocity_z});
                if (!req.packet.is_prewarm && req.packet.velocity_y <= 0.f) mover.snap(.5f);
                mover.pause(req.packet.is_prewarm);
                if (!req.packet.is_prewarm && gateway->bind_spawn(req, {previous})) {
                    ghosts->remove_session(req.packet.session_id);
                    send_targeted(*gateway, grid.join(req.packet.session_id, *lookup(previous),
                                                      health_packet(previous)));
                    refresh(frame.unscaled_time);
                    gateway->send_admin_scene(req.packet.session_id);
                }
                gateway->finish_legacy_spawn(req);
                return;
            }
            if (spawn(req.packet, req.position,
                  {req.packet.velocity_x, req.packet.velocity_y, req.packet.velocity_z},
                  req.packet.is_prewarm, [&](auto e) { return gateway->bind_spawn(req, e); })) {
                if (!req.packet.is_prewarm) gateway->send_admin_scene(req.packet.session_id);
                gateway->finish_legacy_spawn(req);
            }
        });
    };
    hooks.spawn_remote = [&](auto peer, auto join, Vec3 position) {
        completions.push_back([&, peer, join, position] {
            if (!spawn(join, position, {}, false,
                       [&](auto e) { return gateway->complete_spawn(peer, join, true, e); }))
                gateway->complete_spawn(peer, join, false);
        });
    };
    hooks.spawn_transfer = [&](TransferControl::TransferSpawn req) {
        completions.push_back([&, req] {
            auto e = spawn(
                req.join, req.position, req.velocity, false,
                [&](auto entity) { return gateway->complete_spawn(req.peer, req.join, true, entity); },
                [&](int entity) {
                    // Beyond GatewayConnector.cs: also catch up the one-way trip of the commit from
                    // the Gateway (half the round trip), which the C# elapsed time does not cover.
                    float transit = 0.f;
                    if (auto rtt = manager.rtt(req.peer); rtt && *rtt > 0)
                        transit = std::min(*rtt / 2000.f, 0.25f);
                    const float catch_up_now = frame.unscaled_time + transit;
                    req.catch_up(catch_up_now, [&](float x, float z, bool sprint, float dt) {
                        players.at(entity)->move(x, z, false, sprint, dt);
                    });
                    if (req.packet.has_input_state && std::isfinite(req.packet.input_x) &&
                        std::isfinite(req.packet.input_y))
                        movement.seed(entity,
                                      {req.packet.input_x, req.packet.input_y, req.packet.is_sprinting},
                                      frame.time);
                });
            if (!e)
                gateway->complete_spawn(req.peer, req.join, false);
        });
    };
    hooks.live_local_position = [&](EntityId e) -> std::optional<Vec3> {
        auto it = players.find(e.value);
        if (it == players.end() || !health.contains(e.value) || health.at(e.value).current <= 0)
            return {};
        return it->second->position;
    };
    hooks.fill_source_motion = [&](auto &packet, EntityId e) {
        auto it = players.find(e.value);
        if (it == players.end())
            return;
        // Beyond GatewayConnector.cs: this hook runs before the frame's movement step, so the live
        // state is one frame older than the position this zone publishes for the same frame. Step a
        // copy once so the destination continues from where the client last saw the player.
        PlayerMovement stepped = *it->second;
        if (frame.delta > 0.f && frame.delta <= 0.1f)
            stepped.update(frame.delta);
        const auto &m = stepped;
        // GatewayConnector.cs PopulateSourceTransferMotionState: without this flag the Gateway drops
        // the motion snapshot and the destination spawns from the stale admission-time join state.
        if (!std::isfinite(m.position.x) || !std::isfinite(m.position.y) || !std::isfinite(m.position.z) ||
            !std::isfinite(m.velocity.x) || !std::isfinite(m.velocity.y) || !std::isfinite(m.velocity.z))
            return;
        packet.has_motion_state = true;
        packet.spawn_x = m.position.x;
        packet.spawn_y = m.position.y;
        packet.spawn_z = m.position.z;
        packet.velocity_x = m.velocity.x;
        packet.velocity_y = m.velocity.y;
        packet.velocity_z = m.velocity.z;
        if (auto input = movement.tracked(e.value, frame.time)) {
            packet.has_input_state = true;
            packet.input_x = input->x;
            packet.input_y = input->z;
            packet.is_sprinting = input->sprint;
        }
    };
    hooks.before_normal_leave = [&](const std::string& sid) {
        for (int id : grid.visible_entities(sid))
            gateway->send_targeted(sid, encode_gameplay(wire::NetworkPackets::Entity::DespawnEntityPacket{id}));
    };
    hooks.destroy_player = [&](LeaveRequest req) {
        if (!req.entity)
            return;
        const auto e = req.entity->value;
        interest->leave(req.session_id, e);
        if (auto i = shapes.find(e); i != shapes.end()) {
            remove_prefab(physics, i->second);
            shapes.erase(i);
        }
        combat.unregister_health(*req.entity);
        if (stats.contains(e))
            skills.unregister_player(*req.entity, &stats.at(e));
        stats.erase(e);
        health.erase(e);
        reported.erase(e);
        players.erase(e);
        std::erase_if(respawns, [e](const auto& pending) { return pending.first == e; });
        entities.release(*req.entity, !req.is_zone_transfer);
    };
    auto living = [&](EntityId e) -> std::optional<Vec3> {
        if (auto h = health.find(e.value);
            h != health.end() && h->second.current > 0 && players.contains(e.value))
            return players.at(e.value)->position;
        return {};
    };
    struct EnemyTicket {
        PlacementEventTicket ticket;
        PlacementTuple tuple;
        gameshared::ZoneProgressEvent event;
        int killer;
        std::uint64_t generation;
    };
    std::map<int, EnemyTicket> enemy_tickets;
    auto reserve_enemy = [&](int e, const std::string &enemy, int killer,
                             CombatFaction faction) -> std::optional<HealthTicket> {
        if (!outbox.host || faction != CombatFaction::player || enemy.empty() || enemy_tickets.contains(e))
            return {};
        auto session = gateway->exact_player_session(killer);
        if (!session || gateway->entities().prewarmed.contains(*session))
            return {};
        auto tuple = outbox.lifecycle->session(*session);
        if (!tuple)
            return {};
        gameshared::ZoneProgressEvent event{gameshared::ZoneProgressEventKind::enemy_killed,
                                            {},
                                            tuple->user_id,
                                            tuple->session_epoch,
                                            tuple->placement_id,
                                            0,
                                            tuple->zone_id,
                                            {},
                                            enemy};
        auto ticket = outbox.runtime->try_reserve_event(event, utc_ticks());
        if (!ticket)
            return {};
        const auto generation = health.at(e).generation;
        enemy_tickets.emplace(e, EnemyTicket{ticket, *tuple, event, killer, generation});
        return HealthTicket{ticket.get(), generation};
    };
    auto report_enemy_reward = [&](const EnemyBrain::DeathReceipt& receipt) {
        const auto e = receipt.entity.value;
        const auto killer = receipt.killer.value;
        const auto& definition = receipt.definition_id;
        if (!receipt.report_reward || receipt.killer.value < 0)
            return;
        for (const auto &route : gateway->vitals_routes()) {
            if (route.entity != killer)
                continue;
            if (definition == "enemy_trail_guardian") {
                const auto user = gateway->player_user(route.session);
                if (!user || user->empty() || registrar.id().empty() ||
                    receipt.guardian_generation <= 0 || !guardian.operational())
                    return;
                const auto instance = std::to_string(zone_id);
                const auto now = unix_ms();
                try {
                    guardian.append({zone_name, instance, zone_name + ":" + instance, registrar.id(),
                                     *user, e, receipt.guardian_generation, killer},
                                    now);
                    gateway->retry_guardian_kills(now);
                } catch (const std::exception &error) {
                    std::cerr << "Guardian kill persistence: " << error.what() << '\n';
                }
            } else {
                wire::QuestKillEventPacket packet{};
                packet.session_id = route.session;
                packet.enemy_id = definition;
                packet.experience_reward = std::max(0, receipt.experience);
                packet.enemy_entity_id = e;
                packet.spawn_generation = receipt.guardian_generation;
                packet.killer_entity_id = killer;
                gateway->send_visibility_payload(route.peer, encode_gameplay(packet), 1,
                                                 lnl::DeliveryMethod::reliable_ordered);
            }
            return;
        }
    };
    auto publish_guardian = [&](const EnemyEvent& event) {
        if (!event.action) return;
        using namespace wire::NetworkPackets::Combat;
        const auto& action = *event.action;
        auto send = [&](const auto& packet) { send_targeted(*gateway, grid.to_viewers(action.entity.value, encode_gameplay(packet))); };
        switch (event.kind) {
        case EnemyEventKind::telegraph: send(guardian_packet<GuardianTelegraphStartPacket>(action, frame.unscaled_time)); break;
        case EnemyEventKind::cancel: send(guardian_packet<GuardianTelegraphCancelPacket>(action, frame.unscaled_time)); break;
        case EnemyEventKind::release: send(guardian_packet<GuardianTelegraphReleasePacket>(action, frame.unscaled_time)); break;
        default: break;
        }
    };
    auto cancel_guardian = [&](int e) {
        if (auto b = brains.find(e); b != brains.end()) {
            b->second->cancel();
            for (const auto& event : std::exchange(b->second->events, {})) publish_guardian(event);
        }
    };
    auto settle_damage = [&](int e, int killer, bool durable) {
        if (health.at(e).current != 0) return;
        if (stats.contains(e)) {
            skills.unregister_player({e}, &stats.at(e));
            respawns.emplace_back(e, frame.unscaled_time + respawn_delay);
        }
        if (!brains.contains(e)) return;
        const auto &[definition, xp] = enemy_rewards.at(e);
        const auto receipt = brains.at(e)->finish_death({killer}, definition, xp, durable);
        if (!receipt) return;
        cancel_guardian(e);
        if (auto body = shapes.find(e); body != shapes.end()) {
            remove_prefab(physics, body->second);
            shapes.erase(body);
        }
        report_enemy_reward(*receipt);
        if(auto owner=origin_spawners.find(e);owner!=origin_spawners.end())owner->second->died({e}, frame.time);
        combat.unregister_health({e});
        npcs.unregister_managed(e);
        gateway->entities().npcs.remove(e);
        send_targeted(*gateway, grid.unregister_entity(e));
        entities.release({e});
        origin_spawners.erase(e);
        enemy_rewards.erase(e);
        admin_poses.erase(e);
        std::erase_if(admin_entities,[e](const auto& entry){return entry.second==e;});
        npc_prefabs.erase(e);
        brains.erase(e);
        players.erase(e);
        health.erase(e);
        reported.erase(e);
    };
    const auto audit_server = common::resolve_server_id("zoneserver", {"POD_NAME"});
    auto publish_health_event = [&](int e, const HealthEvent& event) {
        const bool death = event.kind == HealthEventKind::died;
        if (!death && event.kind != HealthEventKind::damaged) return;
        if (death) {
            combat.cancel({e});
            send_targeted(*gateway, grid.to_viewers(e, encode_gameplay(
                wire::NetworkPackets::Combat::EntityDiedPacket{e, event.attacker.value})));
        } else
            send_targeted(*gateway, grid.to_viewers(e, encode_gameplay(
                wire::NetworkPackets::Combat::EntityDamagedPacket{e, event.attacker.value, event.amount, event.remaining})));
        project_combat_audit(death, event.origin, event.attacker, {e}, audit_origin({e}).player,
            common::make_guid().value(), event.amount, event.remaining, event.maximum, [&](const CombatAuditEntry& entry) {
                common::StructuredEvent log;
                log.source = "zoneserver";
                log.server_id = audit_server;
                log.event = entry.operation;
                log.outcome = entry.outcome;
                log.player_id = entry.player;
                log.subject_player_id = entry.subject;
                log.operation_id = entry.operation_id;
                log.extra = {{"protocol", "zone_simulation"}, {"entityId", e}};
                if (!death) {
                    log.extra["amount"] = entry.amount;
                    log.extra["remainingHealth"] = entry.remaining;
                    log.extra["maximumHealth"] = entry.maximum;
                }
                common::write_event(log);
            });
    };
    auto apply_ticket = [&](int e, const HealthEvent &action) {
        auto entry = enemy_tickets.find(e);
        if (entry == enemy_tickets.end())
            return;
        auto intent = entry->second;
        HealthTicket marker{intent.ticket.get(), intent.generation};
        if (marker != action.ticket)
            return;
        auto cancel = [&, e, marker, intent] {
            outbox.runtime->try_cancel_reservation(intent.ticket, [&, e, marker,
                                                                   intent](const PlacementCompletion &done) {
                if (done.ticket != intent.ticket ||
                    done.event_outcome != PlacementEventOutcome::reservation_canceled)
                    return;
                if (auto h = health.find(e); h != health.end() && h->second.generation == intent.generation)
                    h->second.settled_cancel(marker, true);
                enemy_tickets.erase(e);
            });
        };
        if (action.kind == HealthEventKind::cancel) {
            cancel();
            return;
        }
        if (action.kind == HealthEventKind::pending_death) {
            if (brains.contains(e))
                brains.at(e)->start_pending_death();
            return;
        }
        if (action.kind != HealthEventKind::commit)
            return;
        try {
            bool queued = outbox.runtime->try_commit_reserved(
                intent.ticket, [&, e, marker, intent](const PlacementCompletion &done) {
                    const auto current = outbox.lifecycle->session(intent.tuple.session_id);
                    const auto held = outbox.host->retained_during_shutdown(intent.tuple.session_id);
                    const auto &got = done.event;
                    bool durable =
                        done.ticket == intent.ticket &&
                        done.event_outcome == PlacementEventOutcome::durable_enqueued &&
                        gateway->exact_player_session(intent.killer) == intent.tuple.session_id &&
                        (current == intent.tuple || held == intent.tuple) && got &&
                        got->kind == intent.event.kind && got->placement_id == intent.event.placement_id &&
                        got->session_epoch == intent.event.session_epoch &&
                        got->user_id == intent.event.user_id && got->zone_id == intent.event.zone_id &&
                        got->enemy_id == intent.event.enemy_id && got->transfer_id.empty() &&
                        !got->event_id.empty() && got->event_sequence > 0;
                    auto h = health.find(e);
                    if (h == health.end() || h->second.generation != intent.generation)
                        return;
                    h->second.completed_commit(marker, intent.generation, durable);
                    for (const auto& event : std::exchange(h->second.events, {}))
                        publish_health_event(e, event);
                    if (durable) {
                        enemy_tickets.erase(e);
                        outbox.host->notify_event_submitted(intent.tuple.placement_id);
                        settle_damage(e, intent.killer, true);
                    }
                });
            if (!queued) {
                auto& actor_health = health.at(e);
                actor_health.rejected_commit(marker, false);
                for (const auto& rejected : std::exchange(actor_health.events, {}))
                    if (rejected.kind == HealthEventKind::cancel) cancel();
            }
        } catch (const std::exception &) {
            health.at(e).rejected_commit(marker, true);
        }
    };
    damage_with_origin = [&](EntityId target, int amount, EntityId attacker, CombatFaction faction, AttackOrigin attack_origin) {
        if (!health.contains(target.value)) return false;
        auto &h = health.at(target.value);
        const int current = h.current;
        const bool accepted = h.damage(amount, attacker, faction, frame.unscaled_time, std::move(attack_origin));
        for (const auto& event : std::exchange(h.events, {})) {
            publish_health_event(target.value, event);
            apply_ticket(target.value, event);
        }
        if (h.current != current) settle_damage(target.value, attacker.value, false);
        return accepted;
    };
    auto skill_player = [&](EntityId e) {
        if (!stats.contains(e.value) || !players.contains(e.value))
            return SkillPlayer{e, false, false, nullptr, nullptr, {}, {}};
        bool prewarm = false;
        for (auto &[sid, id] : gateway->entities().sessions)
            if (id == e.value)
                prewarm = gateway->entities().prewarmed.contains(sid);
        auto &m = *players.at(e.value);
        return SkillPlayer{
            e, true, prewarm, &health.at(e.value), &stats.at(e.value), m.position, m.rotation * forward};
    };
    ThrottledLog diagnostics;
    auto warn = [&](int id, const std::string& message) {
        diagnostics.emit(true, id, frame.unscaled_time, message, std::cerr);
    };
    auto resolve_player = [&](int id) {
        if (!entities.find({id}))
            if (auto current = gateway->previous_entity(id))
                id = *current;
        return id;
    };
    auto accepted_action = [&](int e, int kind, Vec3 direction) {
        send_targeted(
            *gateway,
            grid.to_viewers(e, encode_gameplay(wire::NetworkPackets::Combat::CombatActionAcceptedPacket{
                                   e, kind, direction.x, direction.y, direction.z})));
    };
    hooks.register_gameplay = [&](netpacket::NetPacketProcessor &processor, auto peer) {
        processor.subscribe<AdminCommand>([&, peer](const auto &packet) {
            if (!std::ranges::count(gateway->visibility_gateway_peers(), peer))
                return;
            auto deliver = [&, peer,
                            connection = gateway->trusted_connection(peer)](const AdminResult &response) {
                if (!connection || !connection->current())
                    return;
                gateway->send_visibility_payload(peer, encode_gameplay(response), 1,
                                                 lnl::DeliveryMethod::reliable_ordered);
            };
            if (auto response = admin.apply_admin_request(packet, registrar.id(),
                                                          registration.boot_lifecycle_id, unix_ms(), deliver))
                deliver(*response);
        });
        processor.subscribe<wire::NetworkPackets::Movement::MoveInputPacket>([&](const auto &p) {
            const int e = resolve_player(p.entity_id);
            if (e != p.entity_id)
                diagnostics.emit(false, p.entity_id, frame.unscaled_time,
                    "[ServerMovementSystem] Fallback: old entityId=" + std::to_string(p.entity_id) +
                    " → current=" + std::to_string(e), std::clog);
            auto i = players.find(e);
            if (i == players.end()) {
                if (!entities.find({e}))
                    warn(p.entity_id, "[ServerMovementSystem] Dropped MoveInput: entityId=" + std::to_string(p.entity_id) + " not found");
                return;
            }
            movement.receive({e, i->second.get(), health.contains(e) && health.at(e).current <= 0},
                             {p.input_x, p.input_y, p.is_sprinting}, p.is_jumping, frame.time);
        });
        processor.subscribe<wire::NetworkPackets::Combat::AttackRequestPacket>([&](const auto &p) {
            const int e = resolve_player(p.entity_id);
            const auto *state = entities.find({e});
            if (!state || !stats.contains(e)) {
                const int rejected = state ? e : p.entity_id;
                warn(rejected, "[ServerCombatSystem] Dropped AttackRequest: entityId=" + std::to_string(rejected) +
                               (state ? " has no session" : " not found"));
                return;
            }
            bool prewarmed = false;
            for (const auto &[sid, id] : gateway->entities().sessions)
                if (id == e)
                    prewarmed = gateway->entities().prewarmed.contains(sid);
            auto dir = combat.attack_request({e}, state->generation, true, prewarmed, &health.at(e),
                                             {p.dir_x, p.dir_y, p.dir_z}, players.at(e)->rotation * forward,
                                             frame.unscaled_time);
            if (dir)
                accepted_action(e, 0, *dir);
        });
        processor.subscribe<wire::NetworkPackets::Combat::DodgeRequestPacket>([&](const auto &p) {
            const int e = resolve_player(p.entity_id);
            if (!stats.contains(e)) {
                warn(p.entity_id, "[ServerCombatSystem] Dropped DodgeRequest: entityId=" + std::to_string(p.entity_id) + " is not a session player");
                return;
            }
            auto &m = *players.at(e);
            auto dir =
                combat.dodge_request({e}, true, &m, health.at(e).dodge_until, {p.dir_x, p.dir_y, p.dir_z},
                                     m.rotation * forward, frame.unscaled_time);
            if (dir) accepted_action(e, 1, *dir);
            else {
                const Vec3 direction{p.dir_x, p.dir_y, p.dir_z};
                if (!std::isfinite(p.dir_x) || !std::isfinite(p.dir_y) || !std::isfinite(p.dir_z) ||
                    std::abs(p.dir_y) > .1f || dot(direction, direction) > 1.21f)
                    warn(e, "[ServerCombatSystem] Dropped DodgeRequest: invalid direction");
            }
        });
    };
    hooks.execute_skill = [&](EntityId entity, const wire::ExecuteSkillPacket& packet) {
        const int id = entity.value;
        std::vector<EntityId> npc_ids;
        gateway->entities().npc_ids(npc_ids);
        SkillRequest r{packet.effect_kind,      packet.attack,      packet.max_health,     packet.execution_id,
                       packet.power_multiplier, packet.range,       packet.half_angle_deg, packet.value_percent,
                       packet.distance,         packet.duration_sec};
        struct Actions {
            std::function<std::optional<Vec3>(EntityId)> living_position;
            std::function<void(EntityId, int)> damage;
            std::function<void(int)> heal;
            std::function<void(float)> dash;
            std::function<void(EntityId)> register_active;
            std::function<void(std::string_view, Vec3)> action;
        } actions{
            living,
            [&](EntityId target, int amount) { damage(target, amount, {id}, CombatFaction::player); },
            [&](int amount) {
                if (health.at(id).heal(amount)) {
                    health.at(id).events.clear();
                    gateway->send_targeted(packet.session_id, health_packet(id));
                }
            },
            [&](float distance) {
                auto &m = *players.at(id);
                auto direction = m.latest_input_or_forward();
                m.dodge(direction, distance);
                accepted_action(id, 1, direction);
            },
            [&](EntityId target) { skills.register_active(target); },
            [&](std::string_view name, Vec3 dir) {
                accepted_action(id, name == "Guard" ? 2 : name == "Heal" ? 3 : 0, dir);
            }};
        const auto reason = skills.execute(&r, skill_player({id}), frame.unscaled_time, npc_ids,
                                           combat.registered_ids(), actions);
        if (reason == "InvalidValue") warn(id, "[ServerSkillCombatSystem] Skill rejected (invalid values): skillId=" + packet.skill_id);
        else if (reason == "Duplicate") warn(id, "[ServerSkillCombatSystem] Duplicate skill dropped: executionId=" + std::to_string(packet.execution_id));
        else if (reason == "Dead") warn(id, "[ServerSkillCombatSystem] Skill rejected (dead): entityId=" + std::to_string(id));
        else if (reason == "UnknownEffectKind") warn(id, "[ServerSkillCombatSystem] Unknown skill effectKind: " + std::to_string(packet.effect_kind));
        return reason;
    };
    std::function<void(const wire::NpcTransferPacket&)> spawn_transferred;
    hooks.control = [&](auto peer, ZoneControlRequest request) {
        if (auto npc = std::get_if<wire::NpcTransferPacket>(&request))
            completions.push_back([&, peer, packet = *npc] {
                if (std::ranges::count(gateway->visibility_gateway_peers(), peer))
                    spawn_transferred(packet);
            });
        if (auto p = std::get_if<wire::PlayerCombatStatsUpdatePacket>(&request)) {
            int id{};
            if (gateway->entities().sessions.try_get_value(p->session_id, id) && stats.contains(id)) {
                auto &st = stats.at(id);
                st.attack = std::max(1, p->attack);
                st.defense = std::max(0, p->flat_defense);
                st.max_health = std::max(1, p->max_health);
                health.at(id).update_max(p->max_health);
                gateway->send_targeted(p->session_id, health_packet(id));
                send_targeted(*gateway, grid.to_viewers(id, health_packet(id)));
            }
        }
        if (auto p = std::get_if<GhostUpdate>(&request))
            ghosts->receive(peer, *p, zone_id, frame.unscaled_time, static_cast<std::uint32_t>(frame.frame));
        if (auto p = std::get_if<GhostRemove>(&request))
            ghosts->receive(peer, *p);
        if (auto p = std::get_if<wire::NetworkPackets::Entity::PlayerInterestSettingsPacket>(&request))
            interest->set_settings(*p, lookup, frame.unscaled_time);
    };
    GatewaySession session(manager, connection_key, registration, respawn_position,
                           std::move(hooks));
    gateway = &session;
    ghosts = std::make_unique<GhostPresentation>(session, grid, entities, streams,
        [&pack](const std::string& key) { return lookup_prefab(pack, key) != nullptr; });
    interest = std::make_unique<GatewayInterest>(session, grid);
    connector.apply(*interest);
    streams.neighbour_areas = starter_town_neighbour_areas(zone_name, origin.x, origin.z);
    apply_visibility_environment(env, grid, streams, *ghosts, interest->max_distance);
    std::cout << "[Visibility] divisors=" << grid.near_divisor << '/' << grid.mid_divisor << '/'
              << grid.far_divisor << " max_npcs=" << grid.max_npcs << " ghost_interval=" << streams.interval
              << " ghost_heartbeat=" << streams.heartbeat << " ghost_border_margin="
              << (streams.neighbour_areas.empty() ? std::string("off") : std::to_string(streams.border_margin))
              << " ghost_single_gateway=" << ghosts->single_gateway << '\n';
    if (outbox.host) {
        session.attach_event_sender(*outbox.sender);
        session.attach_runtime_host(*outbox.host);
    }
    const char *configured_targets = std::getenv("SEAMLESS_FULL_TARGETS_PATH");
    FullTargets full_targets(configured_targets ? configured_targets : "/etc/seamless/full-targets.json");
    std::vector<MovementInputActor> movement_input_actors;
    std::vector<MovementActor> movement_late_actors;
    std::vector<MovementEmission> movement_emissions;
    auto input_actors = [&]() -> std::span<const MovementInputActor> {
        movement_input_actors.clear();
        movement_input_actors.reserve(session.entities().sessions.count());
        for (const auto &[sid, e] : session.entities().sessions)
            if (auto i = players.find(e); i != players.end()) {
                movement_input_actors.push_back(
                    {e, i->second.get(), health.contains(e) && health.at(e).current <= 0});
            }
        return movement_input_actors;
    };
    auto late_actors = [&]() -> std::span<const MovementActor> {
        movement_late_actors.clear();
        const auto &gateway_entities = session.entities();
        movement_late_actors.reserve(gateway_entities.sessions.count());
        const bool track_positions = !full_targets.empty();
        for (const auto &[sid, e] : gateway_entities.sessions)
            if (auto i = players.find(e); i != players.end()) {
                const bool prewarmed = gateway_entities.prewarmed.contains(sid);
                auto &actor = movement_late_actors.emplace_back(
                    e, i->second.get(), false, !prewarmed, false, true, prewarmed);
                if (track_positions && !prewarmed) {
                    auto user = session.player_user(sid).value_or("");
                    if (full_targets.active(user, utc_ticks())) {
                        actor.full_target = true;
                        actor.player_id = std::move(user);
                        actor.session_id = sid;
                    }
                }
            }
        return movement_late_actors;
    };
    auto sessions = [&] {
        std::vector<std::string> result;
        for (const auto &[sid, e] : session.entities().sessions)
            if (!session.entities().prewarmed.contains(sid))
                result.push_back(sid);
        return result;
    };
    auto boundary_actor_for = [&](const std::string &sid, int entity) -> std::optional<BoundaryActor> {
        auto it = players.find(entity);
        if (it == players.end())
            return {};
        return BoundaryActor{entity, sid, it->second->position, it->second->velocity, health.contains(entity) && health.at(entity).current <= 0};
    };
    auto boundary_actor = [&](const std::string &sid) -> std::optional<BoundaryActor> {
        int entity{};
        if (!session.entities().sessions.try_get_value(sid, entity))
            return {};
        return boundary_actor_for(sid, entity);
    };
    StarterTownZoneRouter router;
    bool quit = false;
    DrainWaves waves;
    connector.apply(waves);
    ZoneLoop loop;
    FrameSystems systems;
    systems.bounded_metrics = [&](auto) {
        static constexpr std::array types{"capsule", "sphere", "ray", "check"};
        for (std::size_t i = 0; i < types.size(); ++i)
            metrics.set(std::string("zoneserver_physics_casts_total{type=\"") + types[i] + "\"}",
                        static_cast<double>(queries.casts[i]));
        const auto m = session.metrics_snapshot();
        metrics.set("zoneserver_gateway_packets_total", double(m.packets));
        metrics.set("zoneserver_gateway_bytes_total", double(m.bytes));
        if (event_policy) {
            auto v = event_policy->statistics();
            auto states = [&](const char *k, auto current, auto peak) {
                metrics.set(std::string(k) + "{state=\"current\"}", double(current));
                metrics.set(std::string(k) + "{state=\"peak\"}", double(peak));
            };
            states("zoneserver_zone_event_assemblies", v.current_assemblies, v.peak_assemblies);
            states("zoneserver_zone_event_assembly_bytes", v.current_assembly_bytes, v.peak_assembly_bytes);
            states("zoneserver_zone_event_reorder_bytes", v.current_reorder_bytes, v.peak_reorder_bytes);
            metrics.set("zoneserver_zone_event_rejects", double(v.rejects));
            metrics.set("zoneserver_zone_event_expiries", double(v.expiries));
        }
    };
    systems.admission = [&](auto) {
        session.pump_admission(utc_ticks());
        if (outbox.host) {
            const auto m = session.metrics_snapshot();
            std::array<int, 16> stages{};
            if (outbox.retirement->copy_diagnostic_stages(stages))
                metrics.publish_retirement(stages, m.local_leaves, m.receipt_retries);
            else
                metrics.publish_retirement({}, 0, 0);
        }
    };
    auto route_player = [&](const RouteAction& action) {
        BoundaryVitals vitals;
        if (auto h = health.find(action.actor.id); h != health.end()) {
            vitals.player_health = {{h->second.current, h->second.maximum}};
            if (action.kind != RouteKind::cancel) reported[h->first] = h->second.current;
        }
        return dispatch_route(session, action, vitals);
    };
    systems.drain_wave = [&](auto t) {
        for (const auto &action : waves.tick(t.unscaled_time, zone_name, sessions(), boundary_actor))
            route_player(action);
    };
    std::vector<BoundaryActor> route_actors;
    systems.router = [&](auto t) {
        route_actors.clear();
        for (const auto &[sid, entity] : session.entities().sessions)
            if (!session.entities().prewarmed.contains(sid))
                if (auto actor = boundary_actor_for(sid, entity))
                    route_actors.push_back(std::move(*actor));
        for (const auto& action : router.route(zone_name, route_actors, t.unscaled_time))
            route_player(action);
    };
    systems.respawn = [&](auto t) {
        for (auto index = respawns.size(); index > 0; --index) {
            const auto [e, deadline] = respawns[index - 1];
            if (t.unscaled_time < deadline) continue;
            respawns.erase(respawns.begin() + static_cast<std::ptrdiff_t>(index - 1));
            if (!health.contains(e) || health.at(e).current > 0)
                continue;
            auto &m = *players.at(e);
            m.teleport(respawn_position);
            health.at(e).initialize(health.at(e).maximum > 0 ? health.at(e).maximum : std::max(1, player_max_health));
            send_targeted(session, grid.to_viewers(e, health_packet(e)));
            send_targeted(session, grid.publish({MovementEmission::Kind::update, e, m.position, {}, true},
                                                static_cast<std::uint32_t>(t.frame)));
        }
    };
    systems.vitals = [&](auto t) {
        if (t.unscaled_time < next_vitals)
            return;
        const auto began = Steady::now();
        next_vitals = t.unscaled_time + .25f;
        for (const auto &route : session.vitals_routes()) {
            if (!health.contains(route.entity))
                continue;
            const auto &h = health.at(route.entity);
            if (reported.contains(route.entity) && reported.at(route.entity) == h.current)
                continue;
            reported[route.entity] = h.current;
            session.send_visibility_payload(
                route.peer,
                encode_gameplay(wire::PlayerVitalsReportPacket{route.session, h.current, h.maximum,
                                                               route.transfer_sequence}),
                1, lnl::DeliveryMethod::reliable_ordered);
        }
        metrics.add("zoneserver_frame_phase_seconds_total{phase=\"vitals\"}",
                    std::chrono::duration<double>(Steady::now() - began).count());
    };
    systems.guardian = [&](auto) { session.retry_guardian_kills(unix_ms()); };
    systems.interest = [&](auto t) {
        if (grid.fixed_refresh_due(t.unscaled_time))
            refresh(t.unscaled_time);
    };
    systems.boundary = [&](auto) {
        physics.fixed_boundary();
        auto actor_for = [&](int e) -> std::optional<BoundaryActor> {
            for (const auto &[sid, entity] : session.entities().sessions)
                if (entity == e)
                    return boundary_actor(sid);
            if (auto m = players.find(e); m != players.end() && npc_prefabs.contains(e))
                return BoundaryActor{e,
                                     {},
                                     m->second->position,
                                     m->second->velocity,
                                     health.contains(e) && health.at(e).current <= 0};
            if (auto a = projectiles.find(e); a != projectiles.end())
                return BoundaryActor{e, {}, a->second.position, a->second.velocity(), false};
            return {};
        };
        auto resolve = [&](ShapeId hit) -> std::optional<BoundaryActor> {
            for (const auto &[e, body] : shapes)
                for (const auto &[key, id] : body.ids)
                    if (id == hit) {
                        auto a = actor_for(e);
                        if (a && body.local_poses.contains(key))
                            a->position =
                                a->position + players.at(e)->rotation * body.local_poses.at(key).position;
                        return a;
                    }
            return {};
        };
        std::vector<BoundaryActor> ordered_npcs;
        for (auto &[e, prefab] : session.entities().npcs)
            if (auto a = actor_for(e))
                ordered_npcs.push_back(*a);
        for (auto &boundary : boundaries)
            boundary.process_boundary(
                physics, suppressed, resolve, ordered_npcs,
                [&](const auto &prior) { return actor_for(prior.id); },
                [&](const RouteAction &action) {
                    BoundaryVitals v;
                    if (health.contains(action.actor.id)) {
                        auto &h = health.at(action.actor.id);
                        v.player_health = {{h.current, h.maximum}};
                        v.npc_health = h.current;
                        if (!action.actor.session.empty() && action.kind != RouteKind::cancel) reported[action.actor.id] = h.current;
                    }
                    if (auto a = projectiles.find(action.actor.id); a != projectiles.end()) {
                        v.remaining = a->second.remaining_lifetime;
                        v.damage = a->second.damage;
                        v.faction = static_cast<int>(a->second.faction);
                    }
                    if (!dispatch_route(session, action, v)) return false;
                    if (action.kind == RouteKind::npc_transfer) {
                        const int e = action.actor.id;
                        cancel_guardian(e);
                        if (auto owner = origin_spawners.find(e); owner != origin_spawners.end())
                            owner->second->left({e});
                        if (auto body = shapes.find(e); body != shapes.end()) {
                            remove_prefab(physics, body->second);
                            shapes.erase(body);
                        }
                        combat.unregister_health({e});
                        npcs.unregister_managed(e);
                        session.entities().npcs.remove(e);
                        send_targeted(session, grid.unregister_entity(e));
                        entities.release({e}, false);
                        origin_spawners.erase(e);
                        enemy_rewards.erase(e);
                        brains.erase(e);
                        npc_prefabs.erase(e);
                        players.erase(e);
                        projectiles.erase(e);
                        health.erase(e);
                        reported.erase(e);
                        admin_poses.erase(e);
                        std::erase_if(admin_entities, [e](const auto &entry) { return entry.second == e; });
                    }
                    return true;
                });
    };
    systems.enemy_ownership = [&](auto) {
        for (auto &[e, brain] : brains)
            if (health.at(e).current > 0 && StarterTownZoneRouter::enemy_should_return(
                                                zone_name, players.at(e)->position)) {
                if (brain->pending)
                    brain->start_pending_death();
                else {
                    brain->cancel();
                    brain->state = EnemyState::returning;
                    brain->target = {-1};
                }
            }
    };
    systems.movement_input = [&](auto t) {
        frame = t;
        movement.update(input_actors(), t.time);
    };
    double maximum_poll = 0;
    systems.poll = [&](auto t) {
        const auto started = Steady::now();
        session.update(t.unscaled_time);
        const auto cost = std::chrono::duration<double>(Steady::now() - started).count();
        maximum_poll = std::max(maximum_poll, cost);
        metrics.add("zoneserver_frame_phase_seconds_total{phase=\"poll\"}", cost);
        metrics.set("zoneserver_tick_duration_seconds{stat=\"last\"}", cost);
        metrics.set("zoneserver_tick_duration_seconds{stat=\"max\"}", maximum_poll);
        admin.poll_spawn(AdminClock::now());
        metrics.add("zoneserver_ticks_total", 1);
    };
    systems.enemy_registration = [&](auto) {
        for (const auto &[e, brain] : brains)
            combat.register_health({e}, &health.at(e));
    };
    systems.ai = [&](auto t) {
        std::vector<EntityId> targets;
        session.entities().attackable_players(targets);
        // A player's counter may retire the attacking NPC during its own impact callback.
        for (auto it = brains.begin(); it != brains.end();) {
            auto& [e, brain] = *it++;
            const int attacker = e;
            brain->tick({t, targets, [&](EntityId entity) -> std::optional<EnemyTarget> {
                             if (auto h = health.find(entity.value);
                                 h != health.end() && players.contains(entity.value))
                                 return EnemyTarget{players.at(entity.value)->position,
                                                    h->second.current <= 0};
                             if (auto ghost = streams.display(entity.value))
                                 return EnemyTarget{{ghost->x, ghost->y, ghost->z}, false};
                             return {};
                         }});
            for (const auto &event : std::exchange(brain->events, {})) {
                publish_guardian(event);
                // C# EnemyBase.TickAttack と同じく、windup 開始を受理済み攻撃として視聴者へ通知する。
                if (event.kind == EnemyEventKind::attack)
                    accepted_action(attacker, 0, event.direction);
                if (event.kind == EnemyEventKind::impact) {
                    if (event.branch == EnemyBranch::ranged) {
                        const auto& key = brain->tuning.projectile_key;
                        const auto* root = lookup_prefab(pack, key);
                        if (!root) continue;
                        const auto id = entities.allocate();
                        if (!id) continue;
                        const auto& mover = *players.at(e);
                        auto direction = attack_direction(event.direction, mover.rotation * forward);
                        const auto spawn_position = mover.position + direction * 1.f + up * 1.f;
                        auto body = register_prefab(pack, physics, key, *id, {spawn_position, {}});
                        if (!body) { entities.release(*id); continue; }
                        if (!body.registered.empty()) shapes.emplace(id->value, std::move(body));
                        entities.find(*id)->position = spawn_position;
                        for (const auto& script : root->properties.at("scripts").as_array()) {
                            if (script.at("type") != "ProjectileMovement") continue;
                            auto& arrow = projectiles[id->value];
                            configure_projectile(arrow, script.at("fields").as_object());
                            arrow.launch(mover.position, event.direction, mover.rotation * forward,
                                         {e}, CombatFaction::enemy, event.damage);
                            break;
                        }
                        session.entities().npcs.insert_or_assign(id->value, key);
                        npcs.register_managed(id->value);
                        grid.register_entity(id->value);
                    } else
                        damage(event.target, event.damage, {attacker}, CombatFaction::enemy);
                }
            }
        }
    };
    systems.movement = [&](auto t) {
        for (auto &[e, p] : players) {
            p->update(t.delta);
            move_prefab(physics, shapes.at(e), {p->position, p->rotation});
        }
    };
    auto tune_enemy = [&](int entity, const AdminTuning &t) {
        auto brain = brains.find(entity);
        if (brain == brains.end())
            return;
        EnemyRuntimeTuning runtime{static_cast<int>(t.max_health),
                                   static_cast<int>(t.attack_damage),
                                   t.experience_reward,
                                   t.move_speed,
                                   t.detection_radius,
                                   t.attack_cooldown_sec,
                                   t.respawn_delay_sec};
        brain->second->apply_admin(runtime, &health.at(entity), static_cast<int>(t.max_health));
        send_targeted(session, grid.to_viewers(entity, health_packet(entity)));
    };
    auto apply_stored = [&](int entity, std::string_view enemy, const std::string &object,
                            EnemyPlacement *parent) {
        for (const auto &t : admin.stored_tuning()) {
            const bool match = t.scope == "Type"
                                   ? t.enemy_definition_id == enemy
                                   : (t.scope == "Entity" &&
                                      (t.target_id == std::to_string(entity) || t.target_id == object)) ||
                                         (parent && t.target_id == parent->label);
            if (!match)
                continue;
            tune_enemy(entity, t);
            if (parent)
                parent->spawner.admin_delay = t.respawn_delay_sec;
        }
    };
    auto spawn_enemy = [&](std::optional<EntityId> id, Pose pose, const PackedEnemyDefinition &definition,
                           EnemySpawner *spawner, const wire::NpcTransferPacket *transfer = nullptr, std::optional<Vec3> scale = {}) {
        auto shape = scale ? register_prefab(pack, physics, definition.prefab, *id, pose, *scale)
                           : register_prefab(pack, physics, definition.prefab, *id, pose);
        if (!shape)
            return false;
        auto mover = std::make_unique<PlayerMovement>(queries);
        mover->config = prefab_movement(pack.nodes.at(pack.prefabs.at(definition.prefab)));
        if (scale) mover->config.lossy_scale = *scale;
        mover->position = pose.position;
        mover->rotation = pose.rotation;
        if (!shape.registered.empty())
            mover->config.filter.ignore = shape.ids.at(shape.registered.begin()->first);
        if (spawner) {
            mover->snap();
            move_prefab(physics, shape, {mover->position, mover->rotation});
        }
        shapes.emplace(id->value, std::move(shape));
        auto &h = health[id->value];
        h.faction = CombatFaction::enemy;
        h.initialize(definition.max_health, transfer ? transfer->current_health : -1);
        if (requires_admission)
            h.reserve = [&, e = id->value, enemy = definition.enemy_id](int, EntityId killer,
                                                                        CombatFaction side) {
                return reserve_enemy(e, enemy, killer.value, side);
            };
        if (definition.controller) {
            auto brain = std::make_unique<EnemyBrain>(definition.graph, *definition.controller, *mover,
                                                      queries, random);
            brain->id = *id;
            brain->boot = registration.boot_lifecycle_id;
            brain->tuning = definition.tuning;
            brain->configure(frame.time, &h);
            brains.emplace(id->value, std::move(brain));
        }
        if (transfer) {
            mover->set_velocity({transfer->velocity_x, transfer->velocity_y, transfer->velocity_z});
            if (transfer->velocity_y <= 0.f) mover->snap(.5f);
            move_prefab(physics, shapes.at(id->value), {mover->position, mover->rotation});
        }
        players.emplace(id->value, std::move(mover));
        if (spawner)
            origin_spawners[id->value] = spawner;
        enemy_rewards.emplace(id->value, std::make_pair(definition.enemy_id, definition.experience));
        npc_prefabs[id->value] = definition.prefab;
        session.entities().npcs.insert_or_assign(id->value, definition.prefab);
        npcs.register_managed(id->value, transfer != nullptr);
        grid.register_entity(id->value);
        return true;
    };
    spawn_transferred = [&](const wire::NpcTransferPacket &packet) {
        const auto *root = lookup_prefab(pack, packet.entity_type);
        if (!root) return;
        const Vec3 position{packet.spawn_x, packet.spawn_y, packet.spawn_z};
        const Vec3 velocity{packet.velocity_x, packet.velocity_y, packet.velocity_z};
        auto id = entities.allocate();
        if (!id) return;
        bool installed = false;
        for (const auto &script : root->properties.at("scripts").as_array()) {
            const auto &fields = script.at("fields");
            const auto type = script.at("type").as_string();
            if (type == "ProjectileMovement") {
                auto &arrow = projectiles[id->value];
                arrow.position = position;
                configure_projectile(arrow, fields.as_object());
                arrow.initialize_transferred(velocity, packet.remaining_lifetime_sec);
                arrow.damage = std::max(0, packet.projectile_damage);
                arrow.faction = static_cast<CombatFaction>(packet.projectile_faction);
                break;
            }
            if (type == "MeleeEnemy" || type == "RangedEnemy" || type == "TrailGuardianEnemy") {
                auto definition = load_enemy_definition(pack, std::string(fields.at("definition").at("reference").as_string()));
                definition.prefab = packet.entity_type;
                installed = spawn_enemy(id, {position, {}}, definition, nullptr, &packet);
                if (!installed) { entities.release(*id); return; }
                break;
            }
        }
        if (!installed) {
            if (!projectiles.contains(id->value)) {
                auto body = register_prefab(pack, physics, packet.entity_type, *id, {position, {}});
                if (!body) { entities.release(*id); return; }
                auto mover = std::make_unique<PlayerMovement>(queries);
                mover->config = prefab_movement(*root);
                mover->position = position;
                if (!body.registered.empty()) mover->config.filter.ignore = body.ids.at(body.registered.begin()->first);
                mover->set_velocity(velocity);
                if (velocity.y <= 0.f) mover->snap(.5f);
                move_prefab(physics, body, {mover->position, mover->rotation});
                shapes.emplace(id->value, std::move(body));
                players.emplace(id->value, std::move(mover));
                npc_prefabs[id->value] = packet.entity_type;
            }
            session.entities().npcs.insert_or_assign(id->value, packet.entity_type);
            npcs.register_managed(id->value, true);
            grid.register_entity(id->value);
        }
        for (auto &boundary : boundaries) boundary.suppress_npc(id->value, position);
        refresh(frame.unscaled_time);
    };
    if (NpcDirector::should_spawn_legacy(has_scene_spawner, enemies.suppresses_legacy_fallback())) {
        std::vector<NpcGroundBounds> ground;
        for (const auto& [key, node] : pack.nodes) {
            if (node.scope != guid || !node.active_in_hierarchy) continue;
            for (const auto& shape : node.shapes) {
                if (!shape.enabled || shape.trigger || !geometry.registered.contains(shape.id)) continue;
                if (auto bounds = physics.bounds(geometry.ids.at(shape.id)))
                    ground.push_back({((*bounds)[0] + (*bounds)[1]) * .5f, (*bounds)[1] - (*bounds)[0]});
            }
        }
        npcs.spawn_legacy(NpcDirector::resolve_spawn_area(ground), random,
            [&](std::string_view key, Vec3 position) -> std::optional<int> {
                const auto* root = lookup_prefab(pack, std::string(key));
                if (!root) return {};
                for (const auto& script : root->properties.at("scripts").as_array()) {
                    const auto* definition = script.at("fields").as_object().if_contains("definition");
                    if (!definition || definition->is_null()) continue;
                    auto enemy = load_enemy_definition(pack, std::string(definition->at("reference").as_string()));
                    enemy.prefab = key;
                    auto id = entities.allocate();
                    if (!id) return {};
                    if (spawn_enemy(id, {position, {}}, enemy, nullptr)) return id->value;
                    entities.release(*id);
                }
                return {};
            });
    }
    const bool has_admin_catalog = std::filesystem::exists(pack_root / "admin-catalog.json");
    if (!has_admin_catalog && (args.has("-adminWorld") || std::filesystem::exists(admin_path)))
        throw std::runtime_error("Admin world requires admin-catalog.json in the world pack");
    AdminCatalog admin_catalog;
    if (has_admin_catalog)
        admin_catalog = AdminCatalog::load(pack_root);
    std::string scene_name;
    for (const auto &entry : pack.manifest.at("dependencies").as_array())
        if (entry.at("guid").as_string() == guid) {
            scene_name = std::filesystem::path(std::string(entry.at("path").as_string())).stem().string();
            break;
        }
    int next_admin_handle = 0;
    AdminWorldHooks admin_hooks;
    admin_hooks.prepare_npc = [&pack](std::string asset) {
        return std::async(std::launch::async,
                          [&pack, asset = std::move(asset)] {
                              const bool available =
                                  pack.assets.contains(asset) &&
                                  lookup_prefab(pack, load_enemy_definition(pack, asset).prefab);
                              return AdminNpcAsset{available, AdminClock::now()};
                          })
            .share();
    };
    admin_hooks.stage = [&](const AdminPlacement &p) -> std::optional<int> {
        if (p.kind != gameshared::AdminWorldPlacementKind::object) {
            auto key = admin_catalog.definition(p.enemy_definition_id);
            if (key.empty() || !pack.assets.contains(key))
                return {};
            if (p.kind == gameshared::AdminWorldPlacementKind::npc &&
                !lookup_prefab(pack, load_enemy_definition(pack, key).prefab))
                return {};
        }
        const int handle = ++next_admin_handle;
        admin_placements[handle] = p;
        return handle;
    };
    admin_hooks.activate = [&](int handle, const AdminPlacement &p) {
        Pose pose{{p.position_x, p.position_y, p.position_z},
                  {p.rotation_x, p.rotation_y, p.rotation_z, p.rotation_w}};
        if (p.kind == gameshared::AdminWorldPlacementKind::spawner) {
            auto &entry = admin_spawners[handle];
            entry.label = p.object_id;
            entry.definition_id = admin_catalog.definition(p.enemy_definition_id);
            entry.spawner.origin = pose.position;
            entry.spawner.max_alive = p.spawn_max_alive;
            entry.spawner.radius = p.spawn_radius;
            entry.spawner.start(frame.time);
            return;
        }
        auto id = entities.allocate();
        if (!id)
            throw std::runtime_error("No entity ID for admin object");
        admin_entities[handle] = id->value;
        if (p.kind == gameshared::AdminWorldPlacementKind::npc) {
            const auto definition =
                load_enemy_definition(pack, admin_catalog.definition(p.enemy_definition_id));
            if (!spawn_enemy(id, pose, definition, nullptr, nullptr, Vec3{p.scale_x, p.scale_y, p.scale_z}))
                throw std::runtime_error("Admin NPC prefab failed to spawn");
            apply_stored(id->value, definition.enemy_id, p.object_id, nullptr);
            admin_poses[id->value] = {id->value,    p.object_id,         definition.prefab, p.position_x,
                                      p.position_y, p.position_z,        p.rotation_x,      p.rotation_y,
                                      p.rotation_z, p.rotation_w,        p.scale_x,         p.scale_y,
                                      p.scale_z,    admin.revision() + 1};
            send_targeted(session, grid.publish({MovementEmission::Kind::update, id->value, pose.position, {}, true}, static_cast<std::uint32_t>(frame.frame)));
            return;
        }
        auto object =
            create_admin_object(p.prefab_id, pose.position, pose.rotation, {p.scale_x, p.scale_y, p.scale_z})
                .value();
        if(!admin_colliders.publish(handle,object))
            throw std::runtime_error("Admin collider registration failed");
        admin_poses[id->value] = {id->value,    p.object_id,  p.prefab_id,  p.position_x,        p.position_y,
                                  p.position_z, p.rotation_x, p.rotation_y, p.rotation_z,        p.rotation_w,
                                  p.scale_x,    p.scale_y,    p.scale_z,    admin.revision() + 1};
        session.entities().npcs.insert_or_assign(id->value, p.prefab_id);
        grid.register_entity(id->value);
        send_targeted(session, grid.publish({MovementEmission::Kind::update, id->value, pose.position, {}, true}, static_cast<std::uint32_t>(frame.frame)));
    };
    admin_hooks.release = [&](int handle, bool published) {
        admin_placements.erase(handle);
        if (!published)
            return;
        if (auto it = admin_spawners.find(handle); it != admin_spawners.end()) {
            std::erase_if(origin_spawners, [&](auto &entry) { return entry.second == &it->second.spawner; });
            admin_spawners.erase(it);
            return;
        }
        auto found = admin_entities.find(handle);
        if (found == admin_entities.end())
            return;
        const int e = found->second;
        cancel_guardian(e);
        admin_entities.erase(found);
        if(admin_poses.erase(e) && !npc_prefabs.contains(e))admin_colliders.destroy(handle);
        if (auto body = shapes.find(e); body != shapes.end()) {
            remove_prefab(physics, body->second);
            shapes.erase(body);
        }
        combat.unregister_health({e});
        npcs.unregister_managed(e);
        session.entities().npcs.remove(e);
        send_targeted(session, grid.unregister_entity(e));
        entities.release({e});
        origin_spawners.erase(e);
        enemy_rewards.erase(e);
        npc_prefabs.erase(e);
        brains.erase(e);
        players.erase(e);
        health.erase(e);
        reported.erase(e);
    };
    admin_hooks.tune = [&](const AdminTuning &t) {
        int affected = 0;
        for (auto &[e, brain] : brains) {
            if (t.scope == "Type") {
                if (enemy_rewards.at(e).first != t.enemy_definition_id)
                    continue;
            } else {
                if (t.scope != "Entity")
                    continue;
                bool match = t.target_id == std::to_string(e);
                for (auto &[handle, id] : admin_entities)
                    if (id == e && admin_placements.at(handle).object_id == t.target_id)
                        match = true;
                if (!match)
                    continue;
            }
            tune_enemy(e, t);
            ++affected;
        }
        auto visit_spawner = [&](EnemyPlacement &entry, const std::string &object_id) {
            if (t.scope == "Type") {
                if (load_enemy_definition(pack, entry.definition_id).enemy_id != t.enemy_definition_id)
                    return;
            } else if (t.target_id != object_id)
                return;
            entry.spawner.admin_delay = t.respawn_delay_sec;
            ++affected;
            if (t.scope == "Spawner")
                for (const auto &[entity, owner] : origin_spawners)
                    if (owner == &entry.spawner)
                        tune_enemy(entity, t);
        };
        for (auto &entry : scene_spawners)
            visit_spawner(entry, {});
        for (auto &entry : enemies.placements)
            visit_spawner(entry, {});
        for (auto &[handle, entry] : admin_spawners)
            visit_spawner(entry, admin_placements.at(handle).object_id);
        return affected;
    };
    admin_hooks.transfer = [&](std::string_view user, std::string_view dest) {
        if (user.find_first_not_of(" \t\r\n") == user.npos || dest.find_first_not_of(" \t\r\n") == dest.npos) return false;
        for (const auto &[sid, entity] : session.entities().sessions)
            if (session.player_user(sid) == user && players.contains(entity)) {
                const auto &m = *players.at(entity);
                std::optional<std::pair<int,int>> vitals;
                if (auto h = health.find(entity); h != health.end()) {
                    vitals = {{h->second.current, h->second.maximum}};
                    reported[entity] = h->second.current;
                }
                session.request_transfer(sid, std::string(dest), false, m.position, m.velocity, vitals);
                return true;
            }
        return false;
    };
    admin_hooks.observe = [&](std::string_view user, float x, float y, float z, float radius) {
        if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) || !std::isfinite(radius))
            return false;
        if (user.find_first_not_of(" \t\r\n") == user.npos) return false;
        for (const auto &[sid, entity] : session.entities().sessions)
            if (session.player_user(sid) == user) {
                interest->observe(sid, {x, y, z}, radius, frame.unscaled_time);
                refresh(frame.unscaled_time);
                return true;
            }
        return false;
    };
    admin.configure(zone_name, scene_name, admin_catalog, std::move(admin_hooks));
    std::string admin_error;
    if (!admin.load_world(admin_error))
        std::cerr << "Admin startup world rejected: " << admin_error << '\n';
    systems.spawn = [&](auto t) {
        auto pending = std::exchange(completions, {});
        for (auto &finish : pending)
            finish();
        auto tick_spawner = [&](EnemyPlacement &placement, bool managed) {
            auto &spawner = placement.spawner;
            auto point = spawner.update(t.time, true, queries, random);
            if (!point)
                return;
            auto definition = load_enemy_definition(pack, placement.definition_id);
            auto id = entities.allocate();
            if (!id) {
                spawner.complete({}, false);
                return;
            }
            if (!spawn_enemy(id, {*point, {}}, definition, &spawner)) {
                entities.release(*id);
                spawner.complete({}, false);
                return;
            }
            spawner.complete(id, definition.controller.has_value());
            if (managed && definition.controller)
                apply_stored(id->value, definition.enemy_id, {}, &placement);
        };
        for (auto &placement : scene_spawners)
            tick_spawner(placement, false);
        for (auto &placement : enemies.placements)
            tick_spawner(placement, false);
        for (auto &[id, placement] : admin_spawners)
            tick_spawner(placement, true);
    };
    systems.combat = [&](auto t) {
        combat.update(
            t.unscaled_time,
            [&](EntityId e, std::uint64_t gen) {
                auto *state = entities.find(e);
                return state && state->generation == gen;
            },
            [&](EntityId e, Vec3 direction) {
                std::vector<EntityId> ids;
                session.entities().npc_ids(ids);
                apply_melee(e, players.at(e.value)->position, direction, 2.5f, 65.f, ids, living,
                            [&](EntityId target) {
                                damage(target, stats.at(e.value).damage(1.f, t.unscaled_time), e,
                                       CombatFaction::player);
                            });
            });
    };
    systems.skill = [&](auto t) {
        skills.update(t.unscaled_time, skill_player, [&](EntityId e) {
            health.at(e.value).events.clear();
            if (auto sid = session.exact_player_session(e.value))
                session.send_targeted(*sid, health_packet(e.value));
        });
    };
    systems.projectiles = [&](auto t) {
        for (auto it = projectiles.begin(); it != projectiles.end();) {
            auto &arrow = it->second;
            bool done = arrow.update(t.delta, queries, [&](ShapeId shape) {
                for (const auto &[e, body] : shapes)
                    for (const auto &[key, id] : body.ids)
                        if (id == shape)
                            return e != it->first && e != arrow.owner.value &&
                                   (!health.contains(e) || damage_with_origin({e}, arrow.damage, arrow.owner, arrow.faction, arrow.audit_origin));
                return true;
            });
            if (!done) {
                if (const auto body = shapes.find(it->first); body != shapes.end())
                    move_prefab(physics, body->second, {arrow.position, {}});
                ++it;
                continue;
            }
            int e = it->first;
            if (const auto body = shapes.find(e); body != shapes.end()) {
                remove_prefab(physics, body->second);
                shapes.erase(body);
            }
            send_targeted(session, grid.unregister_entity(e));
            session.entities().npcs.remove(e);
            npcs.unregister_managed(e);
            entities.release({e});
            it = projectiles.erase(it);
        }
    };
    systems.drain = [&](auto t) {
        auto active = sessions();
        if (registrar.update(t.time, active)) {
            if(!registrar.id().empty()) {
                const std::string line="[ZoneManagerRegistrar] Registered: "+registrar.id();
                std::cout<<line<<'\n';
                const auto log=args.get("-logFile");
                if(!log.empty() && log!="-") std::ofstream(log,std::ios::app)<<line<<'\n';
            }
            registration.zone_manager_id = registrar.id();
            registration.zone_generation = registrar.generation();
            session.sync_registration(registration, true);
        }
        agones.update(t.unscaled_time, !registrar.id().empty());
        quit = drain.update(
            t.unscaled_time, stop.stop_requested(), registrar.id(), active.size(),
            [&](bool begin) {
                if (begin)
                    waves.begin();
                else
                    waves.end();
            },
            [&] { session.begin_outbox_shutdown(); }, [&] { return session.pump_outbox_shutdown(); });
    };
    // Player and NPC movement of one frame share the viewers' payloads; the npc step sends them.
    MovementBatcher movement_batch;
    const MovementBatcher::Send send_movement = [&](const std::string &target, const Payload &payload) {
        session.send_snapshot(target, payload);
    };
    const InterestGrid::MovementSend batch_movement = [&](const std::string &target, const Payload &payload) {
        movement_batch.append(target, payload, send_movement);
    };
    systems.movement_publish = [&](auto t) {
        full_targets.poll(utc_ticks());
        movement.late(late_actors(), movement_emissions);
        for (const auto &e : movement_emissions) {
            if (e.kind == MovementEmission::Kind::full_tick_position)
                full_targets.position(e);
            else
                grid.publish_to(e, static_cast<std::uint32_t>(t.frame), batch_movement);
        }
    };
    systems.npc = [&](auto t) {
        auto result = npcs.late([&](int e) -> std::optional<NpcPose> {
            if (auto arrow = projectiles.find(e); arrow != projectiles.end())
                return NpcPose{arrow->second.position, arrow->second.velocity(), false, false};
            if (!players.contains(e)) {
                if (const auto* state = entities.find({e}))
                    return NpcPose{state->position, {}, false, false};
                return {};
            }
            auto &m = *players.at(e);
            return NpcPose{m.position, m.velocity, true, m.grounded};
        });
        for (auto &emission : result.movement)
            grid.publish_to(emission, static_cast<std::uint32_t>(t.frame), batch_movement);
        movement_batch.flush(send_movement);
        for (int e : result.unregister_owned)
            session.entities().npcs.remove(e);
    };
    systems.flush = [&](auto) {
        send_queue.flush(
            [&](OutgoingPacket p) { dispatch_gameplay(session, session.visibility_gateway_peers(), p); },
            [](OutgoingPacket) { std::cerr << "Unsupported area delivery\n"; });
    };
    systems.ghost = [&](auto t) {
        ghosts->sweep(t.unscaled_time);
        if (session.visibility_gateway_peers().empty() || !streams.broadcast_due(t.unscaled_time))
            return;
        const auto start = Steady::now();
        const auto epoch = streams.observe_source(registrar.id(), utc_ticks());
        ghosts->publish(t.unscaled_time, zone_id, epoch, [&](int entity) -> std::optional<OwnedGhost> {
            auto player = players.find(entity);
            auto *state = entities.find({entity});
            auto arrow = projectiles.find(entity);
            if (!state) return {};
            GhostUpdate pose;
            Vec3 position = state->position, velocity{};
            if (player != players.end()) {
                position = player->second->position;
                velocity = player->second->velocity;
            } else if (arrow != projectiles.end()) {
                position = arrow->second.position;
                velocity = arrow->second.velocity();
            } else if (auto admin_pose = admin_poses.find(entity); admin_pose != admin_poses.end()) {
                const auto& p = admin_pose->second;
                position = {p.x, p.y, p.z};
            }
            pose.coordinate_protocol_version = 1;
            pose.origin_x = origin.x;
            pose.origin_y = origin.y;
            pose.origin_z = origin.z;
            pose.x = position.x;
            pose.y = position.y;
            pose.z = position.z;
            pose.velocity_x = velocity.x;
            pose.velocity_y = velocity.y;
            pose.velocity_z = velocity.z;
            return OwnedGhost{pose, state->generation};
        });
        const double elapsed = std::chrono::duration<double>(Steady::now() - start).count();
        metrics.add("zoneserver_frame_phase_seconds_total{phase=\"ghost\"}", elapsed);
        if (!epoch.manager.empty() && epoch.generation > 0) {
            const auto &state = session.entities();
            std::size_t active = 0;
            for (const auto &[sid, id] : state.sessions)
                if (!state.prewarmed.contains(sid))
                    ++active;
            metrics.set("zoneserver_ghost_broadcast_duration_seconds", elapsed);
            metrics.set("zoneserver_ghost_entities{type=\"player\"}", static_cast<double>(active));
            metrics.set("zoneserver_ghost_entities{type=\"npc\"}", static_cast<double>(state.npcs.count()));
        }
    };
    systems.measure_span = [&](std::string_view name, double value) {
        metrics.add(std::string("zoneserver_frame_span_seconds_total{span=\"") + std::string(name) + "\"}",
                    value);
    };
    auto measure = [&](FrameSystems::Tick &stage, const std::string &name) {
        auto inner = std::move(stage);
        stage = [&, inner = std::move(inner), name](const FrameTime &time) {
            const auto start = Steady::now();
            inner(time);
            const double cost = std::chrono::duration<double>(Steady::now() - start).count();
            metrics.add("zoneserver_frame_phase_seconds_total{phase=\"" + name + "\"}", cost);

        };
    };

    measure(systems.movement_input, "movement_input");
    measure(systems.movement_publish, "movement_publish");
    if (args.has("-framePhaseDetail"))
        measure(systems.movement, "simulate");
    measure(systems.npc, "npc");
    measure(systems.flush, "send_flush");
    auto previous = Steady::now();
    double max_frame = 0;
    bool measured_previous = false;
    while (!quit) {
        auto now = Steady::now();
        const double elapsed = std::chrono::duration<double>(now - previous).count();
        if (measured_previous) {
            max_frame = std::max(max_frame, elapsed);
            metrics.set("zoneserver_frame_interval_seconds{stat=\"last\"}", elapsed);
            metrics.set("zoneserver_frame_interval_seconds{stat=\"max\"}", max_frame);
        }
        measured_previous = true;
        loop.frame(elapsed, utc_ticks(), systems);
        admin_colliders.finish_frame();
        previous = now;
        std::this_thread::sleep_until(now + std::chrono::duration<double>(1. / 30.));
    }
    agones.shutdown();
    session.on_destroy();
    manager.stop();
    return 0;
}
} // namespace
} // namespace seamless::zone
int main(int argc, char **argv) {
    try {
        return seamless::zone::run({{argv, static_cast<std::size_t>(argc)}});
    } catch (const std::exception &error) {
        std::cerr << "Zone startup failed: " << error.what() << '\n';
        return 1;
    }
}
