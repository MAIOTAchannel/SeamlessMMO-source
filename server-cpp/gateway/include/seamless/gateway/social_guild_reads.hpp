#pragma once
#include <set>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/social_http.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/social_candidates.hpp>
namespace seamless::gateway {
struct GuildReadRequestState {
    std::shared_ptr<GatewaySession> session;
    PeerKey peer;
    RemoteGuildConsumer consumer;
    std::int64_t attempt{}, ownership{}, read_generation{};
    std::shared_ptr<const RemoteGuildPostCommand> post{};
    std::string target{};
};
struct GuildReadResult {
    GuildReadRequestState request;
    NormalHttpResult response;
};
struct GuildReads {
    SocialHttpClient http;
    std::shared_ptr<CompletionQueue<GuildReadResult>> completed=std::make_shared<CompletionQueue<GuildReadResult>>();
    std::set<GatewaySession*> pending;
    std::set<std::pair<std::string,std::string>> seen;
    std::deque<std::pair<std::string,std::string>> seen_order;
    GuildCandidatePresenceCache candidates;
    explicit GuildReads(Ports &p) : http(p,"guild-progress-http") {
    }
};
GuildReads *guild_reads(Ports &);
} // namespace seamless::gateway
