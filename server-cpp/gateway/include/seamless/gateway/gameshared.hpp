#pragma once
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <utility>
namespace seamless::gateway {
class Ports;
struct GatewaySession;
struct PeerKey;
// GatewayServer.cs:9134-9139: transport calls binding_permit after a matching binding ack.
// Recovery starts that handshake at 5619-5621 by setting both ready flags and sending the binding.
void try_send_initial_adventure_permit(Ports &, GatewaySession &);
// Compatibility wrapper for session termination. Use the individual operations below
// at their original positions when interleaving cleanup with social and recovery.
void forget_gameshared_session(Ports &, const GatewaySession &);
// Session (GatewayServer.cs:6357) and gameshared (GatewayAdventureOperations.cs:560,578):
// revoke only the current permit and all of this session's replay aliases.
void revoke_adventure_permit_session(Ports &, const std::string &session_id);
// Session (GatewayServer.cs:6358) and transfer (GatewayTransferOrchestrationHostBinding.cs:469):
// GatewayAdventureRemoteOperations.cs:35-39 removes the staged interaction and pending command.
void forget_remote_adventure_operations(Ports &, const GatewaySession &);
// Recovery (GatewayServer.cs:5870,6456) and session (6362): remove pending execution and drain marker.
void remove_skill_execution_session(Ports &, const std::string &session_id);
// Zone disconnect (GatewayServer.cs:9599 / GatewayAdventureOperations.cs:789-797):
// gameshared's peer-event callback drops its entity index; transport drops the remote gameplay bindings.
void forget_gameshared_zone_entity_bindings(Ports &, PeerKey);
// Transfer drain completion/abort drops only the drain marker via end_skill_drain
// (gameshared_handoff.hpp, GatewayTransferSkillHandoffCoordinator.cs:70,80).
void register_gameshared(Ports &);
struct PresenceVitals {
    std::int32_t current_health{}, max_health{}, current_mana{}, max_mana{}, character_class{};
};
// GatewayServer.cs:2522,6968. Main tick: apply derived maximums before reading vitals.
PresenceVitals resolve_vitals(Ports &, std::string_view user);
// GatewayServer.cs:3637,3647. After loader initialization, return the item version
// and bundle fingerprint. A failed file load installs that catalog's Empty value
// (lines 844-895), which participates in the normal admission fingerprint.
// nullopt means the catalog provider itself has not been initialized.
std::optional<std::pair<std::int32_t, std::string>> current_progress_catalog(Ports &);
} // namespace seamless::gateway

namespace seamless::gameshared {
struct ItemCatalog;
struct QuestCatalog;
struct SkillCatalog;
struct NormalProgressCommand;
}
namespace seamless::gateway {
// GatewayServer.cs:4475-4556. Main-loop borrow for one projection.
struct ProgressCatalogView {
    const gameshared::ItemCatalog &items;
    const gameshared::QuestCatalog &quests;
    const gameshared::SkillCatalog &skills;
};
ProgressCatalogView progress_catalogs(Ports &);
struct NormalCommandReply;
// GatewayServer.cs:4348. After state batch and terminal, before retiring an exhausted session.
void complete_remote_adventure_operation(Ports &, GatewaySession &, const gameshared::NormalProgressCommand &,
                                         const NormalCommandReply &);
}
