#include <seamless/gateway/progress_text.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gateway/progress_read.hpp>
#include <set>

namespace seamless::gateway {
std::string read_body(ProgressRead op, const RemoteProgressConsumer &c, std::int64_t revision) {
    auto body = std::string("{\"ProtocolVersion\":2,\"UserId\":") + progress_json_string(c.user_id) +
                ",\"SessionEpoch\":" + std::to_string(c.session_epoch);
    if (op != ProgressRead::player)
        body += ",\"AckThroughRevision\":" + std::to_string(revision);
    body += ",\"AuthSessionId\":" + progress_json_string(c.auth_session_id) +
            ",\"ConsumerEpoch\":" + std::to_string(c.consumer_epoch) +
            ",\"ConsumerClaimId\":" + progress_json_string(c.consumer_claim_id) +
            ",\"GatewayInstanceId\":" + progress_json_string(c.gateway_instance_id) +
            ",\"RoutingOwnerFencingToken\":" + std::to_string(c.routing_owner_fencing_token);
    if (op == ProgressRead::player)
        body += ",\"QueryKind\":\"Player\"";
    return body + "}";
}
bool valid_coordinator_snapshot(const boost::json::object &p) {
    auto array = [&](const char *k) -> const boost::json::array & {
        static const boost::json::array empty;
        auto *v = p.if_contains(k);
        return v ? v->as_array() : empty;
    };
    for (auto name : {"Inventory", "Equipment"}) {
        bool equipment = std::string_view(name) == "Equipment";
        std::set<std::int64_t> seen;
        for (const auto &v : array(name)) {
            const auto &row=v.as_object();
            const auto *stack=row.if_contains("StackId");
            if (!stack) return false;
            const auto guid=gameshared::trim(stack->as_string());
            if (guid.size()!=36) return false;
            for (std::size_t i=0;i<guid.size();++i) {
                char c=guid[i];
                if (i==8 || i==13 || i==18 || i==23) {
                    if (c!='-') return false;
                } else if (!(c>='0' && c<='9') && !(c>='a' && c<='f') && !(c>='A' && c<='F')) return false;
            }
            if (!equipment && (!row.contains("Quantity") || row.at("Quantity").as_int64()<=0)) return false;
            auto *slot = row.if_contains(equipment ? "EquipmentSlot" : "Slot");
            auto n = slot ? slot->as_int64() : 0;
            if (n < 0 || n >= (equipment ? 3 : 24) || !seen.insert(n).second)
                return false;
        }
    }
    auto blank = [](const auto &value) {
        return !progress_nonblank(value.as_string());
    };
    for (const auto &v : array("Quests")) {
        auto &q = v.as_object();
        if (!q.contains("QuestId") || blank(q.at("QuestId")))
            return false;
        if (auto *counts = q.if_contains("ObjectiveCounts"))
            for (const auto &n : counts->as_array())
                if (n.as_int64() < 0)
                    return false;
    }
    for (const auto &v : array("EnemyKills"))
        if (!v.as_object().contains("EnemyId") || blank(v.as_object().at("EnemyId")) || (v.as_object().contains("Count") && v.as_object().at("Count").as_int64()<0))
            return false;
    return array("SkillLoadout").empty() || array("SkillLoadout").size() == 6;
}
ProgressReadReply decode_read(ProgressRead op, std::string_view body, const RemoteProgressConsumer &consumer,
                              int version, std::string_view fingerprint, bool *valid_response) {
    if (valid_response) *valid_response=false;
    try {
        auto value = boost::json::parse(body);
        const auto &o = value.as_object();
        auto outcome = std::string(o.at("Outcome").as_string());
        static const std::set<std::string> allowed{
            "Ok", "InvalidInput", "SessionExpired", "ConsumerSuperseded", "Busy", "Unavailable"};
        if (!allowed.contains(outcome))
            return {};
        ProgressReadReply result;
        if (op == ProgressRead::player) {
            auto *v = o.if_contains("Player");
            auto *cat = o.if_contains("CatalogVersion");
            auto *hash = o.if_contains("CatalogFingerprint");
            if (outcome == "Ok") {
                if (!v || !cat || !hash || cat->as_int64() <= 0 || cat->as_int64() > INT32_MAX ||
                    !valid_progress_player(v->as_object(), consumer.user_id, static_cast<int>(cat->as_int64()),
                                           hash->as_string()))
                    return {};
                if (valid_response) *valid_response=true;
                if (cat->as_int64() != version || hash->as_string() != fingerprint ||
                    !valid_coordinator_snapshot(v->as_object())) {
                    ProgressReadReply invalid;
                    invalid.coordinator_invalid = true;
                    return invalid;
                }
                auto *revision = v->as_object().if_contains("ProgressRevision");
                result.revision = revision ? revision->as_int64() : 0;
                result.player = std::make_shared<PlayerSnapshot>(decode_player_snapshot(v->as_object()));
            } else if ((v && !v->is_null()) || (cat && cat->as_int64() != 0) ||
                       (hash && !hash->as_string().empty()))
                return {};
        } else {
            auto *events = o.if_contains("Events");
            auto *remaining = o.if_contains("Remaining");
            auto n = events ? events->as_array().size() : 0;
            bool more = remaining && remaining->as_bool();
            if (outcome != "Ok" && (n || more))
                return {};
            if (op == ProgressRead::ack && n)
                return {};
            if (op == ProgressRead::invalidations && (n > 64 || (more && n != 64)))
                return {};
            std::set<std::string> ids;
            if (events)
                for (const auto &event : events->as_array()) {
                    const auto &row = event.as_object();
                    auto id = std::string(row.at("OutboxId").as_string());
                    auto revision = row.at("ProgressRevision").as_int64();
                    auto kind = row.at("EventKind").as_string();
                    if (!progress_guid(id) || !ids.insert(id).second || revision <= result.revision ||
                        !progress_nonblank(kind,512,128))
                        return {};
                    if (auto *event_id = row.if_contains("EventId");
                        event_id && !event_id->as_string().empty() && !progress_guid(event_id->as_string()))
                        return {};
                    result.revision = revision;
                }
        }
        if (valid_response) *valid_response=true;
        result.outcome = outcome;
        return result;
    } catch (const std::exception &) {
        return {};
    }
}
} // namespace seamless::gateway
