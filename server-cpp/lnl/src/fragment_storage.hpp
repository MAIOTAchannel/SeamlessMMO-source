#pragma once
#include <cstddef>
#include <limits>
#include <memory_resource>
#include <mutex>
#include <new>

namespace seamless::lnl::port {
// Counts the bytes requested by the general-fragment containers, including their tree nodes.
// Readers may extend a peer's lifetime beyond removal, so this resource is shared with each peer.
class FragmentStorage final : public std::pmr::memory_resource {
public:
    struct LimitReached : std::bad_alloc {};
    explicit FragmentStorage(std::size_t cap=0,std::pmr::memory_resource* upstream=std::pmr::new_delete_resource()) : upstream_(upstream),limit_(cap ? cap : std::numeric_limits<std::size_t>::max()) {}
    std::size_t used() const { std::lock_guard guard(lock_);return used_; }
private:
    void* do_allocate(std::size_t bytes,std::size_t alignment) override {
        std::lock_guard guard(lock_);
        if(bytes>limit_-used_) throw LimitReached{};
        auto ptr=upstream_->allocate(bytes,alignment);
        used_+=bytes;
        return ptr;
    }
    void do_deallocate(void* ptr,std::size_t bytes,std::size_t alignment) override {
        std::lock_guard guard(lock_);
        upstream_->deallocate(ptr,bytes,alignment);
        used_-=bytes;
    }
    bool do_is_equal(const std::pmr::memory_resource& other) const noexcept override { return this==&other; }
    std::pmr::memory_resource* upstream_;
    const std::size_t limit_;
    mutable std::mutex lock_;
    std::size_t used_{};
};
}
