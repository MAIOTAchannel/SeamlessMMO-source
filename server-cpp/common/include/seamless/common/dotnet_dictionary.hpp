#pragma once

#include <cstddef>
#include <cstdint>
#include <functional>
#include <iterator>
#include <limits>
#include <optional>
#include <ranges>
#include <stdexcept>
#include <unordered_map>
#include <utility>
#include <variant>
#include <vector>

namespace seamless::common {
// Gateway uses net10. Zone selects unity_mono (Unity 6000.3.21f1 bundled Mono).
enum class DotnetRuntime { net10, unity_mono };

namespace detail {
// The hash index is only for lookup. Enumeration walks the managed entry array;
// removed slots form a LIFO chain. Hash collisions and rehash never move entries.
// Supply Hash and Equal together for a non-default C# key comparer.
template <class K, class V, DotnetRuntime Runtime, bool IsSet, class Hash, class Equal> class DotnetSlots {
    using Entry = std::pair<K, V>;
    static constexpr auto none = std::numeric_limits<std::size_t>::max();
    struct Slot {
        std::optional<Entry> entry;
        std::size_t next_free = none;
    };
    std::vector<Slot> slots_;
    std::unordered_map<K, std::size_t, Hash, Equal> index_;
    std::size_t free_ = none;
    std::uint64_t version_{};

    void exchange(DotnetSlots &other) {
        slots_.swap(other.slots_);
        index_.swap(other.index_);
        std::swap(free_, other.free_);
        ++version_;
        ++other.version_;
    }

  public:
    DotnetSlots() = default;
    DotnetSlots(const DotnetSlots &) = default;
    DotnetSlots(DotnetSlots &&other) { exchange(other); }
    DotnetSlots &operator=(DotnetSlots other) {
        exchange(other);
        return *this;
    }

    // Snapshot the current pair as .NET's Enumerator.Current does. MoveNext
    // reads the next live slot, so net10 can remove upcoming entries or clear.
    class Iterator {
        const DotnetSlots *owner_{};
        std::size_t pos_{};
        std::uint64_t version_{};
        std::optional<Entry> current_;
        void check() const {
            if (owner_ && owner_->version_ != version_)
                throw std::logic_error("collection changed during enumeration");
        }
        void next_live() {
            current_.reset();
            while (pos_ < owner_->slots_.size()) {
                const auto &e = owner_->slots_[pos_++].entry;
                if (e) {
                    current_.emplace(*e);
                    break;
                }
            }
        }

      public:
        using value_type = Entry;
        using difference_type = std::ptrdiff_t;
        using iterator_concept = std::input_iterator_tag;
        using iterator_category = std::input_iterator_tag;
        Iterator() = default;
        explicit Iterator(const DotnetSlots &owner) : owner_(&owner), version_(owner.version_) {
            next_live();
        }
        const Entry &operator*() const {
            check();
            return current_.value();
        }
        const Entry *operator->() const { return &**this; }
        Iterator &operator++() {
            check();
            next_live();
            return *this;
        }
        void operator++(int) { ++*this; }
        bool operator==(std::default_sentinel_t) const {
            check();
            return !current_;
        }
    };
    Iterator begin() const { return Iterator(*this); }
    std::default_sentinel_t end() const { return {}; }
    auto keys() const & { return std::ranges::ref_view(*this) | std::views::keys; }
    auto values() const & { return std::ranges::ref_view(*this) | std::views::values; }
    std::size_t count() const { return index_.size(); }
    bool contains(const K &k) const { return index_.contains(k); }
    const Entry *find(const K &k) const {
        auto it = index_.find(k);
        return it == index_.end() ? nullptr : &*slots_[it->second].entry;
    }
    bool insert(const K &k, V value, bool overwrite) {
        const bool append = free_ == none;
        const auto slot = append ? slots_.size() : free_;
        auto [it, inserted] = index_.try_emplace(k, slot);
        if (!inserted) {
            if (overwrite) {
                slots_[it->second].entry->second = std::move(value);
                if constexpr (Runtime == DotnetRuntime::unity_mono)
                    ++version_;
            }
            return false;
        }
        try {
            if (append)
                slots_.push_back(Slot{Entry{k, std::move(value)}, none});
            else {
                slots_[slot].entry.emplace(k, std::move(value));
                free_ = slots_[slot].next_free;
            }
        } catch (...) {
            index_.erase(it);
            throw;
        }
        ++version_;
        return true;
    }
    bool remove(const K &k) {
        auto it = index_.find(k);
        if (it == index_.end())
            return false;
        auto slot = it->second;
        index_.erase(it);
        slots_[slot].entry.reset();
        slots_[slot].next_free = free_;
        free_ = slot;
        if constexpr (Runtime == DotnetRuntime::unity_mono) {
            ++version_;
            // Unity's HashSet resets lastIndex when removal empties the set.
            if constexpr (IsSet)
                if (index_.empty()) {
                    slots_.clear();
                    free_ = none;
                }
        }
        return true;
    }
    void clear() {
        slots_.clear();
        index_.clear();
        free_ = none;
        if constexpr (Runtime == DotnetRuntime::unity_mono)
            ++version_;
    }
};
} // namespace detail

// C# Dictionary operations: Add -> add (duplicate throws); TryAdd -> try_add;
// dict[key] = value -> operator[] or insert_or_assign; read via at; ContainsKey,
// TryGetValue, Remove, Clear, Count -> their snake_case methods. Range-for yields
// pairs; keys() and values() are live views of the same container. Consume at()
// references before the next mutation. Enumerators keep a copy of Current.
// Both modes reject insertion during iteration. On net10, removing, clearing
// and overwriting an existing value allow iteration to continue. Unity Mono
// also invalidates on those changes. Invalid iterator use throws logic_error.
template <class K, class V, DotnetRuntime Runtime = DotnetRuntime::net10, class Hash = std::hash<K>,
          class Equal = std::equal_to<K>>
class DotnetDictionary {
    detail::DotnetSlots<K, V, Runtime, false, Hash, Equal> table_;

  public:
    // Add throws on duplicates. TryAdd returns false. Index assignment inserts
    // or overwrites; index reading throws on absence. No implicit default insert.
    void add(const K &k, V value) {
        if (!try_add(k, std::move(value)))
            throw std::invalid_argument("duplicate key");
    }
    bool try_add(const K &k, V value) { return table_.insert(k, std::move(value), false); }
    void insert_or_assign(const K &k, V value) { table_.insert(k, std::move(value), true); }
    const V &at(const K &k) const {
        if (auto p = table_.find(k))
            return p->second;
        throw std::out_of_range("key not found");
    }
    class Indexer {
        DotnetDictionary &owner_;
        K key_;

      public:
        Indexer(DotnetDictionary &owner, const K &key) : owner_(owner), key_(key) {}
        Indexer &operator=(V v) {
            owner_.insert_or_assign(key_, std::move(v));
            return *this;
        }
        Indexer &operator=(const Indexer &rhs) { return *this = rhs.owner_.at(rhs.key_); }
        operator V() const { return owner_.at(key_); }
    };
    Indexer operator[](const K &k) { return Indexer(*this, k); }
    const V &operator[](const K &k) const { return at(k); }
    bool contains_key(const K &k) const { return table_.contains(k); }
    bool try_get_value(const K &k, V &out) const {
        if (auto p = table_.find(k)) {
            out = p->second;
            return true;
        }
        out = V{};
        return false;
    }
    bool remove(const K &k) { return table_.remove(k); }
    void clear() { table_.clear(); }
    std::size_t count() const { return table_.count(); }
    auto begin() const { return table_.begin(); }
    auto end() const { return table_.end(); }
    auto keys() const & { return table_.keys(); }
    auto values() const & { return table_.values(); }
};

// HashSet.Add returns whether it inserted. try_get_value returns the stored
// representative of an equivalent key. Iterate directly to enumerate elements.
template <class T, DotnetRuntime Runtime = DotnetRuntime::net10, class Hash = std::hash<T>,
          class Equal = std::equal_to<T>>
class DotnetHashSet {
    detail::DotnetSlots<T, std::monostate, Runtime, true, Hash, Equal> table_;

  public:
    bool add(const T &value) { return table_.insert(value, {}, false); }
    bool contains(const T &value) const { return table_.contains(value); }
    bool try_get_value(const T &equal_value, T &stored) const {
        if (auto p = table_.find(equal_value)) {
            stored = p->first;
            return true;
        }
        stored = T{};
        return false;
    }
    bool remove(const T &value) { return table_.remove(value); }
    void clear() { table_.clear(); }
    std::size_t count() const { return table_.count(); }
    auto begin() const { return table_.keys().begin(); }
    auto end() const { return table_.keys().end(); }
};
} // namespace seamless::common
