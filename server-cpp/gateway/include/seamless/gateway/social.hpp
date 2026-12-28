#pragma once
#include <string>
#include <string_view>
namespace seamless::gateway {
class Ports;
void register_social(Ports &);
// Main tick, after session unregistration, before notifying linked zones (GatewayServer.cs:6354-6362).
void remove_guild_progress_session(Ports &, std::string_view session);
void remove_last_guild_invite_revision(Ports &, std::string_view session);
void remove_party_reconcile_session(Ports &, std::string_view session);
// Main tick, after unlink_all. Broadcast each changed group before handling the next (6371-6375).
bool handle_party_disconnect(Ports &, std::string_view user, std::string &party);
void broadcast_party_state(Ports &, std::string_view party);
bool handle_guild_disconnect(Ports &, std::string_view user, std::string &guild);
void broadcast_guild_state(Ports &, std::string_view guild);
void forget_chat(Ports &, std::string_view user);
// GatewayServer.cs:6998-7019. Main tick after a successful presence refresh.
void publish_party_presence_changed(Ports &, std::string_view user);
} // namespace seamless::gateway

#include "progress_snapshot.hpp"
namespace seamless::gateway {
// GatewayServer.cs:4759-4765, immutable social consumer identities from the registered consumer.
struct RemoteGuildConsumer : RemoteProgressConsumer {};
struct RemoteFriendConsumer : RemoteProgressConsumer {};
}

namespace seamless::gateway {
// GatewayServer.cs:3711-3712. Called on the main thread after normal command completions.
void drain_remote_guild_completions(Ports &);
void drain_remote_friend_completions(Ports &);
}

namespace seamless::gateway {
struct GatewaySession;
// GatewayServer.cs:5614-5615. After Ready2, join notification and poll deadline,
// before either ready flag: begin the own-guild read, then send guild candidates.
void begin_admitted_guild_reads(Ports &, GatewaySession &);
}
