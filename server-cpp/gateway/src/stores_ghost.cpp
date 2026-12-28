#include <seamless/gateway/stores_stream.hpp>
namespace seamless::gateway::store_detail {
namespace {
using namespace std::chrono_literals;
class Epochs final : public IGatewayZoneEpochStore {
    Connection db_;
    std::string key_;

  public:
    Epochs(const std::string &connection, const std::string &prefix)
        : db_(connection), key_(prefix + ":{zone-registry}:zones") {}
    bool try_resolve(int zone, std::string_view manager, std::string_view name, StoreTime,
                     GhostRuntimeZoneTopologyEntry &out) override {
        out = {};
        if (zone < 1 || zone > 255 || !canonical(manager, 128, true) || !canonical(name, 128, true))
            return false;
        // Command failures leave authority unknown. Missing or invalid records deny authority.
        auto r = db_.command({"HGET", key_, std::string(manager)});
        if (r->type == REDIS_REPLY_NIL)
            return false;
        auto time = db_.command({"TIME"});
        try {
            auto json = boost::json::parse(scalar(*r));
            auto &o = json.as_object();
            auto now = std::stoll(scalar(*time->element[0])) * 1000 + std::stoll(scalar(*time->element[1])) / 1000;
            auto generation = o.at("g").to_number<std::int64_t>(), expiry = o.at("e").to_number<std::int64_t>();
            int port = o.at("p").to_number<int>();
            if (o.at("id").as_string() != manager || o.at("n").as_string() != name ||
                o.at("z").to_number<int>() != zone || generation <= 0 || port < 1 || port > 65535 || expiry <= now)
                return false;
            out = {{zone, std::string(manager), generation},
                   std::string(name),
                   boost::json::value_to<std::string>(o.at("ip")),
                   port,
                   from_ms(std::to_string(expiry))};
            return true;
        } catch (const std::exception &) {
            return false;
        }
    }
};
class Ghost final : public IGhostTopology {
    using Role = GhostLeaseRole;
    using Lease = GhostTopologyLease;
    using Envelope = GhostBusEnvelope;
    using Kind = GhostEnvelopeKind;
    Connection db_;
    std::string root_, registry_;
    std::string key(std::string_view type, int zone) const { return root_ + std::string(type) + std::to_string(zone); }
    std::string role_key(std::string type, Role role, int zone) const {
        return key(type + (role == Role::relay ? "Relay:" : "Delivery:"), zone);
    }
    std::string lease(Role r, int zone) const { return role_key(":lease:", r, zone); }
    static void validate(const GhostZoneEpoch &z, std::string_view gw, StoreDuration ttl) {
        if (z.zone_id < 0 || !canonical(z.zone_manager_id, 128, true) || z.generation <= 0 ||
            !canonical(gw, 128, true) || ttl < 1ms)
            throw std::invalid_argument("Invalid ghost lease");
    }
    static bool valid(const Envelope &e, StoreTime now) {
        return canonical(e.message_id, 128, true) && canonical(e.source_gateway_id, 128, true) &&
               canonical(e.source_zone_manager_id, 128, true) && canonical(e.target_zone_manager_id, 128, true) &&
               e.source_zone_id >= 0 && e.target_zone_id >= 0 && e.source_zone_generation > 0 &&
               e.target_zone_generation > 0 && e.source_relay_fence > 0 && e.target_delivery_fence > 0 &&
               e.stream_generation && e.stream_sequence && e.kind >= Kind::update && e.kind <= Kind::snapshot_request &&
               e.payload.size() <= 65536 && e.created_utc < e.expires_utc && e.created_utc <= now + 30s &&
               e.expires_utc > now && e.expires_utc <= now + 5min &&
               !(e.source_zone_id == e.target_zone_id && e.source_zone_manager_id == e.target_zone_manager_id &&
                 e.source_zone_generation == e.target_zone_generation) &&
               (e.kind >= Kind::snapshot_begin ? e.payload.empty() : !e.payload.empty());
    }
    static StoreTime now() { return std::chrono::time_point_cast<StoreDuration>(std::chrono::system_clock::now()); }
    static Words args(const Envelope &e, const std::string &owner, std::optional<StoreDuration> backoff = {}) {
        boost::json::object json{{"MessageId", e.message_id},
                                 {"Kind", static_cast<int>(e.kind)},
                                 {"SourceGatewayId", e.source_gateway_id},
                                 {"SourceZoneId", e.source_zone_id},
                                 {"SourceZoneManagerId", e.source_zone_manager_id},
                                 {"SourceZoneGeneration", e.source_zone_generation},
                                 {"SourceRelayFence", e.source_relay_fence},
                                 {"TargetZoneId", e.target_zone_id},
                                 {"TargetZoneManagerId", e.target_zone_manager_id},
                                 {"TargetZoneGeneration", e.target_zone_generation},
                                 {"TargetDeliveryFence", e.target_delivery_fence},
                                 {"StreamGeneration", e.stream_generation},
                                 {"StreamSequence", e.stream_sequence},
                                 {"Payload", binary64(e.payload)},
                                 {"CreatedUtc", iso(e.created_utc)},
                                 {"ExpiresUtc", iso(e.expires_utc)}};
        Words result{e.source_gateway_id,
                     e.source_zone_manager_id,
                     std::to_string(e.source_zone_generation),
                     std::to_string(e.source_zone_id),
                     std::to_string(e.source_relay_fence),
                     owner,
                     e.target_zone_manager_id,
                     std::to_string(e.target_zone_generation),
                     std::to_string(e.target_zone_id),
                     std::to_string(e.target_delivery_fence),
                     millis(e.created_utc),
                     millis(e.expires_utc)};
        if (backoff)
            result.push_back(millis(*backoff));
        result.emplace_back("10000");
        result.push_back(serialize_envelope(json));
        return result;
    }
    Words publish_keys(const Envelope &e) const {
        return {registry_, lease(Role::relay, e.source_zone_id), lease(Role::delivery, e.target_zone_id),
                key(":bus:", e.target_zone_id), key(":route-targets:", e.source_zone_id)};
    }
    std::string owner(int target) {
        auto r = db_.command({"HGET", lease(Role::delivery, target), "owner"});
        return r->type == REDIS_REPLY_NIL ? "" : scalar(*r);
    }

  public:
    GatewayAnnouncement announce_gateway(std::string_view instance, StoreDuration ttl) override {
        static constexpr char script[] = R"lua(local t=redis.call('TIME')
local now=t[1]*1000+math.floor(t[2]/1000)
redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',now)
redis.call('ZADD',KEYS[1],now+ARGV[2],ARGV[1])
redis.call('PEXPIRE',KEYS[1],ARGV[2])
return {t[1],t[2],redis.call('ZRANGE',KEYS[1],0,-1)})lua";
        auto reply = db_.eval(script, {root_ + ":gateways"}, {std::string(instance), millis(ttl)});
        GatewayAnnouncement result{StoreTime{std::chrono::seconds(std::stoll(scalar(*reply->element[0]))) +
                                             std::chrono::microseconds(std::stoll(scalar(*reply->element[1])))},
                                   {}};
        const auto &ids = *reply->element[2];
        for (std::size_t i = 0; i < ids.elements; ++i)
            if (auto id = scalar(*ids.element[i]); id != instance)
                result.others.push_back(std::move(id));
        return result;
    }
    void retire_gateway(std::string_view instance) override {
        db_.command({"ZREM", root_ + ":gateways", std::string(instance)});
    }
    Ghost(const std::string &connection, const std::string &prefix)
        : db_(connection), root_(prefix + ":{zone-registry}:ghost-topology"),
          registry_(prefix + ":{zone-registry}:zones") {}
    std::optional<Lease> try_acquire(Role role, const GhostZoneEpoch &z, std::string_view gw,
                                     StoreDuration ttl) override {
        validate(z, gw, ttl);
        auto r = db_.eval(
            lua::Ghost::AcquireScript,
            {registry_, role_key(":epoch:", role, z.zone_id), lease(role, z.zone_id), root_ + ":fence"},
            {std::string(gw), z.zone_manager_id, std::to_string(z.generation), std::to_string(z.zone_id), millis(ttl)});
        if (r->type != REDIS_REPLY_ARRAY || r->elements < 3 || scalar(*r->element[0]) == "0")
            return {};
        return Lease{role, z, std::string(gw), std::stoll(scalar(*r->element[1])), from_ms(scalar(*r->element[2]))};
    }
    std::optional<Lease> try_renew(const Lease &l, StoreDuration ttl) override {
        validate(l.zone, l.gateway_id, ttl);
        auto r = db_.eval(lua::Ghost::RenewScript, {registry_, lease(l.role, l.zone.zone_id)},
                          {l.gateway_id, l.zone.zone_manager_id, std::to_string(l.zone.generation),
                           std::to_string(l.zone.zone_id), std::to_string(l.fencing_token), millis(ttl)});
        if (r->type == REDIS_REPLY_NIL || scalar(*r) == "0")
            return {};
        auto result = l;
        result.expires_utc = from_ms(scalar(*r));
        return result;
    }
    bool try_release(const Lease &l) override {
        validate(l.zone, l.gateway_id, 1ms);
        auto r = db_.eval(lua::Ghost::ReleaseScript, {registry_, lease(l.role, l.zone.zone_id)},
                          {l.gateway_id, l.zone.zone_manager_id, std::to_string(l.zone.generation),
                           std::to_string(l.zone.zone_id), std::to_string(l.fencing_token)});
        return r->type != REDIS_REPLY_NIL && scalar(*r) != "0";
    }
    bool try_get_lease(Role role, int zone, Lease &out) override {
        out = {};
        auto r = db_.eval(lua::Ghost::GetLeaseScript, {registry_, lease(role, zone)}, {std::to_string(zone)});
        if (r->type != REDIS_REPLY_ARRAY || r->elements != 5)
            return false;
        try {
            out = {role,
                   {zone, scalar(*r->element[1]), std::stoll(scalar(*r->element[2]))},
                   scalar(*r->element[0]),
                   std::stoll(scalar(*r->element[3])),
                   from_ms(scalar(*r->element[4]))};
            return true;
        } catch (const std::logic_error &) {
            return false;
        }
    }
    std::string publish(const Envelope &e) override {
        if (!valid(e, now()) || e.kind == Kind::snapshot_request)
            throw std::invalid_argument("Invalid ghost envelope");
        auto r = db_.eval(lua::Ghost::PublishScript, publish_keys(e), args(e, owner(e.target_zone_id)));
        if (r->type == REDIS_REPLY_NIL)
            throw std::runtime_error("Ghost publish fenced");
        return scalar(*r);
    }
    std::vector<bool> publish_batch(const std::vector<Envelope> &batch) override {
        if (batch.empty())
            return {};
        auto time = now();
        auto &first = batch.front();
        for (auto &e : batch)
            if (!valid(e, time) || e.kind == Kind::snapshot_request || e.source_zone_id != first.source_zone_id ||
                e.target_zone_id != first.target_zone_id)
                throw std::invalid_argument("Invalid ghost batch");
        auto delivery = owner(first.target_zone_id);
        auto keys = publish_keys(first);
        std::vector<Words> encoded;
        encoded.reserve(batch.size());
        for (const auto &e : batch)
            encoded.push_back(args(e, delivery));
        return db_.eval_batch(lua::Ghost::PublishScript, keys, encoded);
    }
    bool try_publish_snapshot_request(const Envelope &e, const Lease &l, StoreDuration backoff) override {
        if (e.kind != Kind::snapshot_request || l.role != Role::delivery || l.zone.zone_id != e.target_zone_id ||
            l.fencing_token != e.target_delivery_fence || backoff < 1ms || !valid(e, now()))
            return false;
        auto dedupe = std::format("{}:request:{}:{}:{}:{}:{}:{}:{}", root_, e.source_zone_id, e.source_zone_generation,
                                  e.source_relay_fence, e.target_zone_id, e.target_zone_generation,
                                  e.target_delivery_fence, e.stream_generation);
        return db_.eval(lua::Ghost::RequestScript,
                        {registry_, lease(Role::relay, e.source_zone_id), lease(Role::delivery, e.target_zone_id),
                         dedupe, key(":control:", e.source_zone_id)},
                        args(e, l.gateway_id, backoff))
                   ->type != REDIS_REPLY_NIL;
    }
    std::vector<StoreStreamEntry> read(int zone, std::string_view after, int count) override {
        return read_streams(
            *db_.command({"XREAD", "COUNT", std::to_string(count), "STREAMS", key(":bus:", zone), std::string(after)}));
    }
    bool has_gameplay_history(int zone) override { return db_.command({"XLEN", key(":bus:", zone)})->integer > 0; }
    std::vector<int> get_known_targets(int zone) override {
        auto r = db_.command({"SMEMBERS", key(":route-targets:", zone)});
        std::vector<int> result;
        for (size_t i = 0; i < r->elements; ++i) {
            try {
                auto id = number(scalar(*r->element[i]), 0);
                if (std::ranges::find(result, id) == result.end())
                    result.push_back(id);
            } catch (const std::invalid_argument &) {
            }
        }
        return result;
    }
    std::vector<StoreStreamEntry> read_control(int zone, std::string_view after, int count) override {
        return read_streams(*db_.command(
            {"XREAD", "COUNT", std::to_string(count), "STREAMS", key(":control:", zone), std::string(after)}));
    }
};
} // namespace
void compose_ghost(Stores &s, const std::string &connection, const std::string &prefix) {
    s.ghost_topology = std::make_shared<Ghost>(connection, prefix);
    s.zone_epochs = std::make_shared<Epochs>(connection, prefix);
}
} // namespace seamless::gateway::store_detail

namespace seamless::gateway {
std::optional<GhostBusEnvelope> parse_ghost_stream_entry(const StoreStreamEntry &entry) {
    auto it = std::ranges::find(entry.values, std::string("data"), &std::pair<std::string, std::string>::first);
    if (it == entry.values.end())
        return {};
    try {
        auto doc = boost::json::parse(it->second);
        auto &o = doc.as_object();
        auto text = [&](const char *field) -> std::string {
            auto value = o.if_contains(field);
            return value && !value->is_null() ? boost::json::value_to<std::string>(*value) : std::string{};
        };
        auto integer = [&]<typename T>(const char *field, T fallback) {
            auto value = o.if_contains(field);
            if (!value)
                return fallback;
            if (!value->is_int64() && !value->is_uint64())
                throw std::invalid_argument("Non-integer ghost stream field");
            return value->to_number<T>();
        };
        auto time = [&](const char *field) { return o.contains(field) ? store_detail::parse_utc(text(field)) : minimum_utc; };
        auto payload = common::base64_decode(text("Payload"));
        if (!payload)
            return {};
        GhostBusEnvelope e;
        e.message_id = text("MessageId");
        e.kind = static_cast<GhostEnvelopeKind>(integer("Kind", int{}));
        e.source_gateway_id = text("SourceGatewayId");
        e.source_zone_id = integer("SourceZoneId", int{});
        e.source_zone_manager_id = text("SourceZoneManagerId");
        e.source_zone_generation = integer("SourceZoneGeneration", std::int64_t{});
        e.source_relay_fence = integer("SourceRelayFence", std::int64_t{});
        e.target_zone_id = integer("TargetZoneId", int{});
        e.target_zone_manager_id = text("TargetZoneManagerId");
        e.target_zone_generation = integer("TargetZoneGeneration", std::int64_t{});
        e.target_delivery_fence = integer("TargetDeliveryFence", std::int64_t{});
        e.stream_generation = integer("StreamGeneration", std::uint64_t{});
        e.stream_sequence = integer("StreamSequence", std::uint64_t{});
        e.payload.assign(payload->begin(), payload->end());
        e.created_utc = time("CreatedUtc");
        e.expires_utc = time("ExpiresUtc");
        return e;
    } catch (const std::exception &) {
        return {};
    }
}
} // namespace seamless::gateway
