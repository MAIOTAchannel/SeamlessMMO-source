#pragma once
#include <seamless/gateway/recovery_lifecycle_operation.hpp>
#include <seamless/gameshared/lifecycle_authority.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>
namespace seamless::gateway {
struct LifecyclePrepared {
    std::shared_ptr<const ZoneConnection> zone;
    gameshared::ZoneLifecycleAuthorityRecord authority;
    std::string current_bytes, previous_bytes;
    std::int64_t expires{}, owner_fence{};
};
std::optional<LifecyclePrepared> verify_recovery_hello(Ports &,PeerKey,const netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet &);
// Captured only after Progress verifies the exact immutable completion row.
struct CompletedInitialClose {
    std::string original_authority_sha256;
    std::shared_ptr<const ZoneConnection> registration;
    std::int64_t recovery_zone_generation{};
    static std::optional<CompletedInitialClose> from_verified(const LifecyclePrepared &, std::string original_sha256);
    bool matches(std::string_view original_sha256, const ZoneConnection &) const;
};
bool has_completed_initial_close(Ports &, const ActiveAdmissionSnapshot &, const ZoneConnection &);
bool lifecycle_owner_current(Ports &,const LifecyclePrepared &);
using LifecycleProgressSubmit=std::function<std::future<LifecycleHttpReply>(LifecycleRoute,const boost::json::object &)>;
void register_lifecycle_recovery(Ports &,LifecycleProgressSubmit = {},LifecycleOperation::Validate = {});
}
