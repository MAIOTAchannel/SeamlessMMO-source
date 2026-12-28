#include <seamless/zonemanager/redis.hpp>
#include <seamless/common/config.hpp>
#include "redis_scripts.hpp"
#include <boost/json.hpp>
#include <hiredis/hiredis.h>
#include <algorithm>
#include <charconv>
#include <cctype>
#include <mutex>
#include <thread>
#include <utility>

namespace seamless::zonemanager {
namespace json = boost::json;

std::optional<Number> decimal(std::string_view text) {
    if (text.empty() || text.front() < '0' || text.front() > '9') return {};
    Number value{};
    const auto [end, error] = std::from_chars(text.data(), text.data() + text.size(), value);
    if (error != std::errc{} || end != text.data() + text.size()) return {};
    return value;
}

namespace {
std::string_view trim(std::string_view text) {
    const auto first = text.find_first_not_of(" \t\r\n");
    if (first == std::string_view::npos) return {};
    return text.substr(first, text.find_last_not_of(" \t\r\n") - first + 1);
}

std::string lower(std::string_view text) {
    std::string result(text);
    std::ranges::transform(result, result.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    return result;
}

int option_number(std::string_view value, int minimum, int maximum) {
    const auto number = decimal(value);
    if (!number || *number < minimum || *number > maximum)
        throw common::ConfigurationError("Invalid Redis connection configuration.");
    return static_cast<int>(*number);
}

json::value convert(const redisReply& reply) {
    switch (reply.type) {
    case REDIS_REPLY_NIL: return nullptr;
    case REDIS_REPLY_INTEGER: return static_cast<Number>(reply.integer);
    case REDIS_REPLY_STRING:
    case REDIS_REPLY_STATUS: return json::string(std::string_view(reply.str, reply.len));
    case REDIS_REPLY_ARRAY: {
        json::array array;
        array.reserve(reply.elements);
        for (std::size_t i = 0; i < reply.elements; ++i) array.push_back(convert(*reply.element[i]));
        return array;
    }
    default: throw RedisError{};
    }
}
}

struct Redis::Slot {
    redisContext* context{};
    bool authenticated{};
    std::mutex mutex;
};

Redis::Redis(std::string connection, std::string prefix, unsigned connections)
    : root_(std::move(prefix) + ":{zone-registry}:") {
    std::optional<int> connect_timeout;
    std::string_view remaining(connection);
    while (!remaining.empty()) {
        const auto comma = remaining.find(',');
        const auto part = trim(remaining.substr(0, comma));
        remaining = comma == std::string_view::npos ? std::string_view{} : remaining.substr(comma + 1);
        if (part.empty()) continue;
        const auto equals = part.find('=');
        if (equals != std::string_view::npos) {
            const auto key = lower(trim(part.substr(0, equals)));
            const auto value = trim(part.substr(equals + 1));
            if (key == "password") password_ = value;
            else if (key == "user") user_ = value;
            else if (key == "defaultdatabase") database_ = option_number(value, 0, 2147483647);
            else if (key == "synctimeout") sync_timeout_ms_ = option_number(value, 1, 2147483647);
            else if (key == "connecttimeout") connect_timeout = option_number(value, 1, 2147483647);
            else if (key == "connectretry") connect_retries_ = option_number(value, 0, 2147483647);
            else if (key == "abortconnect") {
                auto parsed = common::parse_boolean(value);
                if (!parsed) throw common::ConfigurationError("Invalid Redis abortConnect value.");
                abort_connect_ = *parsed;
            }
            else if (key == "ssl" && lower(value) != "false")
                throw common::ConfigurationError("TLS Redis endpoints require hiredis SSL support.");
            continue;
        }
        if (!host_.empty()) throw common::ConfigurationError("Multiple Redis endpoints are unsupported.");
        if (part.starts_with('[')) {
            const auto close = part.find(']');
            if (close == std::string_view::npos) throw common::ConfigurationError("Invalid Redis endpoint.");
            host_ = part.substr(1, close - 1);
            if (close + 1 < part.size()) {
                if (part[close + 1] != ':') throw common::ConfigurationError("Invalid Redis endpoint.");
                port_ = option_number(part.substr(close + 2), 1, 65535);
            }
        } else {
            const auto colon = part.find(':');
            if (colon != std::string_view::npos && part.find(':', colon + 1) == std::string_view::npos) {
                host_ = part.substr(0, colon);
                port_ = option_number(part.substr(colon + 1), 1, 65535);
            } else {
                host_ = part;
            }
        }
    }
    if (host_.empty()) throw common::ConfigurationError("Invalid Redis endpoint.");
    connect_timeout_ms_ = connect_timeout.value_or(std::max(5000, sync_timeout_ms_));
    if (connections == 0) throw common::ConfigurationError("Redis requires at least one connection.");
    slots_.reserve(connections);
    for (unsigned i = 0; i < connections; ++i) slots_.push_back(std::make_unique<Slot>());
}

Redis::~Redis() {
    for (const auto& slot : slots_) disconnect(*slot);
}

void Redis::disconnect(Slot& slot) {
    if (slot.context) redisFree(slot.context);
    slot.context = nullptr;
    if (std::exchange(slot.authenticated, false)) --connected_;
}

namespace {
using SteadyClock = std::chrono::steady_clock;

timeval timeout(int milliseconds) {
    return {milliseconds / 1000, (milliseconds % 1000) * 1000};
}

int remaining_ms(SteadyClock::time_point deadline) {
    const auto remaining = std::chrono::ceil<std::chrono::milliseconds>(deadline - SteadyClock::now()).count();
    if (remaining <= 0) throw RedisError{};
    return static_cast<int>(remaining);
}

void set_timeout(redisContext* context, int milliseconds) {
    if (redisSetTimeout(context, timeout(milliseconds)) != REDIS_OK) throw RedisError{};
}
}

void Redis::connect(Slot& slot, SteadyClock::time_point deadline) {
    slot.context = redisConnectWithTimeout(host_.c_str(), port_, timeout(remaining_ms(deadline)));
    try {
        if (!slot.context || slot.context->err) throw RedisError{};
        if (!password_.empty() || !user_.empty()) {
            set_timeout(slot.context, remaining_ms(deadline));
            if (user_.empty()) command(slot, {"AUTH", password_});
            else command(slot, {"AUTH", user_, password_});
        }
        if (database_ != 0) {
            set_timeout(slot.context, remaining_ms(deadline));
            command(slot, {"SELECT", std::to_string(database_)});
        }
        set_timeout(slot.context, sync_timeout_ms_);
        slot.authenticated = true;
        ++connected_;
    } catch (...) {
        disconnect(slot);
        throw;
    }
}

void Redis::verify_startup() {
    // Call before starting listeners or timers. Only this connection is needed to
    // prove readiness; other slots connect as requests arrive.
    auto& slot = *slots_.front();
    using namespace std::chrono;
    const auto ready = [&](int budget_ms) {
        const auto deadline = SteadyClock::now() + milliseconds(budget_ms);
        try {
            connect(slot, deadline);
            set_timeout(slot.context, std::min(remaining_ms(deadline), sync_timeout_ms_));
            if (command(slot, {"PING"}) != "PONG") throw RedisError{};
            set_timeout(slot.context, sync_timeout_ms_);
            return true;
        } catch (const RedisError&) {
            disconnect(slot);
            return false;
        }
    };
    const auto settle = milliseconds(100);
    for (int attempt = 0; attempt < std::max(1, connect_retries_); ++attempt) {
        if (ready(connect_timeout_ms_)) return;
    }
    if (abort_connect_) {
        throw RedisStartupError("Unhandled exception. StackExchange.Redis.RedisConnectionException: "
            "It was not possible to connect to the redis server(s). Error connecting right now. "
            "To allow this multiplexer to continue retrying until it's able to connect, use abortConnect=false "
            "in your connection string or AbortOnConnectFail=false in your code.");
    }
    const auto deadline = steady_clock::now() + milliseconds(sync_timeout_ms_);
    while (steady_clock::now() < deadline) {
        const auto remaining = duration_cast<milliseconds>(deadline - steady_clock::now());
        const auto wait = std::min(settle, remaining);
        if (wait.count() <= 0) break;
        std::this_thread::sleep_for(wait);
        const auto budget = duration_cast<milliseconds>(deadline - steady_clock::now()).count();
        if (budget > 0 && ready(static_cast<int>(std::min<Number>(connect_timeout_ms_, budget)))) return;
    }
    throw RedisStartupError("Unhandled exception. StackExchange.Redis.RedisConnectionException: "
        "The message timed out in the backlog attempting to send because no connection became available (" +
        std::to_string(sync_timeout_ms_) + "ms) - command=PING");
}

json::value Redis::command(Slot& slot, const std::vector<std::string>& arguments) {
    std::vector<const char*> data;
    std::vector<std::size_t> lengths;
    for (const auto& argument : arguments) {
        data.push_back(argument.data());
        lengths.push_back(argument.size());
    }
    ++operations_;
    std::unique_ptr<redisReply, decltype(&freeReplyObject)> reply(
        static_cast<redisReply*>(redisCommandArgv(slot.context, static_cast<int>(data.size()), data.data(), lengths.data())),
        &freeReplyObject);
    if (!reply) {
        disconnect(slot);
        // A lost reply can follow a successful write. Retry on the next operation.
        throw RedisError{};
    }
    return convert(*reply);
}

json::value Redis::eval(std::string_view script, std::initializer_list<std::string_view> keys,
                        std::initializer_list<std::string> args) {
    std::vector<std::string> command_args{"EVAL", std::string(script), std::to_string(keys.size())};
    for (const auto key : keys) command_args.push_back(root_ + std::string(key));
    command_args.insert(command_args.end(), args);
    for (const auto& slot : slots_) {
        std::unique_lock lock(slot->mutex, std::try_to_lock);
        if (!lock) continue;
        if (!slot->context) connect(*slot, SteadyClock::now() + std::chrono::milliseconds(connect_timeout_ms_));
        return command(*slot, command_args);
    }
    throw RedisError{};
}

namespace {
using std::to_string;
constexpr auto zones = "zones";
constexpr auto endpoints = "endpoints";
constexpr auto runtime_ids = "runtime-zone-ids";
constexpr auto lineages = "runtime-zone-lineages";
constexpr auto zone_expiry = "zone-expiry";
constexpr auto reservations = "reservations";
constexpr auto reservation_expiry = "reservation-expiry";
constexpr auto watermarks = "query-watermarks";
constexpr auto watermark_expiry = "query-watermark-expiry";
constexpr auto counters = "counters";

std::string string_field(const json::object& data, const char* name) {
    return std::string(data.at(name).as_string());
}

Number numeric_field(const json::object& data, const char* name) {
    const auto* field = data.if_contains(name);
    if (!field) return 0;
    if (field->is_string()) {
        if (auto parsed = decimal(field->as_string())) return *parsed;
        throw RedisError{};
    }
    return field->to_number<Number>();
}

Zone decode_zone(const json::value& value) {
    const auto document = json::parse(value.as_string());
    const auto& data = document.as_object();
    Zone zone{};
    zone.id = string_field(data, "id");
    zone.name = string_field(data, "n");
    zone.ip = string_field(data, "ip");
    zone.port = static_cast<int>(numeric_field(data, "p"));
    if (data.contains("z") && !data.at("z").is_null()) zone.runtime_id = static_cast<int>(numeric_field(data, "z"));
    zone.generation = numeric_field(data, "g");
    zone.revision = numeric_field(data, "r");
    zone.expiry = numeric_field(data, "e");
    zone.sequence = numeric_field(data, "hs");
    zone.players = static_cast<int>(numeric_field(data, "pc"));
    zone.draining = data.at("d").as_bool();
    return zone;
}

Reservation decode_reservation(const json::value& value) {
    const auto document = json::parse(value.as_string());
    const auto& data = document.as_object();
    auto version = numeric_field(data, "qv");
    if (version == 0) version = numeric_field(data, "ag");
    return {string_field(data, "s"), string_field(data, "z"), numeric_field(data, "zg"),
        {numeric_field(data, "of"), version}, numeric_field(data, "e")};
}

Result decode_result(const json::value& value) {
    const auto& data = value.as_array();
    Result result(static_cast<Status>(data.at(0).as_int64()));
    if (data.size() > 1) result.zone = decode_zone(data[1]);
    if (data.size() > 2) result.reservation = decode_reservation(data[2]);
    return result;
}

class RedisRegistry final : public Registry {
public:
    RedisRegistry(Redis& redis, Number limit, Number retention) : redis_(redis), limit_(limit), retention_(retention) {}

    Result register_zone(Zone zone, Number ttl, bool runtime_lineage, const std::optional<Resume>& resume) override {
        if (!valid_registration(zone, ttl) || (runtime_lineage && !zone.runtime_id)) return {Status::invalid};
        if (resume && (blank(resume->id) || resume->generation <= 0 || resume->generation > limit_)) return {Status::invalid};
        const auto endpoint = zone.ip + ":" + to_string(zone.port);
        const auto runtime = zone.runtime_id ? to_string(*zone.runtime_id) : "";
        if (runtime_lineage) {
            return decode_result(redis_.eval(scripts::registry_registerruntime,
                {zones, endpoints, runtime_ids, zone_expiry, reservations, reservation_expiry, lineages},
                {zone.id, zone.name, zone.ip, to_string(zone.port), endpoint, runtime, to_string(ttl), to_string(limit_),
                    resume ? resume->id : "", resume ? to_string(resume->generation) : "0"}));
        }
        return decode_result(redis_.eval(scripts::registry_register,
            {zones, endpoints, runtime_ids, zone_expiry, reservations, reservation_expiry},
            {zone.id, to_string(zone.generation), zone.name, zone.ip, to_string(zone.port), endpoint, runtime, to_string(ttl)}));
    }

    Result heartbeat(const std::string& id, Number generation, Number sequence, int players, Number ttl) override {
        return decode_result(redis_.eval(scripts::registry_heartbeat, {zones, zone_expiry},
            {id, to_string(generation), to_string(sequence), to_string(players), to_string(ttl)}));
    }

    Result drain(const std::string& id, Number generation, Number revision, bool enabled) override {
        return decode_result(redis_.eval(scripts::registry_drain, {zones},
            {id, to_string(generation), to_string(revision), enabled ? "1" : "0"}));
    }

    Result select(const Query& query) override {
        if (!valid_query(query)) return {Status::invalid};
        json::array excluded;
        for (const auto& id : query.excluded_ids) excluded.emplace_back(id);
        return decode_result(redis_.eval(scripts::registry_select,
            {zones, endpoints, runtime_ids, zone_expiry, reservations, reservation_expiry, watermarks, watermark_expiry, counters},
            {query.session, to_string(query.fence.owner), to_string(query.fence.version), query.preferred,
                query.excluded, json::serialize(excluded), to_string(query.ttl)}));
    }

    bool release(const std::string& session, Fence fence) override {
        return redis_.eval(scripts::registry_release, {reservations, reservation_expiry, watermarks, watermark_expiry},
            {session, to_string(fence.owner), to_string(fence.version)}).as_int64() != 0;
    }

    bool remove_expired(const std::string& id, Number generation, Number expiry) override {
        return redis_.eval(scripts::registry_removeexpired,
            {zones, endpoints, runtime_ids, zone_expiry, reservations, reservation_expiry},
            {id, to_string(generation), to_string(expiry)}).as_int64() != 0;
    }

    int sweep() override {
        return static_cast<int>(redis_.eval(scripts::registry_sweepexpired,
            {zones, endpoints, runtime_ids, zone_expiry, reservations, reservation_expiry, watermarks, watermark_expiry},
            {to_string(retention_)}).as_int64());
    }

    std::optional<Zone> get(const std::string& id) override {
        const auto value = redis_.eval(scripts::registry_getzone, {zones}, {id});
        if (value.is_null()) return {};
        return decode_zone(value);
    }

    std::optional<Zone> get_retained(const std::string& id) override {
        const auto value = redis_.eval(scripts::registry_getretained, {zones}, {id});
        if (value.is_null()) return {};
        return decode_zone(value);
    }

    std::optional<Reservation> reservation(const std::string& session) override {
        const auto value = redis_.eval(scripts::registry_getreservation, {reservations, reservation_expiry, zones}, {session});
        if (value.is_null()) return {};
        return decode_reservation(value);
    }

    Snapshot snapshot() override {
        const auto value = redis_.eval(scripts::registry_snapshot, {zones, reservations});
        Snapshot result;
        for (const auto& item : value.as_array().at(0).as_array()) result.zones.push_back(decode_zone(item));
        for (const auto& item : value.as_array().at(1).as_array()) result.reservations.push_back(decode_reservation(item));
        std::ranges::sort(result.zones, {}, &Zone::id);
        std::ranges::sort(result.reservations, {}, &Reservation::session);
        return result;
    }
private:
    Redis& redis_;
    Number limit_, retention_;
};
}

std::unique_ptr<Registry> make_redis_registry(Redis& redis, Number limit, Number retention) {
    if (limit < 1 || limit > maximum_generation) throw std::invalid_argument("Invalid generation limit");
    if (retention < 0) throw std::invalid_argument("Invalid expired retention");
    return std::make_unique<RedisRegistry>(redis, limit, retention);
}
}
