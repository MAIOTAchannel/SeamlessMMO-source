#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/stores_realtime.hpp>

namespace seamless::gateway {
namespace {
StoreTime add_duration(StoreTime now, StoreDuration duration) {
    constexpr StoreTime maximum{StoreDuration{2534023007999999999LL}};
    if (duration > maximum - now || duration < minimum_utc - now)
        throw std::out_of_range("Lease expiry exceeds DateTime range");
    return now + duration;
}
// Dictionary.Values walks entry slots. A removed slot is reused in LIFO order.
template <class T> class Entries {
    std::map<std::string, std::size_t, std::less<>> index_;
    std::vector<std::optional<T>> slots_;
    std::vector<std::size_t> free_;

  public:
    T *get(std::string_view key) {
        auto it = index_.find(key);
        return it == index_.end() ? nullptr : &*slots_[it->second];
    }
    void set(std::string_view key, T value) {
        if (auto *old = get(key)) {
            *old = std::move(value);
            return;
        }
        auto slot = slots_.size();
        if (free_.empty())
            slots_.emplace_back();
        else {
            slot = free_.back();
            free_.pop_back();
        }
        slots_[slot] = std::move(value);
        index_.emplace(key, slot);
    }
    bool erase(std::string_view key) {
        auto it = index_.find(key);
        if (it == index_.end())
            return false;
        slots_[it->second].reset();
        free_.push_back(it->second);
        index_.erase(it);
        return true;
    }
    std::vector<T> values() const {
        std::vector<T> result;
        for (const auto &slot : slots_)
            if (slot)
                result.push_back(*slot);
        return result;
    }
};

class Ownership final : public ISessionOwnershipStore {
    Entries<SessionOwnership> entries_;
    std::int64_t next_{};
    std::recursive_mutex gate_;

  public:
    bool try_acquire(std::string_view s, std::string_view g, int zone, StoreTime now, StoreDuration lease,
                     SessionOwnership &out) override {
        std::lock_guard guard(gate_);
        auto *old = entries_.get(s);
        if (old && old->gateway_id != g && !old->is_lease_expired(now)) {
            out = *old;
            return false;
        }
        out = {std::string(s), std::string(g), zone, add_duration(now, lease), ++next_};
        entries_.set(s, out);
        return true;
    }
    bool try_renew(std::string_view s, std::string_view g, std::int64_t fence, int zone, StoreTime now,
                   StoreDuration lease, SessionOwnership &out) override {
        std::lock_guard guard(gate_);
        auto *old = entries_.get(s);
        out = old ? *old : SessionOwnership{};
        if (!old || old->gateway_id != g || old->fencing_token != fence)
            return false;
        auto expiry = add_duration(now, lease);
        old->zone_id = zone;
        old->lease_expires_utc = expiry;
        out = *old;
        return true;
    }
    bool try_renew_preserving_zone(std::string_view s, std::string_view g, std::int64_t fence, StoreTime now,
                                   StoreDuration lease, SessionOwnership &out) override {
        std::lock_guard guard(gate_);
        auto *old = entries_.get(s);
        out = old ? *old : SessionOwnership{};
        constexpr StoreTime max_date{StoreDuration{2534023007999999999LL}};
        if (!old || old->is_lease_expired(now) || lease < std::chrono::milliseconds{1} || lease > max_date - now)
            return false;
        return try_renew(s, g, fence, old->zone_id, now, lease, out);
    }
    SessionOwnershipLookup lookup(std::string_view s, std::string_view g, StoreTime) override {
        std::lock_guard guard(gate_);
        auto *old = entries_.get(s);
        if (!old)
            return {};
        return {old->gateway_id == g ? SessionOwnershipStatus::owned_by_self : SessionOwnershipStatus::owned_by_other,
                *old};
    }
    bool try_release(std::string_view s, std::string_view g, std::int64_t fence) override {
        std::lock_guard guard(gate_);
        auto *old = entries_.get(s);
        return old && old->gateway_id == g && old->fencing_token == fence && entries_.erase(s);
    }
    std::vector<SessionOwnership> list_owned_by(std::string_view g, StoreTime now) override {
        std::lock_guard guard(gate_);
        auto values = entries_.values();
        std::erase_if(values, [&](const auto &o) { return o.gateway_id != g || o.is_lease_expired(now); });
        return values;
    }
};

class Presence final : public IPlayerPresenceStore {
    std::shared_ptr<ISessionOwnershipStore> owners_;
    Entries<PlayerPresence> entries_;
    std::recursive_mutex gate_;

  public:
    explicit Presence(std::shared_ptr<ISessionOwnershipStore> owners) : owners_(std::move(owners)) {}
    bool try_upsert(const PlayerPresence &value, StoreTime now, StoreDuration ttl) override {
        std::lock_guard guard(gate_);
        auto o = owners_->lookup(value.session_id, value.gateway_id, now);
        if (o.status != SessionOwnershipStatus::owned_by_self || o.ownership.fencing_token != value.fencing_token)
            return false;
        auto *current = entries_.get(value.user_id);
        if (current && current->expires_utc >= now && current->session_id != value.session_id)
            return false;
        auto copy = value;
        copy.expires_utc = add_duration(now, ttl);
        entries_.set(value.user_id, std::move(copy));
        return true;
    }
    bool try_remove(std::string_view u, std::string_view s, std::string_view g, std::int64_t fence) override {
        std::lock_guard guard(gate_);
        auto *p = entries_.get(u);
        return p && p->session_id == s && p->gateway_id == g && p->fencing_token == fence && entries_.erase(u);
    }
    bool try_get(std::string_view u, StoreTime now, PlayerPresence &out) override {
        std::lock_guard guard(gate_);
        auto *p = entries_.get(u);
        if (p && p->expires_utc >= now) {
            out = *p;
            return true;
        }
        entries_.erase(u);
        out = {};
        return false;
    }
    std::vector<PlayerPresence> list_live(StoreTime now) override {
        std::lock_guard guard(gate_);
        for (auto &p : entries_.values())
            if (p.expires_utc < now)
                entries_.erase(p.user_id);
        return entries_.values();
    }
};

class Directory final : public ISessionDirectory {
    Entries<GatewaySession *> entries_;

  public:
    GatewaySession *try_get_session(std::string_view id) override {
        auto p = entries_.get(id);
        return p ? *p : nullptr;
    }
    void register_session(GatewaySession &session) override { entries_.set(session.session_id, &session); }
    bool unregister(std::string_view id) override { return entries_.erase(id); }
    bool try_unregister(std::string_view id, GatewaySession &expected) override {
        return try_get_session(id) == &expected && unregister(id);
    }
    std::vector<GatewaySession *> all_sessions() override { return entries_.values(); }
};
class Guilds final : public IGuildStore {
    Entries<GuildData> guilds_;
    Entries<std::string> users_;
    Entries<std::pair<std::string, GuildInviteData>> invites_;
    std::map<std::string, std::int64_t, std::less<>> source_, runtime_;
    using Reason = GuildWriteRejection;
    static GuildWriteResult reject(Reason r) { return {StoreWriteOutcome::rejected, r, {}, {}}; }
    static GuildWriteResult stale() { return {StoreWriteOutcome::stale, {}, {}, {}}; }
    static GuildWriteResult ok(const GuildData &g) { return {StoreWriteOutcome::committed, {}, g, false}; }
    std::int64_t next(const std::string &id) {
        auto &r = runtime_[id];
        if (r == std::numeric_limits<std::int64_t>::max())
            throw std::overflow_error("Guild revision exhausted");
        return ++r;
    }
    bool replace(std::string_view id, std::optional<GuildData> g, std::int64_t rev, bool newer) {
        if (id.empty() || rev < 0 || (g && g->guild_id != id))
            return false;
        auto it = source_.find(id);
        if (it != source_.end() && (rev < it->second || (newer && rev == it->second)))
            return false;
        if (auto *old = guilds_.get(id))
            for (const auto &member : old->members) {
                auto *indexed = users_.get(member);
                if (indexed && *indexed == id)
                    users_.erase(member);
            }
        source_[std::string(id)] = rev;
        auto r = next(std::string(id));
        if (!g) {
            guilds_.erase(id);
            return true;
        }
        g->revision = r;
        for (const auto &member : g->members)
            users_.set(member, g->guild_id);
        guilds_.set(id, *g);
        return true;
    }
    std::recursive_mutex gate_;

  public:
    bool try_get_guild(std::string_view id, std::optional<GuildData> &out) override {
        std::lock_guard guard(gate_);
        auto *g = guilds_.get(id);
        out = g ? std::optional(*g) : std::nullopt;
        return g != nullptr;
    }
    bool try_get_guild_id_by_user(std::string_view id, std::optional<std::string> &out) override {
        std::lock_guard guard(gate_);
        auto *g = users_.get(id);
        out = g ? std::optional(*g) : std::nullopt;
        return g != nullptr;
    }
    GuildWriteResult try_create_guild(std::string_view id, std::string_view name, std::string_view master) override {
        std::lock_guard guard(gate_);
        if (guilds_.get(id))
            return reject(Reason::guild_id_in_use);
        if (users_.get(master))
            return reject(Reason::user_already_in_guild);
        GuildData g{
            std::string(id), std::string(name), std::string(master), {std::string(master)}, next(std::string(id))};
        guilds_.set(id, g);
        users_.set(master, g.guild_id);
        source_.try_emplace(g.guild_id, 0);
        return ok(g);
    }
    GuildWriteResult try_add_member(std::string_view id, std::int64_t rev, std::string_view user,
                                    int maximum) override {
        std::lock_guard guard(gate_);
        if (users_.get(user))
            return reject(Reason::user_already_in_guild);
        auto *g = guilds_.get(id);
        if (!g)
            return reject(Reason::guild_not_found);
        if (rev != g->revision)
            return stale();
        if (std::ssize(g->members) >= maximum)
            return reject(Reason::guild_full);
        g->revision = next(g->guild_id);
        g->members.emplace_back(user);
        users_.set(user, g->guild_id);
        return ok(*g);
    }
    GuildWriteResult try_remove_member(std::string_view id, std::int64_t rev, std::string_view user) override {
        std::lock_guard guard(gate_);
        auto *g = guilds_.get(id);
        if (!g)
            return reject(Reason::guild_not_found);
        if (rev != g->revision)
            return stale();
        auto member = std::ranges::find(g->members, user);
        if (member == g->members.end())
            return reject(Reason::not_a_member);
        g->members.erase(member);
        users_.erase(user);
        if (g->members.empty()) {
            guilds_.erase(id);
            return {StoreWriteOutcome::committed, {}, {}, true};
        }
        if (g->master_user_id == user)
            g->master_user_id = g->members.front();
        g->revision = next(g->guild_id);
        return ok(*g);
    }
    bool try_get_invite(std::string_view u, GuildInviteData &out) override {
        std::lock_guard guard(gate_);
        auto *i = invites_.get(u);
        out = i ? i->second : GuildInviteData{};
        return i != nullptr;
    }
    void save_invite(std::string_view u, GuildInviteData i) override {
        std::lock_guard guard(gate_);
        invites_.set(u, {std::string(u), std::move(i)});
    }
    bool remove_invite(std::string_view u) override {
        std::lock_guard guard(gate_);
        return invites_.erase(u);
    }
    std::vector<GuildData> get_all_guilds() override {
        std::lock_guard guard(gate_);
        return guilds_.values();
    }
    std::vector<std::pair<std::string, GuildInviteData>> get_all_invites() override {
        std::lock_guard guard(gate_);
        return invites_.values();
    }
    bool replace_guild(std::string_view id, std::optional<GuildData> g, std::int64_t rev) override {
        std::lock_guard guard(gate_);
        return replace(id, std::move(g), rev, true);
    }
    bool restore_guild(std::string_view id, std::optional<GuildData> g, std::int64_t rev) override {
        std::lock_guard guard(gate_);
        return replace(id, std::move(g), rev, false);
    }
    GuildRefreshSnapshot export_guild(std::string_view id) override {
        std::lock_guard guard(gate_);
        GuildRefreshSnapshot snapshot;
        try_get_guild(id, snapshot.guild);
        auto it = source_.find(id);
        if (it != source_.end())
            snapshot.source_revision = it->second;
        return snapshot;
    }
    void replace_all(std::vector<GuildData> guilds) override {
        std::lock_guard guard(gate_);
        guilds_ = {};
        users_ = {};
        invites_ = {};
        source_.clear();
        runtime_.clear();
        for (auto &g : guilds) {
            g.revision = next(g.guild_id);
            guilds_.set(g.guild_id, g);
            source_[g.guild_id] = 0;
            for (const auto &u : g.members)
                users_.set(u, g.guild_id);
        }
    }
};
class Parties final : public IPartyStore {
    Entries<PartyData> parties_;
    Entries<std::string> users_;
    Entries<std::pair<std::string, PartyInviteData>> invites_;
    std::int64_t next_invite_{};
    using Reason = PartyWriteRejection;
    static PartyWriteResult reject(Reason why) { return {StoreWriteOutcome::rejected, why, {}, {}}; }
    static PartyWriteResult stale() { return {StoreWriteOutcome::stale, {}, {}, {}}; }
    static PartyWriteResult ok(const PartyData &p) { return {StoreWriteOutcome::committed, {}, p, false}; }
    static bool member(const PartyData &p, std::string_view user) {
        return std::ranges::find(p.members, user) != p.members.end();
    }
    std::recursive_mutex gate_;

  public:
    std::optional<std::string> disconnect_party_id(std::string_view user) override {
        std::lock_guard guard(gate_);
        invites_.erase(user);
        auto *id=users_.get(user);
        return id ? std::optional(*id) : std::nullopt;
    }
    bool try_get_party(std::string_view id, std::optional<PartyData> &out) override {
        std::lock_guard guard(gate_);
        auto *p = parties_.get(id);
        out = p ? std::optional(*p) : std::nullopt;
        return p != nullptr;
    }
    bool try_get_party_id_by_user(std::string_view id, std::optional<std::string> &out) override {
        std::lock_guard guard(gate_);
        auto *p = users_.get(id);
        out = p ? std::optional(*p) : std::nullopt;
        return p != nullptr;
    }
    PartyWriteResult try_create_party(std::string_view id, std::string_view leader) override {
        std::lock_guard guard(gate_);
        if (parties_.get(id))
            return reject(Reason::party_id_in_use);
        if (users_.get(leader))
            return reject(Reason::user_already_in_party);
        PartyData p{std::string(id), std::string(leader), {std::string(leader)}, 1};
        parties_.set(id, p);
        users_.set(leader, p.party_id);
        return ok(p);
    }
    PartyWriteResult try_add_member(std::string_view id, std::int64_t revision, std::string_view user,
                                    int limit) override {
        std::lock_guard guard(gate_);
        if (users_.get(user))
            return reject(Reason::user_already_in_party);
        auto *p = parties_.get(id);
        if (!p)
            return reject(Reason::party_not_found);
        if (p->revision != revision)
            return stale();
        if (std::ssize(p->members) >= limit)
            return reject(Reason::party_full);
        p->members.emplace_back(user);
        ++p->revision;
        users_.set(user, p->party_id);
        return ok(*p);
    }
    PartyWriteResult try_remove_member(std::string_view id, std::int64_t revision, std::string_view user,
                                       std::optional<std::string> successor, int threshold) override {
        std::lock_guard guard(gate_);
        auto *p = parties_.get(id);
        if (!p)
            return reject(Reason::party_not_found);
        if (p->revision != revision)
            return stale();
        if (!member(*p, user))
            return reject(Reason::not_a_member);
        std::erase(p->members, user);
        users_.erase(user);
        if (std::ssize(p->members) <= threshold)
            return try_disband(id, revision);
        if (p->leader_user_id == user)
            p->leader_user_id = successor && member(*p, *successor) ? *successor : p->members.at(0);
        ++p->revision;
        return ok(*p);
    }
    PartyWriteResult try_set_leader(std::string_view id, std::int64_t revision, std::string_view user) override {
        std::lock_guard guard(gate_);
        auto *p = parties_.get(id);
        if (!p)
            return reject(Reason::party_not_found);
        if (p->revision != revision)
            return stale();
        if (!member(*p, user))
            return reject(Reason::not_a_member);
        p->leader_user_id = user;
        ++p->revision;
        return ok(*p);
    }
    PartyWriteResult try_disband(std::string_view id, std::int64_t revision) override {
        std::lock_guard guard(gate_);
        auto *p = parties_.get(id);
        if (!p)
            return reject(Reason::party_not_found);
        if (p->revision != revision)
            return stale();
        for (const auto &u : p->members)
            users_.erase(u);
        parties_.erase(id);
        return {StoreWriteOutcome::committed, {}, {}, true};
    }
    bool try_get_invite(std::string_view u, PartyInviteData &out) override {
        std::lock_guard guard(gate_);
        auto *p = invites_.get(u);
        out = p ? p->second : PartyInviteData{};
        return p != nullptr;
    }
    bool try_save_invite(std::string_view u, PartyInviteData i, std::int64_t revision, StoreTime now,
                         std::optional<PartyInviteData> &replaced) override {
        std::lock_guard guard(gate_);
        replaced.reset();
        auto *p = parties_.get(i.party_id);
        if (i.expires_utc <= now || !p || p->revision != revision || p->leader_user_id != i.from_user_id ||
            !member(*p, i.from_user_id) || users_.get(u))
            return false;
        if (auto *old = invites_.get(u))
            replaced = old->second;
        if (!i.revision)
            i.revision = ++next_invite_;
        i.party_revision = revision;
        invites_.set(u, {std::string(u), std::move(i)});
        return true;
    }
    bool remove_invite(std::string_view u) override {
        std::lock_guard guard(gate_);
        return invites_.erase(u);
    }
    bool try_consume_invite(std::string_view u, std::string_view id, std::int64_t revision, StoreTime,
                            PartyInviteData &out) override {
        std::lock_guard guard(gate_);
        if (!try_get_invite(u, out) || out.party_id != id || out.revision != revision) {
            out = {};
            return false;
        }
        return remove_invite(u);
    }
    std::vector<std::pair<std::string, PartyInviteData>> get_all_invites() override {
        std::lock_guard guard(gate_);
        return invites_.values();
    }
    bool try_disband_abandoned_party(std::string_view id, std::int64_t revision, StoreTime now) override {
        std::lock_guard guard(gate_);
        auto *p = parties_.get(id);
        if (!p || p->revision != revision || p->members.size() != 1 || p->members.front() != p->leader_user_id)
            return false;
        for (const auto &entry : invites_.values())
            if (entry.second.party_id == id && entry.second.expires_utc >= now)
                return false;
        if (auto *current = users_.get(p->leader_user_id); current && *current == id)
            users_.erase(p->leader_user_id);
        return parties_.erase(id);
    }
};
class GuildInvites final : public IGuildInviteStore {
    struct Entry {
        std::string user;
        GuildInviteRecord invite;
        std::optional<GuildInviteAcceptanceClaim> claim;
    };
    Entries<Entry> entries_;
    std::int64_t next_{};
    static bool matches(const GuildInviteRecord &i, std::string_view g, std::string_view from, std::int64_t rev) {
        return i.guild_id == g && i.from_user_id == from && i.revision == rev;
    }
    std::recursive_mutex gate_;

  public:
    bool locally_has_no_invite(std::string_view user) override {
        std::lock_guard guard(gate_);
        return !entries_.get(user);
    }
    bool try_get(std::string_view u, StoreTime now, GuildInviteRecord &out) override {
        std::lock_guard guard(gate_);
        out = {};
        auto *e = entries_.get(u);
        if (!e || e->claim)
            return false;
        if (e->invite.expires_utc <= now) {
            entries_.erase(u);
            return false;
        }
        out = e->invite;
        return true;
    }
    bool try_issue(std::string_view u, std::string_view g, std::string_view from, StoreTime expiry, StoreTime now,
                   GuildInviteRecord &out, std::optional<GuildInviteRecord> &replaced) override {
        std::lock_guard guard(gate_);
        store_detail::validate_issue(u, g, from);
        out = {};
        replaced.reset();
        if (expiry <= now)
            return false;
        if (auto *e = entries_.get(u)) {
            if (e->claim)
                return false;
            if (e->invite.expires_utc > now)
                replaced = e->invite;
        }
        if (next_ == std::numeric_limits<std::int64_t>::max())
            return false;
        out = {std::string(g), std::string(from), expiry, ++next_};
        entries_.set(u, {std::string(u), out, {}});
        return true;
    }
    bool try_consume(std::string_view u, std::string_view g, std::int64_t rev, StoreTime now,
                     GuildInviteRecord &out) override {
        std::lock_guard guard(gate_);
        if (!try_get(u, now, out))
            return false;
        if (out.guild_id != g || out.revision != rev) {
            out = {};
            return false;
        }
        return entries_.erase(u);
    }
    bool try_remove(std::string_view u, std::int64_t rev) override {
        std::lock_guard guard(gate_);
        auto *e = entries_.get(u);
        return e && !e->claim && e->invite.revision == rev && entries_.erase(u);
    }
    bool try_remove_exact(std::string_view u, std::string_view g, std::string_view from, std::int64_t rev) override {
        std::lock_guard guard(gate_);
        auto *e = entries_.get(u);
        return e && !e->claim && matches(e->invite, g, from, rev) && entries_.erase(u);
    }
    bool try_claim_acceptance(std::string_view u, std::string_view g, std::string_view from, std::int64_t rev,
                              std::string_view auth, std::string_view op, StoreTime now,
                              GuildInviteAcceptanceClaim &out) override {
        std::lock_guard guard(gate_);
        store_detail::validate_claim(u, g, from, rev, auth, op);
        out = {};
        auto *e = entries_.get(u);
        if (!e)
            return false;
        if (!e->claim && e->invite.expires_utc <= now) {
            entries_.erase(u);
            return false;
        }
        if (!matches(e->invite, g, from, rev))
            return false;
        if (e->claim)
            return try_get_pending_acceptance(u, auth, op, out);
        out = {std::string(u), std::string(g), std::string(from), rev, std::string(auth), std::string(op)};
        e->claim = out;
        return true;
    }
    bool try_get_pending_acceptance(std::string_view u, std::string_view auth, std::string_view op,
                                    GuildInviteAcceptanceClaim &out) override {
        std::lock_guard guard(gate_);
        out = {};
        auto *e = entries_.get(u);
        if (!e || !e->claim || e->claim->auth_session_id != auth || e->claim->operation_id != op)
            return false;
        out = *e->claim;
        return true;
    }
    bool try_complete_acceptance(GuildInviteAcceptanceClaim c) override {
        std::lock_guard guard(gate_);
        auto *e = entries_.get(c.user_id);
        return e && e->claim && e->claim->auth_session_id == c.auth_session_id &&
               e->claim->operation_id == c.operation_id &&
               matches(e->invite, c.guild_id, c.from_user_id, c.invite_revision) && entries_.erase(c.user_id);
    }
    std::vector<std::string> sweep_expired(StoreTime now) override {
        std::lock_guard guard(gate_);
        std::vector<std::string> result;
        for (const auto &e : entries_.values())
            if (!e.claim && e.invite.expires_utc <= now) {
                result.push_back(e.user);
                entries_.erase(e.user);
            }
        return result;
    }
};
class ChatLimits final : public IChatRateLimitStore, public IChatRateLimitCleanup {
    std::map<std::string, std::deque<StoreTime>, std::less<>> recent_;

  public:
    bool try_consume(std::string_view user, StoreTime now, StoreDuration window, int max_messages) override {
        auto &queue = recent_[std::string(user)];
        while (!queue.empty() && queue.front() <= now - window)
            queue.pop_front();
        if (std::ssize(queue) >= max_messages)
            return false;
        queue.push_back(now);
        return true;
    }
    void forget(std::string_view user) override { recent_.erase(std::string(user)); }
};
} // namespace

std::shared_ptr<Stores> make_in_memory_stores() {
    auto result = std::make_shared<Stores>();
    result->guild_invite_store = std::make_shared<GuildInvites>();
    result->local_guild_authority = true;
    result->party_store = std::make_shared<Parties>();
    result->guild_store = std::make_shared<Guilds>();
    result->realtime_bus = std::make_shared<store_detail::NullBus<IRealtimeMessageBus, RealtimeChatEnvelope>>();
    result->party_realtime_bus = std::make_shared<store_detail::NullBus<IPartyRealtimeBus, PartyRealtimeEnvelope>>();
    result->guild_realtime_bus = std::make_shared<store_detail::NullBus<IGuildRealtimeBus, GuildRealtimeEnvelope>>();
    result->sessions = std::make_shared<Directory>();
    result->session_owners = std::make_shared<Ownership>();
    result->player_presence = std::make_shared<Presence>(result->session_owners);
    result->chat_rate_limits = std::make_shared<ChatLimits>();
    return result;
}
Stores &stores(Ports &ports) {
    if (!ports.stores)
        throw std::logic_error("Gateway stores have not started");
    return *ports.stores;
}
void install_stores(Ports &ports, std::shared_ptr<Stores> value) {
    if (!value)
        throw std::invalid_argument("Missing gateway stores");
    ports.stores = std::move(value);
}
void register_stores(Ports &ports) {
    ports.on(Start::stores, [&ports] {
        if (ports.stores)
            return;
        install_stores(ports, ports.config.redis_connection.empty()
                                  ? make_in_memory_stores()
                                  : make_redis_stores(ports.config.redis_connection, ports.config.redis_prefix,
                                                      ports.config.gateway_id, ports.metrics));
    });
    ports.on(Stop::stores, [&ports] { ports.stores.reset(); });
}
} // namespace seamless::gateway
