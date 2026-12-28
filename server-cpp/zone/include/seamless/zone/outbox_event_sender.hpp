#pragma once
#include <algorithm>
#include <packets.hpp>
#include <seamless/zone/outbox_lifecycle_registry.hpp>
#include <seamless/zone/placement_outbox_runtime.hpp>

namespace seamless::zone {
// ZoneOutboxEventSender.cs:27-275. All calls and completions run on the owner thread.
class OutboxEventSender {
  public:
    using Request = netpacket::packets::ZoneProgressEventRequest2Packet;
    using Terminal = netpacket::packets::ZoneProgressEventTerminal2Packet;
    struct Transport {
        std::function<bool(const OutboxConnection &)> capacity;
        std::function<bool(const OutboxConnection &, const Request &)> send;
    };
    struct Validation {
        std::function<bool(const Request &)> valid;
        std::function<bool(const Terminal &)> acknowledgable;
    };
    static Validation packet_validation();
    OutboxEventSender(PlacementOutboxRuntime &, OutboxLifecycleRegistry &, Transport, Validation,
                      std::size_t maximum_peers, std::function<std::int64_t()> unix_ms,
                      std::function<std::string()> new_attempt);
    bool attach(OutboxConnection);
    void disconnect(const OutboxConnection &);
    void pump();
    bool receive(const OutboxConnection &, const Terminal &);
    void submitted(std::string_view placement);
    bool retire(const PlacementTuple &);
    // ZoneOutboxEventSender.cs:97-98. Read on the host thread.
    bool is_attached_peer(const OutboxConnection &peer) const {
        return peer && std::find(peers_.begin(), peers_.end(), peer) != peers_.end();
    }
    std::size_t inflight_count() const { return flights_.count(); }
    void stop();

  private:
    enum class State { idle, reading, awaiting, refreshing, acknowledging, faulted };
    struct Flight {
        ActiveLifecycle lifecycle;
        State state{State::idle};
        JournalEntry entry{};
        LeaseProof proof{};
        std::string attempt, digest;
        OutboxConnection peer;
        std::optional<Terminal> terminal;
        std::int64_t next{};
        unsigned retries{};
    };
    using Handle = std::shared_ptr<Flight>;
    // False when the worker or the channel cannot take more, which ends this frame's batch.
    bool read(const Handle &);
    bool refresh(const Handle &);
    bool send(const Handle &);
    bool acknowledge(const Handle &);
    bool valid(const Flight &, const LeaseProof &) const;
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    Transport transport_;
    Validation validation_;
    std::size_t maximum_, cursor_{}, peer_cursor_{};
    std::function<std::int64_t()> now_;
    std::function<std::string()> uuid_;
    std::vector<OutboxConnection> peers_;
    common::DotnetDictionary<std::string, Handle, common::DotnetRuntime::unity_mono> flights_;
    std::optional<std::uint64_t> reconciled_revision_;
    std::vector<Handle> flight_order_;
    std::shared_ptr<int> lifetime_ = std::make_shared<int>();
};
} // namespace seamless::zone
