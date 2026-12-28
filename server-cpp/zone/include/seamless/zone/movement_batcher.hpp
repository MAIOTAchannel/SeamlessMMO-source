#pragma once
#include "send_queue.hpp"
#include <algorithm>
#include <functional>
#include <string>
#include <unordered_map>
#include <vector>

namespace seamless::zone {
// Joins one frame's movement packets for a viewer into as few snapshot payloads as fit a datagram.
// The Unity client reads every packet in a ZoneFramePayloadPacket, so joining changes neither the
// packets nor their order. Reused across frames by the game thread; flush before any other packet
// whose order relative to the movement matters.
class MovementBatcher {
    struct Batch {
        std::string session;
        Payload payload;
        std::size_t limit{};
    };
    std::vector<Batch> batches_;
    std::unordered_map<std::string, std::size_t> index_;
    std::size_t used_{};

  public:
    using Send = std::function<void(const std::string &, const Payload &)>;
    // Snapshots are sent as Sequenced, which cannot be fragmented: anything larger than the peer MTU
    // is refused by the transport. Neither hop negotiates the MTU, so both stay at LiteNetLib's initial
    // 1024 bytes, 4 of which are the channel header.
    static constexpr std::size_t datagram = 1024 - 4;
    // Gateway to client, ZoneFramePayloadPacket: type hash, 64 character nonce and payload length.
    static constexpr std::size_t client_limit = datagram - (8 + 2 + 64 + 2);
    // Zone to Gateway, TargetedMovementSnapshotPacket: type hash, session, two sequences and length.
    static constexpr std::size_t payload_limit(std::size_t session_size) {
        const std::size_t envelope = 8 + 2 + session_size + 4 + 4 + 2;
        return envelope >= datagram ? 0 : std::min(client_limit, datagram - envelope);
    }
    // A packet that does not fit even alone is still sent alone, as it would be without batching.
    void append(const std::string &session, const Payload &packet, const Send &send) {
        const auto [it, fresh] = index_.try_emplace(session, used_);
        if (fresh) {
            if (used_ == batches_.size())
                batches_.emplace_back();
            auto &batch = batches_[used_++];
            batch.session = session;
            batch.payload.clear();
            batch.limit = payload_limit(session.size());
        }
        auto &batch = batches_[it->second];
        if (!batch.payload.empty() && batch.payload.size() + packet.size() > batch.limit) {
            send(batch.session, batch.payload);
            batch.payload.clear();
        }
        batch.payload.insert(batch.payload.end(), packet.begin(), packet.end());
    }
    void flush(const Send &send) {
        for (std::size_t i = 0; i < used_; ++i)
            if (!batches_[i].payload.empty())
                send(batches_[i].session, batches_[i].payload);
        used_ = 0;
        index_.clear();
    }
};
} // namespace seamless::zone
