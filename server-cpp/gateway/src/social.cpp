#include <seamless/gateway/social.hpp>

namespace seamless::gateway {
void register_social_chat(Ports &);
void register_guild_commands(Ports &);
void register_social_guild_events(Ports &);
void register_social_friend(Ports &);
void register_social_party(Ports &);
void register_social_guild_v1(Ports &);
void register_social(Ports &ports) {
    register_social_chat(ports);
    register_social_party(ports);
    register_social_guild_v1(ports);
    register_social_friend(ports);
    register_social_guild_events(ports);
    register_guild_commands(ports);
}
// GatewayServer.cs:1269-1273 returns through the Remote drain before legacy
// guild invite revision and persistence bookkeeping can acquire an entry.
void remove_guild_progress_session(Ports &, std::string_view) {}
void remove_last_guild_invite_revision(Ports &, std::string_view) {}
} // namespace seamless::gateway
