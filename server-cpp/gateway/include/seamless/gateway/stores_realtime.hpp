#pragma once
#include "stores_validation.hpp"
#include <boost/json.hpp>
namespace seamless::gateway::store_detail {
// Default System.Text.Json encoding for the string fields of the Redis envelopes.
inline std::string json_string(std::string_view value) {
    auto units = boost::locale::conv::utf_to_utf<char16_t>(value.data(), value.data()+value.size(), boost::locale::conv::stop);
    std::string out = "\"";
    constexpr std::string_view hex = "0123456789ABCDEF";
    for (char16_t c : units) {
        switch (c) {
        case u'\b': out += "\\b"; break;
        case u'\t': out += "\\t"; break;
        case u'\n': out += "\\n"; break;
        case u'\f': out += "\\f"; break;
        case u'\r': out += "\\r"; break;
        case u'\\': out += "\\\\"; break;
        default:
            if (c < 32 || c >= 127 || std::u16string_view(u"\"&'+<>`").find(c) != std::u16string_view::npos) {
                out += "\\u";
                for (int shift : {12, 8, 4, 0})
                    out += hex[(c >> shift) & 15];
            } else {
                out += static_cast<char>(c);
            }
        }
    }
    out += '"';
    return out;
}
inline std::string serialize_envelope(const boost::json::object &fields) {
    std::string out = "{";
    for (auto &field : fields) {
        if (out.size() > 1)
            out += ',';
        out += json_string(field.key());
        out += ':';
        auto &v = field.value();
        if (v.is_string() && field.key() != "Payload") {
            out += json_string(v.as_string());
        } else if (v.is_array()) {
            out += '[';
            bool first = true;
            for (auto &item : v.as_array()) {
                if (!first)
                    out += ',';
                out += json_string(item.as_string());
                first = false;
            }
            out += ']';
        } else {
            // Byte[] is written by Utf8JsonWriter directly as base64.
            out += boost::json::serialize(v);
        }
    }
    out += '}';
    return out;
}
inline bool valid(const RealtimeChatEnvelope &v) {
    return canonical(v.message_id, 64, true) && canonical(v.source_gateway_id, 64, true) &&
           canonical(v.sender_user_id, 128, true) && canonical(v.sender_display_name, 128, false) && v.zone_id >= 0 &&
           canonical(v.zone_name, 128, true) && canonical(v.zone_manager_id, 128, v.channel == ChatChannel::say) &&
           canonical(v.text, 200, true) && (v.channel == ChatChannel::say || v.channel == ChatChannel::global);
}
inline bool valid(const PartyRealtimeEnvelope &v) {
    auto kind = v.kind;
    return kind >= PartyRealtimeKind::invite && kind <= PartyRealtimeKind::party_chat &&
           canonical(v.message_id, 64, true) && canonical(v.source_gateway_id, 64, true) &&
           canonical(v.party_id, 160, kind != PartyRealtimeKind::presence_changed) &&
           canonical(v.user_id, 128,
                     kind == PartyRealtimeKind::invite || kind == PartyRealtimeKind::presence_changed ||
                         kind == PartyRealtimeKind::party_chat) &&
           canonical(v.from_user_id, 128, kind == PartyRealtimeKind::invite) && v.revision >= 0 &&
           v.affected_user_ids.size() <= 5 &&
           std::ranges::all_of(v.affected_user_ids, [](const auto &s) { return canonical(s, 128, true); }) &&
           canonical(v.text, 200, kind == PartyRealtimeKind::party_chat) &&
           canonical(v.sender_display_name, 128, false);
}
inline bool valid(const GuildRealtimeEnvelope &v) {
    if (!canonical(v.message_id, 64, true) || !canonical(v.source_gateway_id, 64, true) ||
        !canonical(v.guild_id, 160, true) || v.revision < 0 || !canonical(v.user_id, 128, false) ||
        !canonical(v.from_user_id, 128, false) || !canonical(v.text, 200, false) ||
        !canonical(v.sender_display_name, 128, false) || !canonical(v.guild_name, 96, false))
        return false;
    switch (v.kind) {
    case GuildRealtimeKind::guild_changed:
        return v.revision > 0 && v.user_id.empty() && v.from_user_id.empty() && v.text.empty();
    case GuildRealtimeKind::guild_chat:
        return !v.user_id.empty() && v.from_user_id.empty() && !v.text.empty();
    case GuildRealtimeKind::invite:
        return v.revision > 0 && !v.user_id.empty() && !v.from_user_id.empty() && v.text.empty();
    }
    return false;
}
template <class Bus, class Envelope> class NullBus final : public Bus {
  public:
    bool is_ready() override { return true; }
    std::int64_t invalid_message_count() override { return 0; }
    std::int64_t dropped_message_count() { return 0; }
    void publish(Envelope e) override {
        if constexpr (std::is_same_v<Envelope, GuildRealtimeEnvelope>)
            if (!valid(e))
                throw std::invalid_argument("Invalid guild realtime envelope");
    }
    int drain(int limit, const std::function<void(const Envelope &)> &sink) override {
        if constexpr (std::is_same_v<Envelope, GuildRealtimeEnvelope>)
            if (limit <= 0 || !sink)
                throw std::invalid_argument("Invalid guild realtime drain");
        return 0;
    }
};
inline boost::json::object encode(const RealtimeChatEnvelope &v) {
    boost::json::object o;
    o["MessageId"] = boost::json::value_from(v.message_id);
    o["SourceGatewayId"] = boost::json::value_from(v.source_gateway_id);
    o["Channel"] = static_cast<int>(v.channel);
    o["SenderUserId"] = boost::json::value_from(v.sender_user_id);
    o["ZoneId"] = boost::json::value_from(v.zone_id);
    o["ZoneName"] = boost::json::value_from(v.zone_name);
    o["Text"] = boost::json::value_from(v.text);
    o["ZoneManagerId"] = boost::json::value_from(v.zone_manager_id);
    o["SenderDisplayName"] = boost::json::value_from(v.sender_display_name);
    return o;
}
inline void decode(const boost::json::object &o, RealtimeChatEnvelope &v) {
    v.message_id = boost::json::value_to<std::string>(o.at("MessageId"));
    v.source_gateway_id = boost::json::value_to<std::string>(o.at("SourceGatewayId"));
    if (o.contains("Channel"))
        v.channel = static_cast<ChatChannel>(boost::json::value_to<int>(o.at("Channel")));
    v.sender_user_id = boost::json::value_to<std::string>(o.at("SenderUserId"));
    if (o.contains("ZoneId"))
        v.zone_id = boost::json::value_to<int>(o.at("ZoneId"));
    v.zone_name = boost::json::value_to<std::string>(o.at("ZoneName"));
    v.text = boost::json::value_to<std::string>(o.at("Text"));
    if (o.contains("ZoneManagerId"))
        v.zone_manager_id = boost::json::value_to<std::string>(o.at("ZoneManagerId"));
    if (o.contains("SenderDisplayName"))
        v.sender_display_name = boost::json::value_to<std::string>(o.at("SenderDisplayName"));
}
inline boost::json::object encode(const PartyRealtimeEnvelope &v) {
    boost::json::object o;
    o["MessageId"] = boost::json::value_from(v.message_id);
    o["SourceGatewayId"] = boost::json::value_from(v.source_gateway_id);
    o["Kind"] = static_cast<int>(v.kind);
    o["PartyId"] = boost::json::value_from(v.party_id);
    o["UserId"] = boost::json::value_from(v.user_id);
    o["FromUserId"] = boost::json::value_from(v.from_user_id);
    o["Revision"] = boost::json::value_from(v.revision);
    o["Text"] = boost::json::value_from(v.text);
    o["AffectedUserIds"] = boost::json::value_from(v.affected_user_ids);
    o["SenderDisplayName"] = boost::json::value_from(v.sender_display_name);
    return o;
}
inline void decode(const boost::json::object &o, PartyRealtimeEnvelope &v) {
    v.message_id = boost::json::value_to<std::string>(o.at("MessageId"));
    v.source_gateway_id = boost::json::value_to<std::string>(o.at("SourceGatewayId"));
    if (o.contains("Kind"))
        v.kind = static_cast<PartyRealtimeKind>(boost::json::value_to<int>(o.at("Kind")));
    v.party_id = boost::json::value_to<std::string>(o.at("PartyId"));
    v.user_id = boost::json::value_to<std::string>(o.at("UserId"));
    v.from_user_id = boost::json::value_to<std::string>(o.at("FromUserId"));
    if (o.contains("Revision"))
        v.revision = boost::json::value_to<std::int64_t>(o.at("Revision"));
    v.text = boost::json::value_to<std::string>(o.at("Text"));
    v.affected_user_ids = boost::json::value_to<std::vector<std::string>>(o.at("AffectedUserIds"));
    if (o.contains("SenderDisplayName"))
        v.sender_display_name = boost::json::value_to<std::string>(o.at("SenderDisplayName"));
}
inline boost::json::object encode(const GuildRealtimeEnvelope &v) {
    boost::json::object o;
    o["MessageId"] = boost::json::value_from(v.message_id);
    o["SourceGatewayId"] = boost::json::value_from(v.source_gateway_id);
    o["Kind"] = static_cast<int>(v.kind);
    o["GuildId"] = boost::json::value_from(v.guild_id);
    o["Revision"] = boost::json::value_from(v.revision);
    o["UserId"] = boost::json::value_from(v.user_id);
    o["FromUserId"] = boost::json::value_from(v.from_user_id);
    o["Text"] = boost::json::value_from(v.text);
    o["SenderDisplayName"] = boost::json::value_from(v.sender_display_name);
    o["GuildName"] = boost::json::value_from(v.guild_name);
    return o;
}
inline void decode(const boost::json::object &o, GuildRealtimeEnvelope &v) {
    v.message_id = boost::json::value_to<std::string>(o.at("MessageId"));
    v.source_gateway_id = boost::json::value_to<std::string>(o.at("SourceGatewayId"));
    if (o.contains("Kind"))
        v.kind = static_cast<GuildRealtimeKind>(boost::json::value_to<int>(o.at("Kind")));
    v.guild_id = boost::json::value_to<std::string>(o.at("GuildId"));
    if (o.contains("Revision"))
        v.revision = boost::json::value_to<std::int64_t>(o.at("Revision"));
    if (o.contains("UserId"))
        v.user_id = boost::json::value_to<std::string>(o.at("UserId"));
    if (o.contains("FromUserId"))
        v.from_user_id = boost::json::value_to<std::string>(o.at("FromUserId"));
    if (o.contains("Text"))
        v.text = boost::json::value_to<std::string>(o.at("Text"));
    if (o.contains("SenderDisplayName"))
        v.sender_display_name = boost::json::value_to<std::string>(o.at("SenderDisplayName"));
    if (o.contains("GuildName"))
        v.guild_name = boost::json::value_to<std::string>(o.at("GuildName"));
}
} // namespace seamless::gateway::store_detail
