#pragma once
#include "types.hpp"
#include <bit>
#include <map>
#include <optional>
#include <queue>

namespace seamless::zone {
struct EntityState {
    Vec3 position{};
    Quat rotation{};
    std::uint64_t generation{};
};
class EntityRegistry {
  public:
    void configure_zone(int zone) { zone_ = std::clamp(zone, 0, 255); }
    std::optional<EntityId> allocate() {
        auto local = free_.empty() ? next_++ : free_.front();
        if (!free_.empty())
            free_.pop();
        auto prefix = static_cast<std::uint32_t>(std::max(zone_, 0));
        EntityId id{std::bit_cast<std::int32_t>((prefix << 24) | (local & mask))};
        if (!register_entity(id))
            return {};
        return id;
    }
    bool register_entity(EntityId id) {
        auto [entry, inserted] = entities_.try_emplace(id.value);
        if (inserted)
            entry->second.generation = ++generation_;
        return inserted;
    }
    EntityState *find(EntityId id) {
        auto it = entities_.find(id.value);
        return it == entities_.end() ? nullptr : &it->second;
    }
    bool reassign(EntityId from, EntityId to) {
        if (from == to)
            return entities_.contains(from.value);
        if (entities_.contains(to.value))
            return false;
        auto node = entities_.extract(from.value);
        if (node.empty())
            return false;
        node.key() = to.value;
        entities_.insert(std::move(node));
        return true;
    }
    bool release(EntityId id, bool recycle = true) {
        if (!entities_.erase(id.value))
            return false;
        // NetworkEntityManager.RemoveEntity uses a signed arithmetic shift.
        if (recycle && zone_ >= 0 && (id.value >> 24) == zone_)
            free_.push(static_cast<std::uint32_t>(id.value) & mask);
        return true;
    }

  private:
    static constexpr std::uint32_t mask = 0xffffff;
    int zone_{-1};
    std::uint32_t next_{};
    std::uint64_t generation_{};
    std::queue<std::uint32_t> free_;
    std::map<std::int32_t, EntityState> entities_;
};
} // namespace seamless::zone
