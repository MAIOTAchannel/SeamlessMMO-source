#include <seamless/gateway/transfer_skill.hpp>
#include <seamless/common/crypto.hpp>
#include <stdexcept>

namespace seamless::gateway {
TransferSkillCoordinator::TransferSkillCoordinator(Ports &ports,
                                                   gameshared::TransferSkillCatalogSnapshot catalog,
                                                   std::string key, int capacity)
    : ports_(ports), catalog_(std::move(catalog)), key_(std::move(key)), capacity_(capacity) {
    if (capacity <= 0 || key_.size() != 32)
        throw std::invalid_argument("Invalid skill handoff limits");
}

bool TransferSkillCoordinator::reserve(const Tuple &source, const Tuple &destination,
                                       const std::string &transfer, std::string &handoff, std::string &reason) {
    handoff.clear();
    Handoff candidate{{"00000000-0000-0000-0000-000000000001", transfer, source, destination}, {}};
    if (!gameshared::valid_admission_tuple(source) || !gameshared::valid_admission_tuple(destination) ||
        !common::is_guid_d(transfer) || transfer == "00000000-0000-0000-0000-000000000000") {
        reason = "InvalidTuple";
        return false;
    }
    reason = gameshared::validate_handoff(candidate);
    if (!reason.empty())
        return false;
    auto it = drains_.find(source.session_id);
    if (it != drains_.end()) {
        const auto &existing = it->second.reserved;
        if (existing.source != source || existing.destination != destination ||
            existing.transfer_id != transfer) {
            reason = "ConflictingDrain";
            return false;
        }
        handoff = existing.handoff_id;
        return true;
    }
    if (drains_.size() >= capacity_) {
        reason = "HandoffCapacity";
        return false;
    }
    handoff = common::make_guid().value();
    candidate.handoff_id = handoff;
    drains_.emplace(source.session_id, Drain{std::move(candidate), std::nullopt});
    return true;
}

bool TransferSkillCoordinator::freeze(const Tuple &source, const Tuple &destination,
                                      const std::string &transfer, common::AuthTime now, Handoff &payload,
                                      std::string &mac, std::string &reason) {
    payload = {};
    mac.clear();
    std::string handoff;
    if (!reserve(source, destination, transfer, handoff, reason))
        return false;
    bool complete = false;
    if (!begin_skill_drain(ports_, source.session_id, now, complete)) {
        reason = "DrainRejected";
        return false;
    }
    if (!complete) {
        reason = "Draining";
        return false;
    }
    auto &drain = drains_.at(source.session_id);
    if (!drain.frozen) {
        auto candidate = drain.reserved;
        candidate.cooldowns = export_skill_cooldowns(ports_, source.user_id, now);
        reason = gameshared::validate_handoff(candidate, &catalog_);
        if (!reason.empty())
            return false;
        auto encoded = gameshared::encode_handoff_base64(candidate);
        if (!encoded || encoded->size() > gameshared::maximum_handoff_encoded_length) {
            reason = "PayloadTooLarge";
            return false;
        }
        drain.frozen = std::move(candidate);
    }
    payload = *drain.frozen;
    mac = gameshared::sign_handoff(payload, key_).value();
    return true;
}

bool TransferSkillCoordinator::can_complete(const Tuple &source, std::string_view transfer) const {
    auto it = drains_.find(source.session_id);
    return it != drains_.end() && it->second.reserved.transfer_id == transfer &&
           it->second.reserved.source == source && it->second.frozen.has_value();
}

bool TransferSkillCoordinator::release(const Tuple &source, std::string_view transfer, bool require_frozen) {
    auto it = drains_.find(source.session_id);
    if (it == drains_.end() || it->second.reserved.transfer_id != transfer ||
        it->second.reserved.source != source || (require_frozen && !it->second.frozen))
        return false;
    drains_.erase(it);
    end_skill_drain(ports_, source.session_id);
    return true;
}
} // namespace seamless::gateway
