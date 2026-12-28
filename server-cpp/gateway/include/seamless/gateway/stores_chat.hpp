#pragma once
#include "stores_social.hpp"
#include <packets.hpp>
#include <seamless/common/crypto.hpp>

namespace seamless::gateway {
class RealtimeChatRouter {
    std::string gateway_;
    IRealtimeMessageBus &bus_;

  public:
    RealtimeChatRouter(std::string gateway, IRealtimeMessageBus &bus) : gateway_(std::move(gateway)), bus_(bus) {}
    void publish(RealtimeChatEnvelope value) {
        if (value.channel == ChatChannel::global || value.channel == ChatChannel::say)
            bus_.publish(std::move(value));
    }
    void publish(ChatChannel channel, std::string user, int zone, std::string zone_name, std::string text,
                 std::string manager = {}, std::string display_name = {});
    int drain(int limit, const std::function<void(const RealtimeChatEnvelope &)> &sink) {
        return bus_.drain(limit, [&](const auto &e) {
            if (e.source_gateway_id != gateway_ && (e.channel == ChatChannel::global || e.channel == ChatChannel::say))
                sink(e);
        });
    }
    static bool should_deliver_to_zone(const RealtimeChatEnvelope &e, int, std::string_view manager = {}) {
        return e.channel == ChatChannel::global ||
               (e.channel == ChatChannel::say && !e.zone_manager_id.empty() && e.zone_manager_id == manager);
    }
};
struct RealtimeChatDispatcher {
    template <class Recipients, class GetZone, class GetManager, class Deliver>
    static int dispatch(const RealtimeChatEnvelope &e, const Recipients &recipients, GetZone zone, GetManager manager,
                        Deliver deliver) {
        netpacket::packets::ChatMessagePacket message{
            static_cast<int>(e.channel), e.sender_user_id, e.sender_display_name, e.text, e.zone_name, false};
        int delivered = 0;
        for (const auto &recipient : recipients)
            if (RealtimeChatRouter::should_deliver_to_zone(e, zone(recipient), manager(recipient))) {
                deliver(recipient, message);
                ++delivered;
            }
        return delivered;
    }
};
class DeterministicRealtimeBusHub {
    struct Endpoint;
    std::shared_ptr<std::vector<std::weak_ptr<Endpoint>>> endpoints_ =
        std::make_shared<std::vector<std::weak_ptr<Endpoint>>>();

  public:
    std::shared_ptr<IRealtimeMessageBus> connect();
};
} // namespace seamless::gateway
