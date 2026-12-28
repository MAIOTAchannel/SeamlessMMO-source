#include <seamless/gateway/metrics.hpp>
#include <seamless/gateway/stores_stream.hpp>
namespace seamless::gateway {
namespace {
using namespace store_detail;
class RedisOwnership final : public ISessionOwnershipStore {
    std::shared_ptr<Connection> db_;
    std::string root_;
    GatewayMetrics *metrics_;
    template <class F> Reply measure(F action) {
        if (!metrics_)
            return action();
        auto started = std::chrono::steady_clock::now();
        auto record = [&](const char *outcome) {
            auto elapsed = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
            metrics_->at("gateway_route_operations_total").add(1, {"gateway", "redis", "other", outcome});
            metrics_->at("gateway_route_operation_duration_seconds").observe(elapsed, {"gateway", "redis", "other"});
        };
        Reply result{nullptr, freeReplyObject};
        try {
            result = action();
        } catch (...) {
            record("error");
            throw;
        }
        record("ok");
        return result;
    }
    Reply eval(const char *script, const Words &keys, const Words &args) {
        return measure([&] { return db_->eval(script, keys, args); });
    }
    Reply command(const Words &words) {
        return measure([&] { return db_->command(words); });
    }
    std::string key(std::string_view s) const { return root_ + std::string(s); }
    static bool read(Reply r, std::string_view s, SessionOwnership &out) {
        if (r->type != REDIS_REPLY_ARRAY || (r->elements != 1 && r->elements != 5))
            throw std::runtime_error("Invalid ownership response");
        out = {};
        if (r->elements == 5)
            out = {std::string(s), scalar(*r->element[1]), std::stoi(scalar(*r->element[2])),
                   from_ms(scalar(*r->element[3])), std::stoll(scalar(*r->element[4]))};
        return scalar(*r->element[0]) == "1";
    }
    static StoreTime hard_expiry(StoreTime t, StoreDuration d) {
        constexpr StoreTime max{StoreDuration{2534023007999999999LL}}, min{StoreDuration{-621355968000000000LL}};
        if (d > (max - t) / 2 || d < (min - t) / 2)
            throw std::out_of_range("Invalid lease expiry");
        return t + d + d;
    }

  public:
    RedisOwnership(std::shared_ptr<Connection> db, std::string prefix, GatewayMetrics *metrics)
        : db_(std::move(db)), root_(prefix + ":{gateway-realtime}:ownership:"), metrics_(metrics) {}
    bool try_acquire(std::string_view s, std::string_view g, int z, StoreTime t, StoreDuration d,
                     SessionOwnership &out) override {
        return read(
            eval(lua::RedisSessionOwnershipStore::AcquireScript, {key(s), key("fencing"), key("index")},
                 {std::string(g), std::to_string(z), millis(t), millis(d), std::string(s), millis(hard_expiry(t, d))}),
            s, out);
    }
    bool try_renew(std::string_view s, std::string_view g, std::int64_t f, int z, StoreTime t, StoreDuration d,
                   SessionOwnership &out) override {
        return read(eval(lua::RedisSessionOwnershipStore::RenewScript, {key(s), key("index")},
                         {std::string(g), std::to_string(f), std::to_string(z), millis(t), millis(d), std::string(s),
                          millis(hard_expiry(t, d))}),
                    s, out);
    }
    bool try_renew_preserving_zone(std::string_view s, std::string_view g, std::int64_t f, StoreTime t, StoreDuration d,
                                   SessionOwnership &out) override {
        out = {};
        if (d < std::chrono::milliseconds(1))
            return false;
        StoreTime hard;
        try {
            hard = hard_expiry(t, d);
        } catch (const std::out_of_range &) {
            return false;
        }
        return read(eval(lua::RedisSessionOwnershipStore::RenewPreservingZoneScript, {key(s), key("index")},
                         {std::string(g), std::to_string(f), millis(t), millis(d), std::string(s), millis(hard)}),
                    s, out);
    }
    SessionOwnershipLookup lookup(std::string_view s, std::string_view g, StoreTime) override {
        auto r = command({"HGETALL", key(s)});
        if (r->type != REDIS_REPLY_ARRAY || r->elements % 2)
            throw std::runtime_error("Invalid ownership hash");
        if (!r->elements)
            return {};
        std::map<std::string, std::string> m;
        for (size_t i = 0; i < r->elements; i += 2)
            m.emplace(scalar(*r->element[i]), scalar(*r->element[i + 1]));
        return {m.at("g") == g ? SessionOwnershipStatus::owned_by_self : SessionOwnershipStatus::owned_by_other,
                {std::string(s), m.at("g"), std::stoi(m.at("z")), from_ms(m.at("e")), std::stoll(m.at("f"))}};
    }
    bool try_release(std::string_view s, std::string_view g, std::int64_t f) override {
        return scalar(*eval(lua::RedisSessionOwnershipStore::ReleaseScript, {key(s), key("index")},
                            {std::string(g), std::to_string(f), std::string(s)})) != "0";
    }
    std::vector<SessionOwnership> list_owned_by(std::string_view g, StoreTime t) override {
        auto r = eval(lua::RedisSessionOwnershipStore::ListLiveSessionIdsScript, {key("index")}, {millis(t)});
        if (r->type != REDIS_REPLY_ARRAY)
            throw std::runtime_error("Invalid ownership index");
        std::vector<SessionOwnership> result;
        for (size_t i = 0; i < r->elements; ++i) {
            auto o = lookup(scalar(*r->element[i]), g, t);
            if (o.status == SessionOwnershipStatus::owned_by_self && !o.ownership.is_lease_expired(t))
                result.push_back(o.ownership);
        }
        return result;
    }
};
class RedisPresence final : public IPlayerPresenceStore {
    std::shared_ptr<Connection> db_;
    std::string root_;
    std::string key(std::string_view user) const { return root_ + ":presence:" + std::string(user); }

  public:
    RedisPresence(std::shared_ptr<Connection> db, const std::string &prefix)
        : db_(std::move(db)), root_(prefix + ":{gateway-realtime}") {}
    bool try_upsert(const PlayerPresence &p, StoreTime t, StoreDuration ttl) override {
        const auto blank = [](const std::string &s) {
            auto utf = boost::locale::conv::utf_to_utf<char16_t>(s);
            return std::ranges::all_of(utf, store_detail::whitespace);
        };
        if (blank(p.user_id) || blank(p.session_id) || blank(p.gateway_id) || p.fencing_token <= 0 ||
            ttl <= StoreDuration::zero())
            return false;
        return scalar(
                   *db_->eval(lua::RedisPlayerPresenceStore::UpsertScript,
                              {key(p.user_id), root_ + ":ownership:" + p.session_id, key("index")},
                              {p.session_id, millis(t), p.gateway_id, std::to_string(p.fencing_token),
                               p.zone_manager_id, p.zone_name, std::to_string(p.current_health),
                               std::to_string(p.max_health), std::to_string(p.current_mana), std::to_string(p.max_mana),
                               millis(ttl), std::to_string(p.character_class), p.user_id})) != "0";
    }
    bool try_remove(std::string_view u, std::string_view s, std::string_view g, std::int64_t f) override {
        return scalar(*db_->eval(lua::RedisPlayerPresenceStore::RemoveScript, {key(u), key("index")},
                                 {std::string(s), std::string(g), std::to_string(f), std::string(u)})) != "0";
    }
    bool try_get(std::string_view u, StoreTime now, PlayerPresence &out) override {
        auto r = db_->command({"HGETALL", key(u)});
        if (r->type != REDIS_REPLY_ARRAY || r->elements % 2)
            throw std::runtime_error("Invalid presence hash");
        std::map<std::string, std::string> m;
        for (size_t i = 0; i < r->elements; i += 2)
            m.emplace(scalar(*r->element[i]), scalar(*r->element[i + 1]));
        out = {};
        if (m.empty())
            return false;
        try {
            auto expiry = from_ms(m.at("e"));
            if (expiry < now) {
                db_->eval(lua::RedisPlayerPresenceStore::RemoveExpiredScript, {key(u), key("index")},
                          {m.at("s"), m.at("g"), m.at("f"), m.at("e"), millis(now), std::string(u)});
                return false;
            }
            out = {std::string(u),
                   m.at("s"),
                   m.at("g"),
                   std::stoll(m.at("f")),
                   m.at("zm"),
                   m.at("zn"),
                   std::stoi(m.at("hp")),
                   std::stoi(m.at("mh")),
                   std::stoi(m.at("mp")),
                   std::stoi(m.at("mm")),
                   std::stoi(m.at("c")),
                   expiry};
            return true;
        } catch (const std::invalid_argument &) {
            return false;
        } catch (const std::out_of_range &) {
            return false;
        }
    }
    std::vector<PlayerPresence> list_live(StoreTime now) override {
        auto r = db_->command({"ZRANGEBYSCORE", key("index"), millis(now), "+inf"});
        if (r->type != REDIS_REPLY_ARRAY)
            throw std::runtime_error("Invalid presence index");
        std::vector<PlayerPresence> result;
        for (size_t i = 0; i < r->elements; ++i) {
            PlayerPresence p;
            if (try_get(scalar(*r->element[i]), now, p))
                result.push_back(std::move(p));
        }
        return result;
    }
};
template <class Bus, class Envelope> class RedisBus final : public Bus {
    static constexpr bool guild = std::is_same_v<Envelope, GuildRealtimeEnvelope>;
    std::string config_, channel_;
    Connection publisher_;
    std::unique_ptr<RedisSocket> subscription_;
    std::mutex queue_mutex_;
    std::deque<std::string> queue_;
    std::atomic<std::int64_t> invalid_{}, dropped_{};
    std::atomic_bool subscribed_{};
    std::jthread worker_;
    void subscribe() {
        auto sub = std::make_unique<RedisSocket>(config_);
        auto r = sub->command({"SUBSCRIBE", channel_});
        if (r->type != REDIS_REPLY_ARRAY || r->elements != 3 || scalar(*r->element[0]) != "subscribe" ||
            scalar(*r->element[1]) != channel_)
            throw std::runtime_error("Redis subscription acknowledgement unavailable");
        subscription_ = std::move(sub);
        subscribed_ = true;
    }
    void read(std::stop_token stop) {
        while (!stop.stop_requested()) {
            try {
                if (!subscription_)
                    subscribe();
                auto r = subscription_->next_message();
                if (!r || r->type != REDIS_REPLY_ARRAY || r->elements != 3 || scalar(*r->element[0]) != "message")
                    continue;
                auto data = scalar(*r->element[2]);
                if constexpr (guild) {
                    if (data.empty() || data.size() > 65536 ||
                        boost::locale::conv::utf_to_utf<char16_t>(data).size() > 16384) {
                        ++invalid_;
                        continue;
                    }
                }
                std::lock_guard lock(queue_mutex_);
                if (guild && queue_.size() >= 4096)
                    ++dropped_;
                else
                    queue_.push_back(std::move(data));
            } catch (const std::exception &) {
                subscribed_ = false;
                subscription_.reset();
                if (!stop.stop_requested())
                    std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }
    }

  public:
    RedisBus(const std::string &config, std::string channel)
        : config_(config), channel_(std::move(channel)), publisher_(config) {
        subscribe();
        worker_ = std::jthread([this](std::stop_token stop) { read(stop); });
    }
    bool is_ready() override { return !guild || subscribed_.load(); }
    std::int64_t invalid_message_count() override { return invalid_.load(); }
    std::int64_t dropped_message_count() { return dropped_.load(); }
    void publish(Envelope value) override {
        if constexpr (!std::is_same_v<Envelope, RealtimeChatEnvelope>)
            if (!store_detail::valid(value))
                throw std::invalid_argument("Invalid realtime envelope");
        if (!is_ready())
            throw std::runtime_error("Redis subscription unavailable");
        publisher_.command({"PUBLISH", channel_, store_detail::serialize_envelope(store_detail::encode(value))});
    }
    int drain(int limit, const std::function<void(const Envelope &)> &sink) override {
        if (limit <= 0 || (guild && !sink))
            throw std::invalid_argument("Invalid realtime drain");
        int drained = 0;
        while (drained < limit) {
            std::string message;
            {
                std::lock_guard lock(queue_mutex_);
                if (queue_.empty())
                    break;
                message = std::move(queue_.front());
                queue_.pop_front();
            }
            ++drained;
            Envelope value;
            try {
                auto doc = boost::json::parse(message);
                store_detail::decode(doc.as_object(), value);
                if (!store_detail::valid(value)) {
                    ++invalid_;
                    continue;
                }
            } catch (const std::exception &) {
                ++invalid_;
                continue;
            }
            sink(value);
        }
        return drained;
    }
};
namespace party_lua = lua::RedisPartyStore;
class RedisParties final : public IPartyStore {
    std::shared_ptr<Connection> db_;
    std::string root_;
    std::string key(std::string_view id) const { return root_ + std::string(id); }
    std::string invite(std::string_view u) const { return root_ + "invite:" + std::string(u); }
    std::map<std::string, std::string> hash(const std::string &k) {
        auto r = db_->command({"HGETALL", k});
        if (r->type != REDIS_REPLY_ARRAY || r->elements % 2)
            throw std::runtime_error("Invalid party hash");
        std::map<std::string, std::string> m;
        for (std::size_t i = 0; i < r->elements; i += 2)
            m.emplace(scalar(*r->element[i]), scalar(*r->element[i + 1]));
        return m;
    }
    static Words members(const std::string &json) {
        auto v = boost::json::parse(json);
        if (v.is_null())
            return {};
        return boost::json::value_to<Words>(v);
    }
    PartyWriteResult write(const char *script, std::string_view id, Words args) {
        auto r = db_->eval(script, {key(id), key("users")}, args);
        if (r->type != REDIS_REPLY_ARRAY || r->elements < 2)
            throw std::runtime_error("Invalid party mutation");
        auto field = [&](size_t n) { return scalar(*r->element[n]); };
        auto outcome = field(0);
        if (outcome == "2")
            return {StoreWriteOutcome::stale, {}, {}, {}};
        if (outcome == "3")
            return {StoreWriteOutcome::rejected, static_cast<PartyWriteRejection>(std::stoi(field(1))), {}, {}};
        if (r->elements != 6)
            throw std::runtime_error("Invalid party mutation result");
        if (field(5) != "0")
            return {StoreWriteOutcome::committed, {}, {}, true};
        return {StoreWriteOutcome::committed,
                {},
                PartyData{std::string(id), field(2), members(field(4)), std::stoll(field(3))},
                false};
    }
    static PartyInviteData parse_invite(const redisReply &r, std::size_t at) {
        return {scalar(*r.element[at]), scalar(*r.element[at + 1]), from_ms(scalar(*r.element[at + 2])),
                std::stoll(scalar(*r.element[at + 3])), std::stoll(scalar(*r.element[at + 4]))};
    }

  public:
    RedisParties(std::shared_ptr<Connection> db, const std::string &prefix)
        : db_(std::move(db)), root_(prefix + ":{gateway-realtime}:party:") {}
    std::optional<std::string> disconnect_party_id(std::string_view user) override {
        // Membership and invitations are shared by gateways. Resolve both in one round trip.
        auto reply=db_->eval(party_lua::DisconnectScript,
                             {invite(user),key("invites"),key("users")},{std::string(user)});
        if (reply->type==REDIS_REPLY_NIL) return {};
        return scalar(*reply);
    }
    bool try_get_party(std::string_view id, std::optional<PartyData> &out) override {
        auto m = hash(key(id));
        out.reset();
        try {
            out = PartyData{std::string(id), m.at("l"), members(m.at("m")), std::stoll(m.at("r"))};
        } catch (const std::invalid_argument &) {
            return false;
        } catch (const std::out_of_range &) {
            return false;
        } catch (const boost::system::system_error &) {
            return false;
        }
        return true;
    }
    bool try_get_party_id_by_user(std::string_view u, std::optional<std::string> &out) override {
        auto r = db_->command({"HGET", key("users"), std::string(u)});
        out.reset();
        if (r->type == REDIS_REPLY_NIL)
            return false;
        out = scalar(*r);
        return true;
    }
    PartyWriteResult try_create_party(std::string_view id, std::string_view leader) override {
        return write(party_lua::CreateScript, id, {std::string(id), std::string(leader)});
    }
    PartyWriteResult try_add_member(std::string_view id, std::int64_t rev, std::string_view u, int limit) override {
        return write(party_lua::AddScript, id,
                     {std::string(id), std::to_string(rev), std::string(u), std::to_string(limit)});
    }
    PartyWriteResult try_remove_member(std::string_view id, std::int64_t rev, std::string_view u,
                                       std::optional<std::string> successor, int limit) override {
        return write(
            party_lua::RemoveScript, id,
            {std::string(id), std::to_string(rev), std::string(u), successor.value_or(""), std::to_string(limit)});
    }
    PartyWriteResult try_set_leader(std::string_view id, std::int64_t rev, std::string_view u) override {
        return write(party_lua::LeaderScript, id, {std::string(id), std::to_string(rev), std::string(u)});
    }
    PartyWriteResult try_disband(std::string_view id, std::int64_t rev) override {
        return write(party_lua::DisbandScript, id, {std::string(id), std::to_string(rev)});
    }
    bool try_get_invite(std::string_view u, PartyInviteData &out) override {
        auto m = hash(invite(u));
        out = {};
        try {
            out = {m.at("p"), m.at("f"), from_ms(m.at("e")), std::stoll(m.at("r")),
                   m.contains("pr") ? std::stoll(m.at("pr")) : 0};
        } catch (const std::invalid_argument &) {
            return false;
        } catch (const std::out_of_range &) {
            return false;
        }
        return true;
    }
    bool try_save_invite(std::string_view u, PartyInviteData i, std::int64_t rev, StoreTime now,
                         std::optional<PartyInviteData> &replaced) override {
        replaced.reset();
        auto r = db_->eval(
            party_lua::SaveInviteScript,
            {key(i.party_id), key("users"), invite(u), key("invites"), key("invite-revision")},
            {i.party_id, i.from_user_id, millis(i.expires_utc), std::string(u), std::to_string(rev), millis(now)});
        if (r->elements < 3 || scalar(*r->element[0]) == "0")
            return false;
        if (r->elements >= 8 && scalar(*r->element[2]) != "0")
            replaced = parse_invite(*r, 3);
        return true;
    }
    bool remove_invite(std::string_view u) override {
        return scalar(*db_->eval(party_lua::RemoveInviteScript, {invite(u), key("invites")}, {std::string(u)})) != "0";
    }
    bool try_consume_invite(std::string_view u, std::string_view id, std::int64_t rev, StoreTime,
                            PartyInviteData &out) override {
        auto r = db_->eval(party_lua::ConsumeInviteScript, {invite(u), key("invites")},
                           {std::string(id), std::to_string(rev), std::string(u)});
        out = {};
        if (r->elements < 6 || scalar(*r->element[0]) == "0")
            return false;
        out = parse_invite(*r, 1);
        return true;
    }
    std::vector<std::pair<std::string, PartyInviteData>> get_all_invites() override {
        auto r = db_->command({"ZRANGE", key("invites"), "0", "-1", "WITHSCORES"});
        std::vector<std::pair<std::string, PartyInviteData>> result;
        for (std::size_t n = 0; n + 1 < r->elements; n += 2) {
            auto u = scalar(*r->element[n]);
            PartyInviteData i;
            if (try_get_invite(u, i))
                result.emplace_back(u, std::move(i));
            else
                db_->eval(party_lua::RemoveMissingInviteIndexScript, {invite(u), key("invites")},
                          {u, scalar(*r->element[n + 1])});
        }
        return result;
    }
    bool try_disband_abandoned_party(std::string_view id, std::int64_t rev, StoreTime now) override {
        return scalar(*db_->eval(party_lua::DisbandAbandonedScript, {key(id), key("users"), key("invites")},
                                 {std::string(id), std::to_string(rev), millis(now), invite("")})) != "0";
    }
};
class RedisInvites final : public IGuildInviteStore {
    std::shared_ptr<Connection> db_;
    std::string root_;
    std::string key(std::string_view u) const { return root_ + ":user:" + std::string(u); }
    static bool accepted(const redisReply &r, std::size_t fields) {
        return r.type == REDIS_REPLY_ARRAY && r.elements >= fields && scalar(*r.element[0]) != "0";
    }
    static GuildInviteRecord record(const redisReply &r, std::size_t offset) {
        return {scalar(*r.element[offset]), scalar(*r.element[offset + 1]), from_ms(scalar(*r.element[offset + 2])),
                std::stoll(scalar(*r.element[offset + 3]))};
    }
    static bool claim(std::string_view u, const redisReply &r, GuildInviteAcceptanceClaim &out) {
        out = {};
        if (!accepted(r, 6))
            return false;
        out = {std::string(u),        scalar(*r.element[1]), scalar(*r.element[2]), std::stoll(scalar(*r.element[3])),
               scalar(*r.element[4]), scalar(*r.element[5])};
        return true;
    }

  public:
    RedisInvites(std::shared_ptr<Connection> db, const std::string &prefix)
        : db_(std::move(db)), root_(prefix + ":{gateway-realtime}:guild:invite") {}
    bool try_get(std::string_view u, StoreTime now, GuildInviteRecord &out) override {
        auto r = db_->command({"HGETALL", key(u)});
        if (r->type != REDIS_REPLY_ARRAY || r->elements % 2)
            throw std::runtime_error("Invalid guild invite hash");
        std::map<std::string, std::string> m;
        for (size_t i = 0; i < r->elements; i += 2)
            m.emplace(scalar(*r->element[i]), scalar(*r->element[i + 1]));
        out = {};
        if (m.empty() || (m.contains("s") && m.at("s") != "O"))
            return false;
        try {
            out = {m.at("g"), m.at("f"), from_ms(m.at("e")), std::stoll(m.at("r"))};
        } catch (const std::invalid_argument &) {
            return false;
        } catch (const std::out_of_range &) {
            return false;
        }
        if (out.expires_utc > now)
            return true;
        try_remove(u, out.revision);
        out = {};
        return false;
    }
    bool try_issue(std::string_view u, std::string_view g, std::string_view from, StoreTime expiry, StoreTime now,
                   GuildInviteRecord &out, std::optional<GuildInviteRecord> &replaced) override {
        store_detail::validate_issue(u, g, from);
        out = {};
        replaced.reset();
        try {
            auto r = db_->eval(lua::RedisGuildInviteStore::IssueScript, {key(u), root_ + ":revision"},
                               {std::string(u), std::string(g), std::string(from), millis(expiry), millis(now)});
            if (!accepted(*r, 3))
                return false;
            out = {std::string(g), std::string(from), expiry, std::stoll(scalar(*r->element[1]))};
            if (scalar(*r->element[2]) != "0" && r->elements >= 7)
                replaced = record(*r, 3);
            return true;
        } catch (const StoreRedisServerError &) {
            return false;
        }
    }
    bool try_consume(std::string_view u, std::string_view g, std::int64_t rev, StoreTime now,
                     GuildInviteRecord &out) override {
        auto r = db_->eval(lua::RedisGuildInviteStore::ConsumeScript, {key(u)},
                           {std::string(u), std::string(g), std::to_string(rev), millis(now)});
        out = {};
        if (!accepted(*r, 5))
            return false;
        out = record(*r, 1);
        return true;
    }
    bool try_remove(std::string_view u, std::int64_t rev) override {
        return scalar(*db_->eval(lua::RedisGuildInviteStore::RemoveExactScript, {key(u)},
                                 {std::string(u), std::to_string(rev)})) != "0";
    }
    bool try_remove_exact(std::string_view u, std::string_view g, std::string_view from, std::int64_t rev) override {
        return scalar(*db_->eval(lua::RedisGuildInviteStore::RemoveDeliveryExactScript, {key(u)},
                                 {std::string(u), std::string(g), std::string(from), std::to_string(rev)})) != "0";
    }
    bool try_claim_acceptance(std::string_view u, std::string_view g, std::string_view from, std::int64_t rev,
                              std::string_view auth, std::string_view op, StoreTime now,
                              GuildInviteAcceptanceClaim &out) override {
        store_detail::validate_claim(u, g, from, rev, auth, op);
        return claim(u,
                     *db_->eval(lua::RedisGuildInviteStore::ClaimAcceptanceScript, {key(u)},
                                {std::string(u), std::string(g), std::string(from), std::to_string(rev),
                                 std::string(auth), std::string(op), millis(now)}),
                     out);
    }
    bool try_get_pending_acceptance(std::string_view u, std::string_view auth, std::string_view op,
                                    GuildInviteAcceptanceClaim &out) override {
        return claim(u,
                     *db_->eval(lua::RedisGuildInviteStore::ReadPendingAcceptanceScript, {key(u)},
                                {std::string(u), std::string(auth), std::string(op)}),
                     out);
    }
    bool try_complete_acceptance(GuildInviteAcceptanceClaim c) override {
        return scalar(*db_->eval(lua::RedisGuildInviteStore::CompleteAcceptanceScript, {key(c.user_id)},
                                 {c.user_id, c.guild_id, c.from_user_id, std::to_string(c.invite_revision),
                                  c.auth_session_id, c.operation_id})) != "0";
    }
    std::vector<std::string> sweep_expired(StoreTime) override { return {}; }
};
class RedisChatLimits final : public IChatRateLimitStore {
    std::shared_ptr<Connection> db_;
    std::string prefix_;

  public:
    RedisChatLimits(std::shared_ptr<Connection> db, const std::string &prefix) : db_(std::move(db)), prefix_(prefix) {}
    bool try_consume(std::string_view user, StoreTime now, StoreDuration window, int max_messages) override {
        auto guid = common::make_guid();
        if (!guid)
            throw std::runtime_error("Chat message ID unavailable");
        std::erase(*guid, '-');
        auto at = millis(now), width = millis(window);
        return scalar(*db_->eval(lua::RedisChatRateLimitStore::ConsumeScript,
                                 {prefix_ + ":chat-rate:" + std::string(user)},
                                 {std::to_string(std::stoll(at) - std::stoll(width)), std::to_string(max_messages), at,
                                  at + ":" + *guid, width})) != "0";
    }
};
} // namespace
std::shared_ptr<Stores> make_redis_stores(const std::string &connection, const std::string &prefix,
                                          const std::string &gateway, GatewayMetrics *metrics) {
    std::shared_ptr<Connection> db;
    try {
        db = std::make_shared<Connection>(connection);
    } catch (const std::exception &) {
        throw std::runtime_error("Redis realtime store could not connect during startup.");
    }
    auto result = make_in_memory_stores();
    result->session_owners = std::make_shared<RedisOwnership>(db, prefix, metrics);
    result->player_presence = std::make_shared<RedisPresence>(db, prefix);
    result->chat_rate_limits = std::make_shared<RedisChatLimits>(db, prefix);
    result->realtime_bus =
        std::make_shared<RedisBus<IRealtimeMessageBus, RealtimeChatEnvelope>>(connection, prefix + ":realtime:chat");
    result->party_realtime_bus =
        std::make_shared<RedisBus<IPartyRealtimeBus, PartyRealtimeEnvelope>>(connection, prefix + ":realtime:party");
    result->guild_realtime_bus =
        std::make_shared<RedisBus<IGuildRealtimeBus, GuildRealtimeEnvelope>>(connection, prefix + ":realtime:guild");
    result->guild_invite_store = std::make_shared<RedisInvites>(db, prefix);
    result->local_guild_authority = false;
    store_detail::compose_streams(*result, connection, prefix, gateway);
    store_detail::compose_ghost(*result, connection, prefix);
    result->party_store = std::make_shared<RedisParties>(db, prefix);
    return result;
}
} // namespace seamless::gateway
