#pragma once
#include <atomic>
#include <compare>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <stdexcept>
#include <string>
#include "seamless/lnl/net_manager.hpp"
namespace seamless::lnl::port {
// C++ ownership adapter. The counter survives the manager whenever a lease survives it.
class RetentionBudget {
    struct Counter {
        std::atomic<std::size_t> used{0};
        const std::size_t limit;
        explicit Counter(std::size_t maximum) : limit(maximum) {}
    };
public:
    class Lease {
        friend class RetentionBudget;
        std::shared_ptr<Counter> counter_;
        std::size_t size_;
        Lease(std::shared_ptr<Counter> counter,std::size_t size)
            : counter_(std::move(counter)),size_(size) {}
    public:
        Lease(const Lease&)=delete;
        Lease& operator=(const Lease&)=delete;
        Lease(Lease&&)=default;
        ~Lease() { if(counter_) counter_->used.fetch_sub(size_); }
    };
    explicit RetentionBudget(std::size_t limit):counter_(std::make_shared<Counter>(limit)) {}
    std::optional<Lease> reserve(std::size_t size) {
        auto used=counter_->used.load();
        do {
            if(size>counter_->limit-used) return {};
        } while(!counter_->used.compare_exchange_weak(used,used+size));
        return Lease(counter_,size);
    }
    std::size_t used() const {return counter_->used.load();}
private:
    std::shared_ptr<Counter> counter_;
};

// C# LiteNetPeer.cs:164,169,186. The record preserves properties while an app holds the handle.
// Only the manager updates this record, under its peer-map lock, before publishing an event.
struct PeerRecord {
    RetentionBudget::Lease slot;
    const std::uint32_t id;
    const std::uint64_t generation;
    std::optional<ConnectionState> state;
    std::optional<int> mtu,rtt;
    std::optional<std::pair<std::string,std::uint16_t>> endpoint;
};
class PeerHandle {
    friend class PeerRecords;
    std::shared_ptr<PeerRecord> record_;
    explicit PeerHandle(std::shared_ptr<PeerRecord> record):record_(std::move(record)) {}
public:
    PeerHandle()=default;
    std::uint32_t id() const {
        if(!record_) throw std::logic_error("Invalid peer has no Id");
        return record_->id;
    }
    auto operator<=>(const PeerHandle&) const = default;
    std::size_t hash() const {return std::hash<std::shared_ptr<PeerRecord>>{}(record_);}
};
class PeerRecords {
    RetentionBudget budget_;
    std::atomic<std::uint64_t> generation_{};
public:
    explicit PeerRecords(std::size_t limit=32768):budget_(limit) {}
    std::optional<PeerHandle> create(std::uint32_t id) {
        auto slot=budget_.reserve(1);
        if(!slot) return {};
        auto record=std::make_shared<PeerRecord>(PeerRecord{std::move(*slot),id,++generation_,{},{},{},{}});
        return PeerHandle(std::move(record));
    }
};
// The lease and body belong to the same control block, including after a throwing callback.
// Move the vector only after admission and charge capacity, including any unused allocation.
class OwnedBodies {
    struct Delivery {
        RetentionBudget::Lease bytes,slot;
        Event event;
    };
    RetentionBudget bytes_,slots_;
public:
    explicit OwnedBodies(std::size_t bytes=16u*1024*1024,std::size_t slots=8192)
        :bytes_(bytes),slots_(slots) {}
    std::shared_ptr<const Event> acquire(Event&& event) {
        auto slot=slots_.reserve(1);
        if(!slot) return {};
        auto bytes=bytes_.reserve(event.data.capacity());
        if(!bytes) return {};
        auto delivery=std::make_shared<Delivery>(Delivery{std::move(*bytes),std::move(*slot),std::move(event)});
        auto* body=&delivery->event;
        return {std::move(delivery),body};
    }
    std::size_t bytes() const {return bytes_.used();}
};
}
