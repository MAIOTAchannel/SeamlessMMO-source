#include <algorithm>
#include <boost/json.hpp>
#include <boost/url.hpp>
#include <charconv>
#include <seamless/common/crypto.hpp>
#include <seamless/common/http.hpp>
#include <seamless/zone/lease_client.hpp>
#include <stdexcept>

namespace seamless::zone {
using namespace std::chrono;
using namespace std::chrono_literals;
namespace json = boost::json;
namespace {
std::string compact_guid() {
    auto guid = common::make_guid();
    if (!guid)
        throw std::runtime_error("lease identifier generation failed");
    std::erase(*guid, '-');
    return *guid;
}
std::int64_t utc_ms() { return duration_cast<milliseconds>(system_clock::now().time_since_epoch()).count(); }
} // namespace

LeaseClient::LeaseClient(std::string base, std::string active, std::string recovery, milliseconds budget,
                         milliseconds verify_cache_ttl)
    : base_(std::move(base)), active_(std::move(active)), recovery_(std::move(recovery)), budget_(budget),
      verify_cache_ttl_(verify_cache_ttl) {
    auto uri = boost::urls::parse_uri(base_);
    if (!uri || (uri->scheme() != "http" && uri->scheme() != "https") || uri->host().empty() ||
        uri->has_userinfo() || uri->has_query() || uri->has_fragment() ||
        (!uri->encoded_path().empty() && uri->encoded_path() != "/") || budget <= 0ms || budget > 5s ||
        verify_cache_ttl < 0ms ||
        active_ == recovery_ || active_.size() < 16 || active_.size() > 512 || recovery_.size() < 16 ||
        recovery_.size() > 512)
        throw std::invalid_argument("invalid lease client configuration");
    if (base_.back() == '/')
        base_.pop_back();
}
LeaseClient::Reply LeaseClient::send(const char *operation, const LeaseProof &p,
                                     const std::string *validator) const {
    std::string_view op(operation);
    common::HttpCall call;
    call.url = base_ + "/internal/zone-outbox-leases/" + operation;
    call.timeout = budget_;
    call.body_limit = 1024;
    if (validator)
        call.headers.set("X-Zone-Outbox-Lease-Validator-Credential", *validator);
    else
        call.headers.set("X-Zone-Outbox-Lease-Credential", p.mode == LeaseMode::active ? active_ : recovery_);
    json::object body{{"HolderId", p.holder},
                      {"RequestId", p.request},
                      {"ZoneId", p.identity.zone},
                      {"RuntimeGeneration", p.identity.generation},
                      {"UserId", p.identity.user},
                      {"SessionEpoch", p.identity.epoch},
                      {"PlacementId", p.identity.placement},
                      {"Mode", p.mode == LeaseMode::active ? "Active" : "Recovery"}};
    const bool check = op == "check" || op == "validate";
    if (check) {
        body["ExpiresUnixMilliseconds"] = p.expiry_ms;
        body["FencingToken"] = std::to_string(p.token);
    } else {
        body["TtlMilliseconds"] = 30000;
        if (p.token > 0)
            call.headers.set("X-Zone-Outbox-Fencing-Token", std::to_string(p.token));
    }
    const auto deadline = steady_clock::now() + budget_;
    const auto result = common::post_json(std::move(call), body);
    if (steady_clock::now() >= deadline || result.error || !result.response ||
        result.response->result_int() / 100 != 2)
        return {};
    boost::system::error_code ec;
    const auto doc = json::parse(result.response->body(), ec);
    if (ec || !doc.is_object())
        return {};
    const auto &fields = doc.as_object();
    const auto outcome = fields.if_contains("Outcome");
    const auto token = fields.if_contains("FencingToken");
    const auto expiry = fields.if_contains("ExpiresUnixMilliseconds");
    if (!outcome || !outcome->is_string() || !token || !expiry || !expiry->is_int64())
        return {};
    Reply reply{std::string(outcome->as_string()), 0, expiry->as_int64()};
    if (check) {
        if (!token->is_string() || token->as_string() != std::to_string(p.token))
            return {};
        reply.token = p.token;
    } else if (token->is_int64())
        reply.token = token->as_int64();
    else
        return {};
    return reply;
}
std::unique_ptr<OutboxLease> LeaseClient::acquire(OutboxIdentity identity, LeaseMode mode) const {
    LeaseProof proof{std::move(identity), mode, compact_guid(), compact_guid(), 0, 0};
    const auto requested = steady_clock::now();
    auto reply = send("acquire", proof);
    if ((reply.outcome != "Acquired" && reply.outcome != "Replay") || reply.token <= 0)
        throw std::runtime_error("outbox lease acquisition failed");
    proof.token = reply.token;
    proof.expiry_ms = reply.expiry;
    return std::unique_ptr<OutboxLease>(
        new OutboxLease(std::make_shared<LeaseClient>(*this), std::move(proof), requested));
}
bool LeaseClient::validate(const LeaseProof &proof, const std::string &validator) const {
    auto result = send("validate", proof, &validator);
    return result.outcome == "Valid" && result.expiry == proof.expiry_ms && result.token == proof.token;
}
OutboxLease::OutboxLease(std::shared_ptr<const LeaseClient> client, LeaseProof proof,
                         steady_clock::time_point requested)
    : client_(std::move(client)), proof_(std::move(proof)), last_verified_(requested),
      verify_cache_ttl_(client_->verify_cache_ttl_) {
    if (!set_expiry(proof_.expiry_ms))
        throw std::runtime_error("invalid lease expiry");
}
bool OutboxLease::set_expiry(std::int64_t expiry) {
    auto now = utc_ms();
    auto latest = client_->latest_utc_->load();
    while (latest < now && !client_->latest_utc_->compare_exchange_weak(latest, now)) {
    }
    now = std::max(now, latest);
    if (expiry <= now || expiry > now + 3600000)
        return false;
    proof_.expiry_ms = expiry;
    deadline_ = steady_clock::now() + milliseconds(expiry - now);
    deadline_ticks_.store(deadline_.time_since_epoch().count());
    return true;
}
bool OutboxLease::current() const {
    return valid_.load() && steady_clock::now().time_since_epoch().count() < deadline_ticks_.load();
}
std::optional<LeaseProof> OutboxLease::refresh(milliseconds minimum, bool force_remote) {
    std::lock_guard lock(mutex_);
    if (minimum < 0ms || minimum > 11s || !valid_)
        return {};
    const auto now = steady_clock::now();
    if (now >= deadline_) {
        valid_ = false;
        return {};
    }
    const bool renew = deadline_ - now <= std::max(minimum, 5000ms);
    if (!force_remote && !renew && verify_cache_ttl_ > 0ms && now - last_verified_ < verify_cache_ttl_)
        return current() ? std::optional{proof_} : std::nullopt;
    last_verified_ = {};
    const auto reply = client_->send(renew ? "renew" : "check", proof_);
    if (!valid_ || steady_clock::now() >= deadline_) {
        valid_ = false;
        return {};
    }
    if (reply.outcome.empty() || reply.outcome == "Unavailable") {
        // ZoneManager could not answer (storage stall, restart), so keep acting on the lease while enough
        // time remains. An "Invalid" check also ends up here, because send() drops a reply without our token.
        // ZoneManager can hand an unexpired active lease to recovery once this zone's registration lapses,
        // and that takeover is therefore not noticed here. Refusing would fail placements on a brief lapse.
        if (current() && deadline_ - steady_clock::now() >= minimum)
            return proof_;
        return {};
    }
    if (reply.token != proof_.token ||
        !(renew ? reply.outcome == "Renewed" && set_expiry(reply.expiry)
                : reply.outcome == "Valid" && reply.expiry == proof_.expiry_ms)) {
        // No proof now, but the lease is only lost for good when ZoneManager names another holder or the
        // deadline passes. A failed call or a refusal while ZoneManager is briefly without this zone's entry
        // (storage stall, the entry being re-registered) used to poison the lease permanently, so every
        // player in the zone could then only leave through lifecycle recovery.
        if (reply.token > 0 && reply.token != proof_.token)
            valid_ = false;
        return {};
    }
    last_verified_ = now;
    if (!current() || deadline_ - steady_clock::now() < minimum)
        return {};
    return proof_;
}
bool OutboxLease::release() {
    if (!valid_.exchange(false))
        return false;
    std::lock_guard lock(mutex_);
    return client_->send("release", proof_).outcome == "Released";
}
OutboxLease::~OutboxLease() {
    try {
        release();
    } catch (...) {
    }
}
} // namespace seamless::zone
