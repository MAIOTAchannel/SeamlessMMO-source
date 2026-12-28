#pragma once
#include <seamless/common/auth_token.hpp>
#include <seamless/gameshared/zone_transfer.hpp>

namespace seamless::gateway {
class Ports;
// GatewayTransferSkillHandoffCoordinator.cs:51,59. Freeze only after complete is true.
bool begin_skill_drain(Ports &, const std::string &session, common::AuthTime now, bool &complete);
std::vector<gameshared::ZoneTransferSkillCooldown> export_skill_cooldowns(
    Ports &, const std::string &user, common::AuthTime now);
// GatewayTransferSkillHandoffCoordinator.cs:70,80. Exact transfer abort or completion.
void end_skill_drain(Ports &, const std::string &session);
}
