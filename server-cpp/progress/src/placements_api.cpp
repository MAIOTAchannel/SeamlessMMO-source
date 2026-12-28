#include "placements_request.hpp"
#include <seamless/progress/routes.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/common/crypto.hpp>
#include <charconv>
#include <utility>

namespace seamless::progress {
namespace {
enum class Action { prepare, activate, close, switch_zone, cancel, orphan };

using namespace placements;

// Program.cs binds these routes using the ASP.NET web JSON defaults.
bool bind(const DtoValue& body, Placement& p, Action action) {
    auto& c = p.consumer;
    return bind_dto_object(body, [&](std::string_view key, const DtoValue& value) {
        auto is = [&](std::string_view name) { return dto_name(key, name); };
        std::string* string_field = nullptr;
        std::int64_t* number = nullptr;
        if (is("ProtocolVersion")) return dto_int32(value, p.version);
        if (is("UserId")) string_field = &c.user;
        else if (is("SessionEpoch")) number = &c.session;
        else if (is("AuthSessionId")) string_field = &c.auth;
        else if (is("ConsumerEpoch")) number = &c.epoch;
        else if (is("ConsumerClaimId")) string_field = &c.claim;
        else if (is("GatewayInstanceId")) string_field = &c.gateway;
        else if (is("RoutingOwnerFencingToken")) number = &c.token;
        else if (is("PlacementId")) string_field = &p.id;
        else if (is("ZoneId")) {
            string_field = &p.zone;
            p.null_zone = value.is_null();
        } else if (action != Action::cancel && is("ZoneName")) string_field = &p.name;
        else if (action == Action::orphan && is("ZoneHeartbeatExpiredForSec")) number = &p.heartbeat;
        if (string_field && !dto_string(value, *string_field)) return false;
        if (number && !dto_int64(value, *number)) return false;
        return true;
    });
}

bool bind(const DtoValue& body, Request& request, Action action) {
    if (action != Action::close && action != Action::switch_zone)
        return bind(body, request.destination, action);
    bool null_source = false;
    bool null_destination = false;
    const bool bound = bind_dto_object(body, [&](std::string_view key, const DtoValue& value) {
        auto is = [&](std::string_view name) { return dto_name(key, name); };
        if (action == Action::switch_zone && is("Source")) {
            null_source = value.is_null();
            request.source = {};
            if (!null_source && !bind(value, request.source, action)) return false;
        } else if (is(action == Action::switch_zone ? "Destination" : "Placement")) {
            null_destination = value.is_null();
            request.destination = {};
            if (!null_destination && !bind(value, request.destination, action)) return false;
        } else if (is(action == Action::switch_zone ? "SourceFinalSequence" : "FinalSequence")) {
            if (!dto_int64(value, request.sequence)) return false;
        } else if (action == Action::switch_zone) {
            if (is("TransferId") && !dto_string(value, request.transfer)) return false;
            if (is("HandoffId") && !dto_string(value, request.handoff)) return false;
            if (is("HandoffPayloadHash") && !dto_string(value, request.payload)) return false;
        }
        return true;
    });
    request.missing_nested = null_source || null_destination;
    return bound;
}

bool canonical_guid(const std::string& value) {
    return common::is_guid_d(value) && value != "00000000-0000-0000-0000-000000000000" &&
        value.find_first_of("ABCDEF") == value.npos;
}

}

bool placements::valid_placement(const Placement& p, bool zone_name_required) {
    const auto& c = p.consumer;
    return p.version == 2 && valid_user(c.user) && c.user.size() <= 512 && c.session > 0 &&
        canonical_guid(c.auth) && c.epoch > 0 && canonical_guid(c.claim) && valid_user(c.gateway) &&
        c.gateway.size() <= 512 && c.token > 0 && canonical_guid(p.id) &&
        p.zone.size() <= 128 && valid_user(p.zone) &&
        (!zone_name_required || (p.name.size() <= 128 && valid_user(p.name))) && p.heartbeat >= 0;
}

namespace {
void append_number(std::string& bytes, std::uint64_t value, unsigned width) {
    for (unsigned i = width; i > 0; --i) bytes.push_back(static_cast<char>(value >> ((i - 1) * 8)));
}

void append_string(std::string& bytes, std::string_view value) {
    append_number(bytes, value.size(), 4);
    bytes.append(value);
}

void append_placement(std::string& bytes, const Placement& p) {
    const auto& c = p.consumer;
    append_number(bytes, static_cast<std::uint64_t>(p.version), 4);
    append_string(bytes, c.user);
    append_number(bytes, static_cast<std::uint64_t>(c.session), 8);
    append_string(bytes, c.auth);
    append_number(bytes, static_cast<std::uint64_t>(c.epoch), 8);
    append_string(bytes, c.claim);
    append_string(bytes, c.gateway);
    append_number(bytes, static_cast<std::uint64_t>(c.token), 8);
    append_string(bytes, p.id);
    append_string(bytes, p.zone);
    append_string(bytes, p.name);
}

}

std::optional<std::string> placements::switch_hash(const Request& request) {
    std::string bytes;
    append_string(bytes, "seamless-zone-placement-switch-v1");
    append_placement(bytes, request.source);
    append_placement(bytes, request.destination);
    append_number(bytes, static_cast<std::uint64_t>(request.sequence), 8);
    append_string(bytes, request.transfer);
    append_string(bytes, request.handoff);
    append_string(bytes, request.payload);
    auto digest = common::sha256(bytes);
    if (!digest) return {};
    constexpr char hex[] = "0123456789abcdef";
    std::string hash;
    for (unsigned char byte : *digest) {
        hash.push_back(hex[byte >> 4]);
        hash.push_back(hex[byte & 15]);
    }
    return hash;
}

namespace {
Param text(const std::string& value) { return {25, value}; }
Param uuid(const std::string& value) { return {2950, value}; }
Param bigint(std::int64_t value) { return {20, std::to_string(value)}; }

struct InvalidColumn {};

std::optional<std::int64_t> read_bigint(const Result& rows, int column) {
    if (PQftype(rows.get(), column) != 20) throw InvalidColumn{};
    auto value = field(rows, 0, column);
    if (!value) return {};
    std::int64_t result{};
    auto [end, error] = std::from_chars(value->data(), value->data() + value->size(), result);
    if (error != std::errc{} || end != value->data() + value->size()) throw InvalidColumn{};
    return result;
}

std::string required(const Result& rows, int column, Oid type) {
    auto value = field(rows, 0, column);
    if (!value || PQftype(rows.get(), column) != type) throw InvalidColumn{};
    return *value;
}

std::string_view lock_current_consumer(Services& svc, PGconn* c, const Consumer& owner) {
    if (svc.proof || !enter_runtime_gate(c)) return "Unavailable";
    if (svc.pool.has_catalog_failure()) throw DbError("");
    query(c, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",
          {text("trade-user:" + owner.user)});
    svc.pool.ensure_current_generation(c, svc.generation);
    auto current = read_bigint(query(c, "SELECT session_epoch FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",
                                  {text(owner.user)}), 0);
    if (!current) return "PlayerNotRegistered";
    if (*current != owner.session) return "SessionExpired";
    auto found = read_bigint(query(c, R"(SELECT consumer_epoch FROM trade_proof.player_progress_consumer
WHERE user_id=$1 AND auth_session_id=$2 AND session_epoch=$3 AND consumer_epoch=$4
  AND consumer_claim_id=$5 AND gateway_instance_id=$6 AND routing_owner_fencing_token=$7 FOR UPDATE;)",
        {text(owner.user), uuid(owner.auth), bigint(owner.session), bigint(owner.epoch),
         uuid(owner.claim), text(owner.gateway), bigint(owner.token)}), 0);
    if (!found) return "ConsumerSuperseded";
    return runtime_allowed(c, false) ? "" : "Unavailable";
}

struct Row {
    std::int64_t session;
    std::string zone, name, state;
    std::optional<std::int64_t> sequence;
    std::optional<std::string> reason;
    bool matches(const Placement& p) const {
        return session == p.consumer.session && zone == p.zone && name == p.name;
    }
};

std::optional<Row> load(PGconn* c, const Placement& p, bool cancel = false) {
    auto rows = query(c, cancel ?
        "SELECT session_epoch,zone_id,state,final_event_sequence,close_reason FROM trade_proof.player_zone_placement WHERE user_id=$1 AND placement_id=$2 FOR UPDATE;" :
        "SELECT session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason FROM trade_proof.player_zone_placement WHERE user_id=$1 AND placement_id=$2 FOR UPDATE;",
        {text(p.consumer.user), uuid(p.id)});
    if (!PQntuples(rows.get())) return {};
    const int state_column = cancel ? 2 : 3;
    auto session = read_bigint(rows, 0);
    if (!session || PQftype(rows.get(), state_column + 2) != 25) throw InvalidColumn{};
    return Row{*session, required(rows, 1, 25), cancel ? "" : required(rows, 2, 25),
               required(rows, state_column, 25), read_bigint(rows, state_column + 1), field(rows, 0, state_column + 2)};
}

bool can_seal(PGconn* c, const Placement& p, std::int64_t sequence) {
    return read_bigint(query(c, "SELECT max(event_sequence) FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2;",
                            {text(p.consumer.user), uuid(p.id)}), 0).value_or(0) <= sequence;
}

bool updated_one(const Result& result) {
    return std::string_view(PQcmdTuples(result.get())) == "1";
}

bool seal(PGconn* c, const Placement& p, std::int64_t sequence) {
    return updated_one(query(c,
        "UPDATE trade_proof.player_zone_placement SET state='Closed', final_event_sequence=$1,close_reason='Sealed' WHERE user_id=$2 AND placement_id=$3 AND state='Active';",
        {bigint(sequence), text(p.consumer.user), uuid(p.id)}));
}

bool activate(PGconn* c, const Placement& p) {
    return updated_one(query(c,
        "UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id=$1 AND placement_id=$2 AND state='Prepared';",
        {text(p.consumer.user), uuid(p.id)}));
}

std::string_view run_lifecycle(PGconn* c, const Placement& p, Action action, std::int64_t sequence) {
    const auto row = load(c, p);
    if (action == Action::prepare) {
        if (!row) {
            query(c, "INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES($1,$2,$3,$4,$5,'Prepared');",
                  {text(p.consumer.user), uuid(p.id), bigint(p.consumer.session), text(p.zone), text(p.name)});
            return "Ok";
        }
        if (!row->matches(p)) return "IdempotencyConflict";
        return row->state == "Prepared" || row->state == "Active" || row->state == "Closed" ? "Ok" : "InvalidPlacement";
    }
    if (!row) return "InvalidPlacement";
    if (!row->matches(p)) return "IdempotencyConflict";
    if (action == Action::activate) {
        if (row->state == "Active" || (row->state == "Closed" && row->reason == "Sealed")) return "Ok";
        if (row->state != "Prepared") return "InvalidPlacement";
        auto count = read_bigint(query(c, "SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=$1 AND state='Active';",
                                      {text(p.consumer.user)}), 0);
        if (!count) throw std::logic_error("Active placement count was null.");
        if (*count != 0) return "ActivePlacementExists";
        return activate(c, p) ? "Ok" : "InvalidPlacement";
    }
    if (row->state == "Closed")
        return row->reason == "Sealed" && row->sequence == sequence ? "Ok" : "IdempotencyConflict";
    if (row->state != "Active") return "InvalidPlacement";
    if (!can_seal(c, p, sequence)) return "FinalSequenceTooLow";
    return seal(c, p, sequence) ? "Ok" : "InvalidPlacement";
}

std::string_view run_cancel_or_orphan(PGconn* c, Transaction& tx, const Placement& p, bool cancel) {
    const auto row = load(c, p, cancel);
    if (!row) return "InvalidPlacement";
    const auto user = text(p.consumer.user);
    const auto id = uuid(p.id);
    if (cancel) {
        if (row->session != p.consumer.session) return "InvalidPlacement";
        if (row->zone != p.zone) return "IdempotencyConflict";
        if (row->state == "Closed")
            return row->sequence == 0 && row->reason == "PreparedCanceled" ? "Ok" : "InvalidPlacement";
        if (row->state != "Prepared") return "InvalidPlacement";
    } else {
        if (row->state == "Closed") return "Ok";
        if ((row->state != "Prepared" && row->state != "Active") || !row->matches(p)) return "InvalidPlacement";
        if (p.heartbeat < 300) return "InvalidInput";
        if (read_bigint(query(c, "SELECT count(*) FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=$1;", {user}), 0) != 0)
            return "RecoveryRequired";
    }
    if (read_bigint(query(c, "SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=$1 AND placement_id=$2;",
                          {user, id}), 0) != 0)
        return cancel ? "InvalidPlacement" : "RecoveryRequired";
    if (!updated_one(query(c, cancel ?
        "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' WHERE user_id=$1 AND placement_id=$2 AND state='Prepared';" :
        "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' WHERE user_id=$1 AND placement_id=$2 AND state IN ('Prepared','Active');",
        {user, id}))) throw DbError("");
    tx.commit();
    return "Ok";
}

std::string_view run_switch(PGconn* c, Transaction& tx, const Request& r, const std::string& hash) {
    const auto& s = r.source;
    const auto& d = r.destination;
    const auto user = text(d.consumer.user);
    const auto receipt = query(c, R"(SELECT handoff_id,input_hash,handoff_payload_hash,
  source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
  destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,
  final_event_sequence,outcome
FROM trade_proof.player_zone_switch_result
WHERE user_id=$1 AND transfer_id=$2 FOR UPDATE;)", {user, uuid(r.transfer)});
    if (PQntuples(receipt.get())) {
        // Read all receipt columns even if an earlier field already differs.
        const auto handoff = required(receipt, 0, 2950);
        const auto input_hash = required(receipt, 1, 25);
        const auto payload = required(receipt, 2, 25);
        const auto source_id = required(receipt, 3, 2950);
        const auto source_session = read_bigint(receipt, 4);
        const auto source_zone = required(receipt, 5, 25);
        const auto source_name = required(receipt, 6, 25);
        const auto destination_id = required(receipt, 7, 2950);
        const auto destination_session = read_bigint(receipt, 8);
        const auto destination_zone = required(receipt, 9, 25);
        const auto destination_name = required(receipt, 10, 25);
        const auto sequence = read_bigint(receipt, 11);
        const auto outcome = required(receipt, 12, 25);
        if (!source_session || !destination_session || !sequence) throw InvalidColumn{};
        return outcome == "Ok" && input_hash == hash && handoff == r.handoff && payload == r.payload &&
            source_id == s.id && source_session == s.consumer.session && source_zone == s.zone && source_name == s.name &&
            destination_id == d.id && destination_session == d.consumer.session && destination_zone == d.zone &&
            destination_name == d.name && sequence == r.sequence ? "Ok" : "IdempotencyConflict";
    }
    const auto source = load(c, s);
    const auto destination = load(c, d);
    if (!source || !destination) return "InvalidPlacement";
    if (!source->matches(s) || !destination->matches(d)) return "IdempotencyConflict";
    if (source->state != "Active" || destination->state != "Prepared") return "InvalidPlacement";
    if (!can_seal(c, s, r.sequence)) return "FinalSequenceTooLow";
    const bool closed = seal(c, s, r.sequence);
    const bool activated = activate(c, d);
    if (!closed || !activated) throw std::logic_error("Placement changed while locked.");

    if (!updated_one(query(c, R"(INSERT INTO trade_proof.player_zone_switch_result(
  user_id,transfer_id,handoff_id,input_hash,handoff_payload_hash,
  source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
  destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,
  final_event_sequence,outcome)
VALUES($1,$2,$3,$4,$5,
  $6,$7,$8,$9,
  $10,$11,$12,$13,
  $14,'Ok');)",
        {user, uuid(r.transfer), uuid(r.handoff), text(hash), text(r.payload),
         uuid(s.id), bigint(s.consumer.session), text(s.zone), text(s.name),
         uuid(d.id), bigint(d.consumer.session), text(d.zone), text(d.name), bigint(r.sequence)})))
        throw std::logic_error("Switch receipt was not recorded.");
    tx.commit();
    return "Ok";
}

std::string_view execute(Services& svc, const Request& r, Action action, const std::string& hash) {
    const bool cancel = action == Action::cancel;
    const bool orphan = action == Action::orphan;
    try {
        auto lease = svc.pool.acquire();
        auto c = lease.get();
        Transaction tx(c);
        auto failure = lock_current_consumer(svc, c, r.destination.consumer);
        if (!failure.empty()) return failure;
        if (cancel || orphan) return run_cancel_or_orphan(c, tx, r.destination, cancel);
        if (action == Action::switch_zone) return run_switch(c, tx, r, hash);
        auto outcome = run_lifecycle(c, r.destination, action, r.sequence);
        if (outcome == "Ok") tx.commit();
        return outcome;
    } catch (const DbError& error) {
        if (!cancel && !orphan && error.state == "23505") return "ActivePlacementExists";
    } catch (const InvalidColumn&) {
        svc.pool.schema_failure_flag() = true;
    }
    svc.metrics.save_failures.add(1, {"zone_placement"});
    return "Unavailable";
}

std::string header(const common::HttpRequest& http, std::string_view name) {
    auto [begin, end] = http.equal_range(name);
    std::string value;
    for (auto it = begin; it != end; ++it) {
        if (it != begin) value += ',';
        value += it->value();
    }
    return value;
}

common::HttpResponse reply(std::string_view outcome, std::string_view id = {}) {
    return aspnet_json_reply(common::http::status::ok, boost::json::object{
        {"Outcome", outcome}, {"PlacementId", id}, {"Message", ""}});
}

common::HttpResponse handle(Services& svc, const common::HttpRequest& http, Action action) {
    std::string json;
    if (auto status = read_json_body(http, json)) return common::response(*status);
    auto body = parse_dto_json(json);
    Request r;
    if (!body || !bind(*body, r, action))
        return common::response(common::http::status::bad_request);
    if (r.missing_nested) return reply("InvalidInput");

    const bool switching = action == Action::switch_zone;
    const auto& source = switching ? r.source : r.destination;
    const auto& destination = r.destination;
    if (source.null_zone || header(http, "X-Progress-Zone-Id") != source.zone ||
        header(http, "X-Progress-Destination-Zone-Id") != (switching ? destination.zone : ""))
        return reply("ZoneIdentityMismatch", destination.id);
    if (!valid_placement(destination, action != Action::cancel) || r.sequence < 0)
        return reply("InvalidInput", destination.id);

    std::string hash;
    if (switching) {
        if (!valid_placement(source, true) || source.consumer != destination.consumer || source.id == destination.id ||
            !canonical_guid(r.transfer) || !canonical_guid(r.handoff) || r.payload.size() != 64 ||
            r.payload.find_first_not_of("0123456789abcdef") != r.payload.npos)
            return reply("InvalidInput", destination.id);
        auto computed = switch_hash(r);
        if (!computed) return reply("InvalidInput", destination.id);
        hash = std::move(*computed);
    }
    std::string_view outcome;
    if (!svc.dispatcher.run(destination.consumer.user, [&] { outcome = execute(svc, r, action, hash); }))
        outcome = "Busy";
    return reply(outcome, destination.id);
}
}

void register_placements_api(common::HttpServer& server, Services& services) {
    const auto post = [&](std::string path, Action action) {
        server.route(common::http::verb::post, "/api/progress/placements/" + path,
            [&services, action](const common::HttpRequest& http, const auto&) { return handle(services, http, action); });
    };
    post("prepare", Action::prepare);
    post("activate", Action::activate);
    post("close", Action::close);
    post("switch", Action::switch_zone);
    post("prepared/cancel", Action::cancel);
    post("orphan/close", Action::orphan);
}
}
