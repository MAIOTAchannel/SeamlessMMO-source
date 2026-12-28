#include <packets.hpp>
#include <seamless/gateway/stores_stream.hpp>
#include <set>

namespace seamless::gateway {
bool TargetedForwardEnvelopeValidator::is_valid(const TargetedForwardEnvelope &e, std::string_view destination,
                                                StoreTime now, const TargetedForwardingOptions &options) {
    return store_detail::canonical(e.message_id, 64, true) && store_detail::canonical(e.source_gateway_id, 64, true) &&
           store_detail::canonical(e.target_gateway_id, 64, true) && store_detail::canonical(e.session_id, 160, true) &&
           e.source_gateway_id != e.target_gateway_id && e.target_gateway_id == destination &&
           e.target_ownership_fencing_token > 0 && e.source_zone_id >= 0 && e.transfer_sequence >= 0 &&
           (e.kind == TargetedForwardKind::movement_latest || e.kind == TargetedForwardKind::reliable_gameplay) && !e.payload.empty() &&
           std::ssize(e.payload) <= options.max_payload_bytes && e.created_utc <= now + std::chrono::seconds(30) && e.created_utc > now - options.effective_max_age();
}

void TargetedForwardEnvelopeValidator::validate_for_publish(const TargetedForwardEnvelope &e, StoreTime now,
                                                            const TargetedForwardingOptions &options) {
    if (!is_valid(e, e.target_gateway_id, now, options))
        throw std::invalid_argument("Invalid targeted-forward envelope");
}
} // namespace seamless::gateway

namespace seamless::gateway::store_detail {
namespace {
using Kind = TargetedForwardKind;
using Decision = TargetedForwardDisposition;
using Envelope = TargetedForwardEnvelope;
using Sequence = std::pair<std::int64_t, std::int64_t>;
using Order = std::pair<std::int64_t, Sequence>;
using Owner = std::pair<std::string, std::int64_t>;
using namespace std::chrono_literals;
Sequence sequence(std::string_view id) {
    auto dash = id.find('-');
    Sequence s{-1, -1};
    if (dash == id.npos)
        return s;
    auto parse = [](std::string_view part, std::int64_t &out) {
        auto [end, err] = std::from_chars(part.data(), part.data() + part.size(), out);
        return err == std::errc{} && end == part.data() + part.size() && out >= 0;
    };
    if (!parse(id.substr(0, dash), s.first) || !parse(id.substr(dash + 1), s.second))
        return {-1, -1};
    return s;
}
std::optional<Envelope> decode_entry(const StoreStreamEntry &entry, int max_payload_bytes) {
    auto field = std::ranges::find(entry.values, std::string("data"), &std::pair<std::string, std::string>::first);
    if (field == entry.values.end() || std::ssize(field->second) > 2LL * max_payload_bytes + 2048)
        return {};
    try {
        auto doc = boost::json::parse(field->second);
        auto &o = doc.as_object();
        auto str = [&](const char *name) { return boost::json::value_to<std::string>(o.at(name)); };
        auto b = common::base64_decode(str("Payload"));
        if (!b)
            return {};
        return Envelope{str("MessageId"),
                        str("SourceGatewayId"),
                        str("TargetGatewayId"),
                        str("SessionId"),
                        o.at("TargetOwnershipFencingToken").to_number<std::int64_t>(),
                        o.at("SourceZoneId").to_number<int>(),
                        o.at("TransferSequence").to_number<std::int64_t>(),
                        static_cast<Kind>(o.at("Kind").to_number<int>()),
                        std::vector<std::uint8_t>(b->begin(), b->end()),
                        parse_utc(str("CreatedUtc"))};
    } catch (const std::exception &) {
        return {};
    }
}
// 1 when neither stream has a pending or an undelivered entry for its group: one round trip for an idle drain.
constexpr char IdleScript[] = R"lua(for i=1,2 do
  local found=false
  for _,g in ipairs(redis.call('XINFO','GROUPS',KEYS[i])) do
    local m={}
    for j=1,#g,2 do m[g[j]]=g[j+1] end
    if m['name']==ARGV[i] then
      found=true
      if tonumber(m['pending'])>0 then return 0 end
      if redis.call('XREAD','COUNT',1,'STREAMS',KEYS[i],m['last-delivered-id']) then return 0 end
    end
  end
  if not found then return 0 end
end
return 1)lua";
// The entities a movement payload moves. Content this Gateway does not know counts as entity -1.
std::vector<std::int32_t> moved_entities(const std::vector<std::uint8_t> &payload) {
    using Move = netpacket::packets::NetworkPackets::Movement::MoveUpdatePacket;
    std::vector<std::int32_t> result;
    netpacket::NetDataReader reader(payload);
    do {
        std::uint64_t hash{};
        Move move;
        if (!reader.get(hash) || hash != Move::type_hash || !netpacket::deserialize(reader, move)) {
            result.push_back(-1);
            break;
        }
        result.push_back(move.entity_id);
    } while (reader.remaining());
    return result;
}
const char *suffix(Kind k) { return k == Kind::reliable_gameplay ? ":reliable" : ":movement"; }
class ForwardPublisher final : public ITargetedForwardPublisher {
    TargetedForwardingOptions options_;
    Connection db_;
    std::string root_;

  public:
    ForwardPublisher(const std::string &connection, const std::string &prefix, TargetedForwardingOptions options)
        : options_(options), db_(connection), root_(prefix + ":{gateway-forward}:target:") {}
    std::string publish(const Envelope &e, StoreTime now) override {
        TargetedForwardEnvelopeValidator::validate_for_publish(e, now, options_);
        boost::json::object o{{"MessageId", e.message_id},
                              {"SourceGatewayId", e.source_gateway_id},
                              {"TargetGatewayId", e.target_gateway_id},
                              {"SessionId", e.session_id},
                              {"TargetOwnershipFencingToken", e.target_ownership_fencing_token},
                              {"SourceZoneId", e.source_zone_id},
                              {"TransferSequence", e.transfer_sequence},
                              {"Kind", static_cast<int>(e.kind)},
                              {"Payload", binary64(e.payload)},
                              {"CreatedUtc", iso(e.created_utc)}};
        return scalar(*db_.command({"XADD", root_ + e.target_gateway_id + suffix(e.kind), "MAXLEN", std::to_string(options_.max_stream_length), "*",
                                    "data", serialize_envelope(o)}));
    }
};
class ForwardConsumer final : public ITargetedForwardConsumer {
    TargetedForwardingOptions options_;
    Connection db_;
    std::string root_, target_, name_;
    std::map<Owner, Order> cache_;
    std::deque<Owner> insertion_;
    bool quiet_{}; // The previous drain found nothing.
    struct Stream {
        std::string key, group;
    };
    Stream stream(Kind k) const {
        auto g = "target:" + target_ + suffix(k);
        return {root_ + g, g};
    }
    std::string movement_key(const Owner &o) const {
        return root_ + "movement:" + target_ + ":" + o.first + ":" + std::to_string(o.second);
    }
    std::string dedupe(const Envelope &e) const { return root_ + "dedupe:" + target_ + ":" + e.message_id; }
    void cache(const Owner &o, Order order) {
        if (!cache_.contains(o))
            insertion_.push_back(o);
        cache_[o] = order;
        if (std::ssize(insertion_) > options_.max_stream_length) {
            cache_.erase(insertion_.front());
            insertion_.pop_front();
        }
    }
    Order latest(const Owner &o) {
        if (auto it = cache_.find(o); it != cache_.end())
            return it->second;
        auto r = db_.command({"GET", movement_key(o)});
        Order order{-1, {-1, -1}};
        if (r->type != REDIS_REPLY_NIL) {
            auto raw = scalar(*r);
            auto bar = raw.find('|');
            if (bar != raw.npos) {
                auto s = sequence(raw.substr(bar + 1));
                std::int64_t t;
                auto [end, ec] = std::from_chars(raw.data(), raw.data() + bar, t);
                if (s.first >= 0 && ec == std::errc{} && end == raw.data() + bar && t >= 0)
                    order = {t, s};
            }
        }
        cache(o, order);
        return order;
    }
    void mark(const Owner &o, Order order) {
        cache(o, std::max(latest(o), order));
        db_.eval(lua::Forward::StoreMaximumScript, {movement_key(o)},
                 {std::to_string(order.first), std::to_string(order.second.first), std::to_string(order.second.second),
                  millis(options_.effective_dedupe_ttl())});
    }
    std::vector<StoreStreamEntry> read(const Stream &s, std::string id, int count) {
        return read_streams(*db_.command(
            {"XREADGROUP", "GROUP", s.group, name_, "COUNT", std::to_string(count), "STREAMS", s.key, std::move(id)}));
    }
    static Decision invoke(const Sink &f, const Envelope &e) {
        try {
            return f(e);
        } catch (...) {
            return Decision::retry;
        }
    }
    struct Candidate {
        std::string id;
        std::optional<Envelope> e;
        Decision decision;
    };
    std::pair<int, bool> process(const Stream &s, const std::vector<StoreStreamEntry> &rows, StoreTime now,
                                 const Sink &check, const Sink &deliver) {
        std::vector<Candidate> candidates;
        std::map<Owner, Order> newest;
        auto accepted = [&](const Envelope &e) { return db_.command({"EXISTS", dedupe(e)})->integer != 0; };
        auto ack = [&](const std::string &id) { db_.command({"XACK", s.key, s.group, id}); };
        for (const auto &row : rows) {
            auto e = decode_entry(row, options_.max_payload_bytes);
            Decision d = Decision::reject;
            if (e && TargetedForwardEnvelopeValidator::is_valid(*e, target_, now, options_) && !accepted(*e))
                d = invoke(check, *e);
            if (d == Decision::reject)
                ack(row.id);
            if (d == Decision::accept && e->kind == Kind::movement_latest) {
                Owner owner{e->session_id, e->target_ownership_fencing_token};
                Order order{e->transfer_sequence, sequence(row.id)};
                auto [it, added] = newest.emplace(owner, order);
                if (!added)
                    it->second = std::max(it->second, order);
            }
            candidates.push_back({row.id, std::move(e), d});
        }
        // The Zone splits one frame for a viewer over several payloads with different entities. A payload is
        // stale only when later ones of the same route move every entity in it, so at most one payload per
        // moved entity is delivered however long the backlog is.
        std::vector<bool> superseded(candidates.size());
        std::map<Owner, std::set<std::int32_t>> moved;
        for (auto i = candidates.size(); i-- > 0;) {
            const auto &c = candidates[i];
            if (c.decision != Decision::accept || c.e->kind != Kind::movement_latest)
                continue;
            const Owner owner{c.e->session_id, c.e->target_ownership_fencing_token};
            bool needed = false;
            if (c.e->transfer_sequence == newest.at(owner).first)
                for (auto entity : moved_entities(c.e->payload))
                    needed |= moved[owner].insert(entity).second;
            superseded[i] = !needed;
        }
        int n = 0;
        for (const auto &c : candidates) {
            const auto index = static_cast<std::size_t>(n++);
            if (c.decision == Decision::reject)
                continue;
            auto &e = *c.e;
            if (c.decision == Decision::retry) {
                if (e.kind == Kind::reliable_gameplay)
                    return {n, true};
                continue;
            }
            Owner o{e.session_id, e.target_ownership_fencing_token};
            Order order{e.transfer_sequence, sequence(c.id)};
            if (accepted(e) || (e.kind == Kind::movement_latest && (superseded[index] || order <= latest(o)))) {
                ack(c.id);
                continue;
            }
            auto d = invoke(deliver, e);
            if (d == Decision::retry) {
                if (e.kind == Kind::reliable_gameplay)
                    return {n, true};
                continue;
            }
            if (d == Decision::accept) {
                db_.command({"SET", dedupe(e), "1", "PX", millis(options_.effective_dedupe_ttl()), "NX"});
                if (e.kind == Kind::movement_latest)
                    mark(o, order);
            }
            ack(c.id);
        }
        return {n, false};
    }
    using Pending = std::map<Sequence, StoreStreamEntry>;
    static void merge(Pending &batch, std::vector<StoreStreamEntry> rows) {
        for (auto &row : rows)
            batch[sequence(row.id)] = std::move(row);
    }
    bool nothing_pending(const Stream &s) {
        auto summary = db_.command({"XPENDING", s.key, s.group});
        return summary->elements && summary->element[0]->integer == 0;
    }
    // Reliable rows never include new entries, which must wait until nothing is pending: known_empty then
    // says that this call has already seen the pending list empty.
    std::vector<StoreStreamEntry> pending(const Stream &s, Kind kind, int limit, bool &known_empty) {
        const auto idle_ms = std::chrono::duration_cast<std::chrono::milliseconds>(options_.effective_pending_idle()).count();
        Pending batch;
        bool reliable = kind == Kind::reliable_gameplay;
        Reply metadata{nullptr, freeReplyObject};
        if (reliable)
            metadata = db_.command({"XPENDING", s.key, s.group, "-", "+", std::to_string(limit)});
        if (reliable && metadata->elements == 0) {
            known_empty = true;
            return {};
        }
        if (!reliable && nothing_pending(s))
            return read(s, ">", limit);
        merge(batch, read(s, "0-0", limit));
        if (!reliable && std::ssize(batch) < limit)
            metadata = db_.command(
                {"XPENDING", s.key, s.group, "IDLE", std::to_string(idle_ms), "-", "+", std::to_string(limit - std::ssize(batch))});
        Words ids{"XCLAIM", s.key, s.group, name_, std::to_string(idle_ms)};
        if (metadata)
            for (size_t i = 0; i < metadata->elements; ++i) {
                auto &m = *metadata->element[i];
                if (m.elements < 4)
                    throw std::runtime_error("Invalid pending metadata");
                if (reliable && scalar(*m.element[1]) == name_)
                    continue;
                if (reliable && m.element[2]->integer < idle_ms)
                    break;
                ids.push_back(scalar(*m.element[0]));
            }
        if (ids.size() > 5)
            merge(batch, stream_rows(*db_.command(ids)));
        std::vector<StoreStreamEntry> result;
        if (reliable) {
            for (size_t i = 0; i < metadata->elements; ++i) {
                auto it = batch.find(sequence(scalar(*metadata->element[i]->element[0])));
                if (it == batch.end())
                    break;
                result.push_back(std::move(it->second));
            }
        } else {
            if (std::ssize(batch) < limit)
                merge(batch, read(s, ">", limit - static_cast<int>(batch.size())));
            for (auto &[id, row] : batch)
                result.push_back(std::move(row));
        }
        return result;
    }

  public:
    ForwardConsumer(const std::string &connection, const std::string &prefix, const std::string &gateway,
                    const std::string &consumer, TargetedForwardingOptions options)
        : options_(options), db_(connection), root_(prefix + ":{gateway-forward}:"), target_(gateway), name_(consumer) {
        for (auto k : {Kind::reliable_gameplay, Kind::movement_latest}) {
            auto s = stream(k);
            db_.ensure_group(s.key, s.group);
        }
    }
    int drain(int limit, StoreTime now, const Sink &check, const Sink &deliver) override {
        if (limit <= 0 || !check || !deliver)
            throw std::invalid_argument("Invalid targeted drain");
        auto reliable = stream(Kind::reliable_gameplay), movement = stream(Kind::movement_latest);
        if (std::exchange(quiet_, false) &&
            db_.eval(IdleScript, {reliable.key, movement.key}, {reliable.group, movement.group})->integer == 1) {
            quiet_ = true;
            return 0;
        }
        bool known_empty = false;
        auto [used, blocked] =
            process(reliable, pending(reliable, Kind::reliable_gameplay, limit, known_empty), now, check, deliver);
        if (!blocked && used < limit && (known_empty || nothing_pending(reliable)))
            used += process(reliable, read(reliable, ">", limit - used), now, check, deliver).first;
        if (used < limit)
            used += process(movement, pending(movement, Kind::movement_latest, limit - used, known_empty), now, check,
                            deliver)
                        .first;
        quiet_ = used == 0;
        return used;
    }
};
} // namespace
void compose_streams(Stores &s, const std::string &connection, const std::string &prefix, const std::string &gateway) {
    auto guid = common::make_guid().value();
    std::erase(guid, '-');
    s.targeted_forward_publisher = make_redis_targeted_forward_publisher(connection, prefix);
    s.targeted_forward_consumer = make_redis_targeted_forward_consumer(connection, prefix, gateway, gateway + "-" + guid);
}
} // namespace seamless::gateway::store_detail

namespace seamless::gateway {
namespace {
void validate_options(const TargetedForwardingOptions &options) {
    if (options.max_stream_length <= 0 || options.max_payload_bytes <= 0 ||
        options.effective_max_age() <= StoreDuration::zero() || options.effective_pending_idle() < StoreDuration::zero() ||
        options.effective_dedupe_ttl() <= StoreDuration::zero())
        throw std::out_of_range("Invalid targeted-forwarding options");
}
} // namespace
std::shared_ptr<ITargetedForwardPublisher> make_redis_targeted_forward_publisher(
    const std::string &connection, const std::string &prefix, const TargetedForwardingOptions &options) {
    validate_options(options);
    return std::make_shared<store_detail::ForwardPublisher>(connection, prefix, options);
}
std::shared_ptr<ITargetedForwardConsumer> make_redis_targeted_forward_consumer(
    const std::string &connection, const std::string &prefix, const std::string &gateway,
    const std::string &consumer, const TargetedForwardingOptions &options) {
    if (!store_detail::canonical(gateway, 64, true) || !store_detail::canonical(consumer, 128, true))
        throw std::invalid_argument("Invalid targeted-forward consumer identity");
    validate_options(options);
    return std::make_shared<store_detail::ForwardConsumer>(connection, prefix, gateway, consumer, options);
}
} // namespace seamless::gateway
