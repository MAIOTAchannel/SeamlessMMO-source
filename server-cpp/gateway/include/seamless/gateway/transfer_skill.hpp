#pragma once
#include "gameshared_handoff.hpp"
#include <map>
namespace seamless::gateway {
class TransferSkillCoordinator {
    using Tuple = gameshared::ZoneTransferAdmissionTuple;
    using Handoff = gameshared::ZoneTransferHandoff;
    struct Drain {
        Handoff reserved;
        std::optional<Handoff> frozen;
    };
    Ports &ports_;
    gameshared::TransferSkillCatalogSnapshot catalog_;
    std::string key_;
    std::size_t capacity_;
    std::map<std::string, Drain, std::less<>> drains_;

  public:
    TransferSkillCoordinator(Ports &, gameshared::TransferSkillCatalogSnapshot, std::string key, int capacity);
    bool reserve(const Tuple &, const Tuple &, const std::string &transfer, std::string &handoff,
                 std::string &reason);
    bool freeze(const Tuple &, const Tuple &, const std::string &transfer, common::AuthTime, Handoff &,
                std::string &mac, std::string &reason);
    bool can_complete(const Tuple &, std::string_view transfer) const;
    bool release(const Tuple &, std::string_view transfer, bool require_frozen);
};
} // namespace seamless::gateway
