#pragma once
#include <filesystem>
#include <seamless/gameshared/zone_transfer.hpp>

namespace seamless::zone {
// ZoneTransferSkillCatalogFile.cs:15-30. Cooldowns use ceiling milliseconds.
std::optional<gameshared::TransferSkillCatalogSnapshot>
load_transfer_skill_catalog(const std::filesystem::path &path);
} // namespace seamless::zone
