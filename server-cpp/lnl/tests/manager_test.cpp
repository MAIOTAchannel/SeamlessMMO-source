#include "seamless/lnl/net_manager.hpp"
#include <atomic>
#include <gtest/gtest.h>
#include <latch>
#include <thread>
namespace seamless::lnl {
namespace {
using namespace std::chrono_literals;
class Policy final : public IChannelThreeFragmentPolicy {
  public:
    bool allow_complete = true;
    std::atomic<unsigned> retained{}, completed{}, rejected{}, windows{};
    bool can_receive(std::uint32_t) override { return true; }
    Token try_reserve_reorder_window(std::uint32_t) override { return std::make_unique<Reservation>(); }
    Token try_begin(std::uint32_t, unsigned, unsigned, View) override {
        return std::make_unique<Reservation>();
    }
    bool try_retain(Reservation &, unsigned, std::size_t) override {
        ++retained;
        return true;
    }
    bool try_allocate_completed(Reservation &, std::size_t) override { return allow_complete; }
    bool is_expired(Reservation &) override { return false; }
    void release(Token, ReleaseReason why) noexcept override {
        if (why == ReleaseReason::completed)
            ++completed;
        if (why == ReleaseReason::rejected)
            ++rejected;
    }
    void release_reorder_window(Token, ReleaseReason) noexcept override { ++windows; }
};
class FragmentTest : public testing::TestWithParam<bool> {};
TEST_P(FragmentTest, ReservationControlsDelivery) {
    auto policy = std::make_shared<Policy>();
    Settings cfg;
    cfg.channel_three_policy = policy;
    policy->allow_complete = GetParam();
    NetManager server(cfg), client(cfg);
    ASSERT_TRUE(server.start(0, true));
    ASSERT_TRUE(client.start(0, true));
    auto id = client.connect("::1", server.local_port(), "key");
    ASSERT_TRUE(id);
    bool delivered = false, closed = false, server_ready = false, client_ready = false, sent = false;
    Bytes bytes(50000);
    for (std::size_t i = 0; i < bytes.size(); ++i)
        bytes[i] = static_cast<std::uint8_t>(i);
    auto deadline = std::chrono::steady_clock::now() + 5s;
    while (std::chrono::steady_clock::now() < deadline && !delivered && !closed) {
        server.poll_events([&](const Event &e) {
            if (e.type == EventType::request) {
                EXPECT_TRUE(server.accept_if_key(e, "key"));
            }
            if (e.type == EventType::connected)
                server_ready = server.activate_channel_three(e.peer);
            if (e.type == EventType::received) {
                EXPECT_EQ(e.channel, 3u);
                EXPECT_EQ(bytes, e.data);
                delivered = true;
            }
            if (e.type == EventType::disconnected) {
                EXPECT_EQ(e.reason, DisconnectReason::invalid_protocol);
                closed = true;
            }
        });
        client.poll_events([&](const Event &e) {
            if (e.type == EventType::connected)
                client_ready = client.activate_channel_three(e.peer);
        });
        if (!sent && server_ready && client_ready) {
            ASSERT_TRUE(client.send(*id, bytes, 3, DeliveryMethod::reliable_ordered));
            sent = true;
        }
        std::this_thread::sleep_for(2ms);
    }
    EXPECT_TRUE(sent);
    EXPECT_EQ(delivered, GetParam());
    EXPECT_EQ(closed, !GetParam());
    server.stop();
    client.stop();
    EXPECT_GT(policy->retained.load(), 1u);
    EXPECT_EQ(policy->completed.load(), GetParam() ? 1u : 0u);
    EXPECT_EQ(policy->rejected.load(), GetParam() ? 0u : 1u);
    EXPECT_EQ(policy->windows.load(), 2u);
}
INSTANTIATE_TEST_SUITE_P(ChannelThree, FragmentTest, testing::Bool());

TEST(NetManagerConcurrency, MainThreadSendRacesReceiveLogicAndDisconnect) {
    Settings cfg;
    cfg.update_time = 1ms;
    NetManager server(cfg), client(cfg);
    ASSERT_TRUE(server.start(0, false));
    ASSERT_TRUE(client.start(0, false));
    auto remote = client.connect("127.0.0.1", server.local_port(), "race");
    ASSERT_TRUE(remote);

    std::optional<NetPeer> server_peer;
    bool client_connected = false;
    unsigned reliable_received = 0;
    unsigned echoes = 0;
    auto poll_server = [&] {
        server.poll_events([&](const Event& event) {
            if (event.type == EventType::request) {
                EXPECT_TRUE(server.accept_if_key(event, "race"));
            }
            if (event.type == EventType::connected)
                server_peer = event.peer;
            if (event.type == EventType::received && event.method == DeliveryMethod::reliable_ordered) {
                EXPECT_EQ(event.data, Bytes{static_cast<std::uint8_t>(reliable_received++)});
                EXPECT_TRUE(server.send(event.peer, event.data, 0, DeliveryMethod::unreliable));
            }
        });
    };
    auto poll_client = [&] {
        client.poll_events([&](const Event& event) {
            if (event.type == EventType::connected) client_connected = true;
            if (event.type == EventType::received) ++echoes;
        });
    };
    auto deadline = std::chrono::steady_clock::now() + 5s;
    while (std::chrono::steady_clock::now() < deadline && !(server_peer && client_connected)) {
        poll_server();
        poll_client();
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_TRUE(server_peer);
    ASSERT_TRUE(client_connected);
    EXPECT_FALSE(server.send(*remote, Bytes{0}, 0, DeliveryMethod::unreliable));

    constexpr unsigned reliable_count = 192;
    for (unsigned i = 0; i < reliable_count; ++i) {
        ASSERT_TRUE(client.send(*remote, Bytes{static_cast<std::uint8_t>(i)}, 1, DeliveryMethod::reliable_ordered));
        poll_server();
        poll_client();
        if (i % 8 == 0) std::this_thread::sleep_for(1ms);
    }
    deadline = std::chrono::steady_clock::now() + 5s;
    while (std::chrono::steady_clock::now() < deadline && (reliable_received < reliable_count || echoes == 0)) {
        poll_server();
        poll_client();
        std::this_thread::sleep_for(1ms);
    }
    ASSERT_EQ(reliable_received, reliable_count);
    ASSERT_GT(echoes, 0u);

    std::latch begin_disconnect(1);
    std::atomic<bool> disconnected{false};
    std::jthread disconnector([&] {
        begin_disconnect.wait();
        EXPECT_TRUE(client.disconnect(*remote));
        disconnected = true;
    });
    bool accepted = false;
    const Bytes body{42};
    for (unsigned i = 0; i < 16; ++i)
        accepted |= client.send(*remote, body, 0, DeliveryMethod::unreliable);
    begin_disconnect.count_down();
    while (!disconnected) {
        client.send(*remote, body, 0, DeliveryMethod::unreliable);
        client.send(*remote, body, 2, DeliveryMethod::sequenced);
        std::this_thread::yield();
    }
    disconnector.join();
    EXPECT_TRUE(accepted);
    for (unsigned i = 0; i < 128; ++i)
        EXPECT_FALSE(client.send(*remote, body, 0, DeliveryMethod::unreliable));

    client.stop();
    EXPECT_FALSE(client.send(*remote, body, 0, DeliveryMethod::unreliable));
    server.stop();
}
} // namespace
} // namespace seamless::lnl
