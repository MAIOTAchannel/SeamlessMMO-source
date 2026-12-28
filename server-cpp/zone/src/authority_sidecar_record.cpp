#include <seamless/zone/authority_sidecar.hpp>

namespace seamless::zone {
namespace {
gameshared::ZoneLifecyclePlacementIdentity placement(const OutboxIdentity &id) {
    return {id.zone, id.generation, id.user, id.epoch, id.placement};
}
} // namespace
std::string encode_authority(const gameshared::ZoneLifecycleAuthorityRecord &r, const OutboxIdentity &id) {
    if (gameshared::lifecycle_placement_identity(r.original_c2) != placement(id))
        throw std::invalid_argument("authority placement mismatch");
    auto encoded = gameshared::ZoneLifecycleAuthorityCodec::encode(r);
    if (!encoded)
        throw std::invalid_argument("invalid lifecycle authority record");
    return *encoded;
}
AuthorityRecord decode_authority(std::string_view bytes, const OutboxIdentity &id) {
    auto record = gameshared::ZoneLifecycleAuthorityCodec::decode(bytes);
    if (!record || gameshared::lifecycle_placement_identity(record->original_c2) != placement(id))
        throw std::invalid_argument("invalid lifecycle authority record");
    return {std::move(*record), std::string(bytes)};
}
bool legal_descendant(const gameshared::ZoneLifecycleAuthorityRecord &previous,
                      const gameshared::ZoneLifecycleAuthorityRecord &next) {
    return gameshared::ZoneLifecycleAuthorityValidator::is_legal_descendant(previous, next);
}
} // namespace seamless::zone
