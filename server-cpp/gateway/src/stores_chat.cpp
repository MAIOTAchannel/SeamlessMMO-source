#include <seamless/gateway/stores_chat.hpp>
#include <seamless/gateway/stores_validation.hpp>

namespace seamless::gateway {
void RealtimeChatRouter::publish(ChatChannel channel, std::string user, int zone, std::string zone_name,
                                 std::string text, std::string manager, std::string display_name) {
    if (channel != ChatChannel::global && channel != ChatChannel::say)
        return;
    if (channel == ChatChannel::say) {
        auto chars = boost::locale::conv::utf_to_utf<char16_t>(manager);
        if (std::ranges::all_of(chars, store_detail::whitespace))
            return;
    }
    auto id = common::make_guid().value();
    std::erase(id, '-');
    publish({id, gateway_, channel, std::move(user), zone, std::move(zone_name), std::move(text), std::move(manager),
             std::move(display_name)});
}
struct DeterministicRealtimeBusHub::Endpoint final : IRealtimeMessageBus {
    std::shared_ptr<std::vector<std::weak_ptr<Endpoint>>> peers;
    std::deque<RealtimeChatEnvelope> queue;
    explicit Endpoint(decltype(peers) members) : peers(std::move(members)) {}
    bool is_ready() override { return true; }
    std::int64_t invalid_message_count() override { return 0; }
    void publish(RealtimeChatEnvelope e) override {
        std::erase_if(*peers, [](const auto &weak) { return weak.expired(); });
        for (auto &weak : *peers)
            if (auto peer = weak.lock())
                peer->queue.push_back(e);
    }
    int drain(int limit, const std::function<void(const RealtimeChatEnvelope &)> &sink) override {
        if (limit <= 0)
            throw std::out_of_range("Invalid realtime chat drain count");
        int n = 0;
        while (n < limit && !queue.empty()) {
            auto value = std::move(queue.front());
            queue.pop_front();
            sink(value);
            ++n;
        }
        return n;
    }
};
std::shared_ptr<IRealtimeMessageBus> DeterministicRealtimeBusHub::connect() {
    auto endpoint = std::make_shared<Endpoint>(endpoints_);
    endpoints_->push_back(endpoint);
    return endpoint;
}
} // namespace seamless::gateway
