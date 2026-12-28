#pragma once
#include <seamless/gateway/social_guild_reads.hpp>
#include <seamless/gateway/social_guild_wire.hpp>
#include <packets.hpp>
namespace seamless::gateway {
struct RemoteGuildPostCommand {
    netpacket::packets::GuildTerminal2Packet terminal;
    std::optional<GuildInviteAcceptanceClaim> claim;
};
struct GuildCommand {
    std::string operation,id,name,guild,from,target;
    std::int64_t revision{};
};
struct GuildMutation {
    GuildReadRequestState fence;
    GuildCommand command;
    std::optional<GuildInviteAcceptanceClaim> claim;
    bool replay{};
};
struct GuildMutationResult {
    GuildMutation mutation;
    NormalHttpResult response;
};
struct GuildMutations {
    struct Unknown { std::string auth,payload; };
    std::map<std::string,Unknown> unknown;
    std::set<GatewaySession*> reserved;
    std::set<std::string> active;
    std::deque<std::pair<GuildMutation,JoinDeadline>> waiting;
    std::shared_ptr<CompletionQueue<GuildMutationResult>> completed=std::make_shared<CompletionQueue<GuildMutationResult>>();
};
GuildMutations &guild_mutations(Ports &);
void drain_guild_mutations(Ports &);
bool begin_post_guild_read(Ports &,GatewaySession &,std::shared_ptr<const RemoteGuildPostCommand>);
} // namespace seamless::gateway
