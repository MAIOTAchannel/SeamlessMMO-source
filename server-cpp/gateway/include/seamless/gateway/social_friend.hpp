#pragma once
#include <seamless/gateway/social_http.hpp>
#include <seamless/gateway/social.hpp>
#include <packets.hpp>
namespace seamless::gateway {
struct FriendPair {
    std::string user,other,state,requester;
    std::int64_t revision{};
};
struct FriendSnapshot {
    std::int64_t revision{};
    std::array<std::vector<FriendPair>,3> buckets;
};
struct FriendReply {
    std::string outcome,operation,message;
    bool recorded{};
    std::optional<FriendPair> pair;
    std::shared_ptr<const FriendSnapshot> snapshot;
};
struct FriendOperation {
    std::shared_ptr<GatewaySession> session;
    PeerKey peer;
    RemoteFriendConsumer consumer;
    std::int64_t attempt{},ownership{};
    std::optional<netpacket::packets::FriendRequestPacket> command;
};
struct FriendResult {
    FriendOperation request;
    FriendReply reply;
    std::shared_ptr<const FriendSnapshot> post_snapshot;
};
struct FriendRuntime {
    SocialHttpClient http;
    std::map<GatewaySession*,FriendOperation> pending;
    std::shared_ptr<CompletionQueue<FriendResult>> completed=std::make_shared<CompletionQueue<FriendResult>>();
    explicit FriendRuntime(Ports &p):http(p,"friend-progress-http") {}
};
FriendRuntime *friend_runtime(Ports &);
} // namespace seamless::gateway
