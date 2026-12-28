#include <seamless/gateway/ports.hpp>
#include <packets.hpp>
namespace seamless::gateway {
void register_social_guild_v1(Ports &p) {
    using namespace netpacket::packets;
    // GatewayServer.cs:1977-2107. Remote artifact rejects each v1 guild operation.
    auto reject = [&p](PacketSource source, const auto &) {
        if (p.state.sessions.find_by_client(source.peer))
            p.send_control(source.peer, SessionRejectedPacket{"RemoteGuildUnavailable"});
    };
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        p.subscribe<GuildCreateRequestPacket>(side, 1, reject);
        p.subscribe<GuildInviteRequestPacket>(side, 1, reject);
        p.subscribe<GuildInviteResponsePacket>(side, 1, reject);
        p.subscribe<GuildLeaveRequestPacket>(side, 1, reject);
        p.subscribe<GuildKickRequestPacket>(side, 1, reject);
        p.subscribe<GuildCandidateRequestPacket>(side, 1, reject);
    }
}
} // namespace seamless::gateway
