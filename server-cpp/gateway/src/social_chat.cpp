#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/social_chat.hpp>
#include <seamless/gateway/stores_chat.hpp>
#include <cstdio>

namespace seamless::gateway {
using netpacket::packets::ChatMessagePacket;
using netpacket::packets::ChatSendRequestPacket;
// After UTF-16 slicing a dangling surrogate is possible. System.Text.Json
// emits the replacement character for it; packet serialization sees the original.
std::string chat_json_text(std::string text) {
    for (std::size_t i=0;i+2<text.size();++i) {
        if (static_cast<unsigned char>(text[i])==0xed &&
            (static_cast<unsigned char>(text[i+1])&0xe0)==0xa0 &&
            (static_cast<unsigned char>(text[i+2])&0xc0)==0x80) {
            text.replace(i,3,"\xef\xbf\xbd");
            i+=2;
        }
    }
    return text;
}
namespace {
void failure(Ports &p, const char *kind) {
    if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1, {kind, "exception"});
    std::fprintf(stderr, "[ERROR] Realtime effect failed: %s\n", kind);
}
template<class F> void guarded(Ports &p, const char *kind, F action) {
    try { action(); } catch (...) { failure(p, kind); }
}
std::string failure_text(ChatSendResult result) {
    switch (result) {
    case ChatSendResult::rate_limited: return "\u767a\u8a00\u304c\u901f\u3059\u304e\u307e\u3059\u3002\u5c11\u3057\u5f85\u3063\u3066\u304b\u3089\u9001\u4fe1\u3057\u3066\u304f\u3060\u3055\u3044\u3002";
    case ChatSendResult::no_party: return "\u30d1\u30fc\u30c6\u30a3\u306b\u6240\u5c5e\u3057\u3066\u3044\u306a\u3044\u305f\u3081\u3001\u30d1\u30fc\u30c6\u30a3\u30c1\u30e3\u30c3\u30c8\u306f\u4f7f\u3048\u307e\u305b\u3093\u3002";
    case ChatSendResult::no_guild: return "\u30ae\u30eb\u30c9\u306b\u6240\u5c5e\u3057\u3066\u3044\u306a\u3044\u305f\u3081\u3001\u30ae\u30eb\u30c9\u30c1\u30e3\u30c3\u30c8\u306f\u4f7f\u3048\u307e\u305b\u3093\u3002";
    default: return {};
    }
}
void message(Ports &p, GatewaySession &s, ChatChannel channel, const std::string &raw) {
    auto &st = stores(p);
    std::optional<std::string> party, guild;
    st.party_store->try_get_party_id_by_user(s.user_id, party);
    st.guild_store->try_get_guild_id_by_user(s.user_id, guild);
    std::string text;
    auto result = try_send_chat(*st.chat_rate_limits, s.user_id, channel, raw, party.has_value(), guild.has_value(), p.clock.utc(), text);
    if (result != ChatSendResult::accepted) {
        auto reason = failure_text(result);
        if (!reason.empty()) p.send_control(s.client_peer, ChatMessagePacket{static_cast<int>(channel), {}, {}, reason, s.current_zone_name, true});
        return;
    }
    ChatMessagePacket packet{static_cast<int>(channel), s.user_id, s.display_name, text, s.current_zone_name, false};
    if (channel == ChatChannel::party) {
        // ResolveChatRecipients performs a fresh membership lookup.
        std::optional<PartyData> data;
        if (st.party_store->try_get_party_id_by_user(s.user_id, party) && st.party_store->try_get_party(*party, data)) {
            for (const auto &member : data->members) {
                GatewaySession *recipient{};
                p.state.sessions.for_each_by_client([&](GatewaySession &candidate) {
                    if (!recipient && candidate.user_id == member) recipient = &candidate;
                });
                if (recipient) p.send_control(recipient->client_peer, packet);
            }
        }
        if (st.party_store->try_get_party_id_by_user(s.user_id, party) && !party->empty()) {
            guarded(p, "party", [&] {
                auto id = common::make_guid().value();
                std::erase(id, '-');
                st.party_realtime_bus->publish({id, p.config.gateway_id, PartyRealtimeKind::party_chat, *party,
                                                s.user_id, {}, 0, chat_json_text(text), {}, s.display_name});
            });
        }
        return;
    }
    p.state.sessions.for_each_by_client([&](GatewaySession &candidate) {
        if (channel == ChatChannel::global || (!s.current_zone_manager_id.empty() &&
            candidate.current_zone_manager_id == s.current_zone_manager_id))
            p.send_control(candidate.client_peer, packet);
    });
    auto publish = [&p, channel, user=s.user_id, zone=s.current_zone_id, name=s.current_zone_name, text,
                    manager=s.current_zone_manager_id, display=s.display_name] {
        guarded(p, "chat", [&] {
            RealtimeChatRouter(p.config.gateway_id, *stores(p).realtime_bus).publish(channel,user,zone,name,chat_json_text(text),manager,display);
        });
        return true;
    };
    if (p.state.sends.in_transaction()) p.state.sends.defer_effect(false, std::move(publish));
    else publish();
}
} // namespace
void register_social_chat(Ports &p) {
    for (auto side : {SocketSide::client, SocketSide::zone})
        p.subscribe<ChatSendRequestPacket>(side, 1, [&p](PacketSource src, const auto &packet) {
            auto *s = p.state.sessions.find_by_client(src.peer);
            if (!s || packet.channel < 0 || packet.channel > 2) return; // Remote rejects guild before lookup.
            auto channel = static_cast<ChatChannel>(packet.channel);
            if (channel == ChatChannel::party) guarded(p, "party_chat", [&] { message(p,*s,channel,packet.text); });
            else message(p,*s,channel,packet.text);
        });
    p.on(Stage::realtime, [&p] {
        guarded(p, "chat_drain", [&] {
            RealtimeChatRouter(p.config.gateway_id, *stores(p).realtime_bus).drain(128, [&](const auto &envelope) {
                RealtimeChatDispatcher::dispatch(envelope,p.state.sessions.entries_by_client(),
                    [](const auto &s){return s.current_zone_id;}, [](const auto &s){return s.current_zone_manager_id;},
                    [&](const auto &s,const auto &packet){p.send_control(s.client_peer,packet);});
            });
        });
    });
}
} // namespace seamless::gateway
