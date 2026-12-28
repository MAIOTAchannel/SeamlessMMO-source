#include <seamless/gateway/progress_placement.hpp>
#include <seamless/gateway/progress_text.hpp>
#include <stdexcept>
namespace seamless::gateway {
namespace {
using S = RemotePlacementState;
bool text(std::string_view s) { return progress_nonblank(s, 128); }
bool zone_id(std::string_view id) {
  if (progress_guid(id))
    return true;
  if (id.size() != 32)
    return false;
  std::string d(id);
  for (auto at : {20, 16, 12, 8})
    d.insert(static_cast<std::size_t>(at), 1, '-');
  return progress_guid(d);
}
bool valid(const RemoteProgressConsumer &c) {
  return text(c.user_id) && progress_guid(c.auth_session_id) &&
         c.session_epoch > 0 && c.consumer_epoch > 0 &&
         progress_guid(c.consumer_claim_id) && text(c.gateway_instance_id) &&
         c.routing_owner_fencing_token > 0;
}
bool same_identity(const RemotePlacementAttempt &a,
                   const RemotePlacementAttempt &b) {
  const auto &x = a.placement, &y = b.placement;
  return x.consumer.user_id == y.consumer.user_id &&
         x.consumer.auth_session_id == y.consumer.auth_session_id &&
         x.consumer.session_epoch == y.consumer.session_epoch &&
         x.zone_id == y.zone_id && x.zone_name == y.zone_name &&
         a.zone_generation == b.zone_generation &&
         a.prepare_only == b.prepare_only;
}
} // namespace
ProgressPlacementBridge::ProgressPlacementBridge(
    std::function<std::string()> guid, unsigned limit)
    : limit_(limit), guid_(std::move(guid)) {
  if (!limit || limit > maximum_limit || !guid_)
    throw std::invalid_argument("placement capacity");
}
bool ProgressPlacementBridge::charged(S state) {
  // These wait on a Zone, not on Progress. Charging await_receipt would let Zones
  // that never send it use up the budget for every other Zone.
  return state != S::await_ready && state != S::active &&
         state != S::await_receipt;
}
bool ProgressPlacementBridge::transition(Entry &entry, S state) {
  if (charged(entry.state) != charged(state)) {
    if (charged(state)) {
      if (pending_ >= limit_)
        return false;
      ++pending_;
    } else
      --pending_;
  }
  entry.state = state;
  return true;
}
ProgressPlacementBridge::Entry *
ProgressPlacementBridge::match(const RemotePlacementAttempt &a) {
  auto it = entries_.find(a.placement.consumer.auth_session_id);
  return it != entries_.end() && same_identity(it->second.identity, a) &&
                 it->second.identity.placement.placement_id ==
                     a.placement.placement_id
             ? &it->second
             : nullptr;
}
void ProgressPlacementBridge::erase(Entry &entry) {
  if (charged(entry.state))
    --pending_;
  entries_.erase(entry.identity.placement.consumer.auth_session_id);
}
std::optional<RemotePlacementAttempt>
ProgressPlacementBridge::attempt(const RemoteProgressConsumer &consumer,
                                 std::string zone, std::int64_t generation,
                                 std::string name, bool prepare_only) {
  if (!valid(consumer) || !zone_id(zone) || generation <= 0 || !text(name))
    return {};
  RemotePlacementAttempt candidate{
      {consumer, {}, std::move(zone), std::move(name)},
      generation,
      0,
      -1,
      prepare_only,
      S::prepare};
  auto it = entries_.find(consumer.auth_session_id);
  if (it == entries_.end()) {
    if (pending_ >= limit_)
      return {};
    candidate.placement.placement_id = guid_();
    it = entries_.emplace(consumer.auth_session_id, Entry{candidate}).first;
    ++pending_;
  }
  auto &entry = it->second;
  if (!same_identity(entry.identity, candidate))
    return {};
  if (entry.state == S::active &&
      entry.identity.placement.consumer != consumer &&
      !transition(entry, S::prepare))
    return {};
  entry.identity.placement.consumer = consumer;
  if (entry.inflight || entry.queued || entry.state == S::await_ready ||
      entry.state == S::active || entry.state == S::await_receipt ||
      entry.state == S::recovery)
    return {};
  if (entry.identity.attempt_generation == INT64_MAX) {
    transition(entry, S::recovery);
    return {};
  }
  ++entry.identity.attempt_generation;
  entry.identity.operation = entry.state;
  return entry.identity;
}
bool ProgressPlacementBridge::begin(const RemotePlacementAttempt &a) {
  auto *e = match(a);
  if (!e || e->inflight || e->queued ||
      e->identity.attempt_generation != a.attempt_generation ||
      e->identity.placement.consumer != a.placement.consumer ||
      e->state != a.operation || inflight_ >= limit_)
    return false;
  if (!request(a))
    return false;
  e->inflight = true;
  e->active_generation = a.attempt_generation;
  ++inflight_;
  return true;
}
std::optional<PlacementRequest>
ProgressPlacementBridge::request(const RemotePlacementAttempt &a) const {
  PlacementRequest r;
  r.source = a.placement;
  switch (a.operation) {
  case S::prepare:
    r.operation = PlacementOperation::prepare;
    break;
  case S::activate:
    r.operation = PlacementOperation::activate;
    break;
  case S::cancel:
    r.operation = PlacementOperation::cancel;
    break;
  case S::close_zero:
    r.operation = PlacementOperation::close;
    r.sequence = 0;
    break;
  case S::close_normal:
    r.operation = PlacementOperation::close;
    r.sequence = a.final_sequence;
    break;
  default:
    return {};
  }
  return r;
}
bool ProgressPlacementBridge::complete(const RemotePlacementAttempt &a,
                                       std::string_view outcome) {
  auto *e = match(a);
  if (!e || !e->inflight || e->active_generation != a.attempt_generation)
    return false;
  e->inflight = false;
  e->queued = true;
  bool retry =
      outcome == "Busy" || outcome == "Unavailable" || outcome == "Canceled";
  switch (a.operation) {
  case S::prepare:
    if (outcome == "Ok")
      transition(*e, a.prepare_only ? S::cancel : S::activate);
    else if (!retry)
      transition(*e, S::recovery);
    break;
  case S::activate:
    if (outcome == "Ok")
      transition(*e, S::await_ready);
    else if (!retry)
      transition(*e, S::cancel);
    break;
  case S::cancel:
    if (outcome == "Ok")
      e->cleanup = true;
    else if (outcome != "Busy")
      transition(*e, S::recovery);
    break;
  case S::close_zero:
  case S::close_normal:
    if (outcome == "Ok")
      transition(*e, S::await_receipt);
    else if (!retry && !(a.operation == S::close_normal &&
                         outcome == "ConsumerSuperseded"))
      transition(*e, S::recovery);
    break;
  default:
    return false;
  }
  return true;
}
bool ProgressPlacementBridge::accept(const RemotePlacementAttempt &a) {
  auto *e = match(a);
  return e && a.operation == S::activate && e->state == S::await_ready &&
         e->queued && e->active_generation == a.attempt_generation &&
         e->identity.placement.consumer == a.placement.consumer;
}
void ProgressPlacementBridge::release(const RemotePlacementAttempt &a) {
  auto *e = match(a);
  if (!e || !e->queued || e->active_generation != a.attempt_generation)
    return;
  e->queued = false;
  --inflight_;
  if (e->cleanup)
    erase(*e);
}
bool ProgressPlacementBridge::ready(const RemotePlacementAttempt &a) {
  auto *e = match(a);
  return e && e->state == S::await_ready && transition(*e, S::active);
}
bool ProgressPlacementBridge::adopt_transferred_active(
    const RemoteProgressConsumer &consumer,
    const netpacket::packets::ZoneAdmissionCommitted2Packet &source,
    const netpacket::packets::ZoneAdmissionCommitted2Packet &destination) {
  auto matches = [&](const auto &p) {
    return p.protocol_version == 2 && text(p.session_id) &&
           p.user_id == consumer.user_id &&
           p.auth_session_id == consumer.auth_session_id &&
           p.session_epoch == consumer.session_epoch &&
           p.consumer_epoch == consumer.consumer_epoch &&
           p.consumer_claim_id == consumer.consumer_claim_id &&
           p.gateway_instance_id == consumer.gateway_instance_id &&
           p.routing_owner_fencing_token ==
               consumer.routing_owner_fencing_token &&
           progress_guid(p.placement_id) && zone_id(p.zone_id) &&
           text(p.zone_name) && p.zone_generation > 0 &&
           progress_guid(p.admission_attempt_id) &&
           ((p.admission_purpose == "Initial" && p.transfer_id.empty()) ||
            (p.admission_purpose == "Transfer" &&
             progress_guid(p.transfer_id)));
  };
  if (!valid(consumer) || !matches(source) || !matches(destination) ||
      destination.admission_purpose != "Transfer" ||
      source.session_id != destination.session_id ||
      source.placement_id == destination.placement_id)
    return false;
  auto found = entries_.find(consumer.auth_session_id);
  if (found == entries_.end())
    return false;
  auto &e = found->second;
  auto &identity = e.identity;
  if (e.state != S::active || e.inflight || e.queued || identity.prepare_only ||
      identity.placement.consumer != consumer ||
      identity.placement.placement_id != source.placement_id ||
      identity.placement.zone_id != source.zone_id ||
      identity.placement.zone_name != source.zone_name ||
      identity.zone_generation != source.zone_generation)
    return false;
  e = Entry{RemotePlacementAttempt{{consumer, destination.placement_id,
                                    destination.zone_id, destination.zone_name},
                                   destination.zone_generation,
                                   0,
                                   -1,
                                   false,
                                   S::active},
            S::active};
  return true;
}
std::optional<RemotePlacementAttempt>
ProgressPlacementBridge::close_zero(const RemotePlacementAttempt &a,
                                    const PlacementCleanupProof &proof) {
  auto *e = match(a);
  if (!e || !valid(a.placement.consumer) || e->inflight || e->queued ||
      (e->state != S::active && e->state != S::await_ready))
    return {};
  if (!transition(*e, proof.clean() ? S::close_zero : S::recovery))
    return {};
  e->identity.placement.consumer = a.placement.consumer;
  if (!proof.clean())
    return {};
  return attempt(a.placement.consumer, a.placement.zone_id, a.zone_generation,
                 a.placement.zone_name);
}
std::optional<RemotePlacementAttempt>
ProgressPlacementBridge::close_normal(const RemotePlacementAttempt &a,
                                      std::int64_t seq) {
  auto *e = match(a);
  if (seq < 0 || !e || !valid(a.placement.consumer) || e->inflight ||
      e->queued || e->state != S::active || !transition(*e, S::close_normal))
    return {};
  e->identity.final_sequence = seq;
  return attempt(a.placement.consumer, a.placement.zone_id, a.zone_generation,
                 a.placement.zone_name);
}
bool ProgressPlacementBridge::retire_zero(const RemotePlacementAttempt &a) {
  auto *e = match(a);
  if (!e || e->state != S::await_receipt || e->inflight || e->queued)
    return false;
  erase(*e);
  return true;
}
bool ProgressPlacementBridge::forget(std::string_view auth,
                                     std::string_view placement) {
  auto it = entries_.find(std::string(auth));
  if (it == entries_.end() ||
      it->second.identity.placement.placement_id != placement)
    return true;
  if (it->second.inflight || it->second.queued)
    return false;
  erase(it->second);
  return true;
}
std::shared_ptr<RetiredPlacementProof>
ProgressPlacementBridge::retire_normal(const RemotePlacementAttempt &a,
                                       std::int64_t seq, std::string receipt) {
  auto *e = match(a);
  if (!e || a.operation != S::close_normal || seq < 0 ||
      !progress_guid(receipt) || e->identity.final_sequence != seq ||
      !retire_zero(a))
    return {};
  auto token = guid_();
  if (!receipts_->emplace(a.placement.placement_id, token).second)
    throw std::logic_error("placement retirement proof already issued");
  return std::shared_ptr<RetiredPlacementProof>(new RetiredPlacementProof(
      receipts_, std::move(token), a, seq, std::move(receipt)));
}
RetiredPlacementProof::RetiredPlacementProof(
    const std::shared_ptr<Tokens> &tokens, std::string token,
    RemotePlacementAttempt attempt, std::int64_t sequence, std::string receipt)
    : tokens_(tokens), token_(std::move(token)),
      close_attempt(std::move(attempt)), final_sequence(sequence),
      receipt_id(std::move(receipt)) {}
bool RetiredPlacementProof::current() const {
  auto tokens = tokens_.lock();
  if (!tokens)
    return false;
  auto it = tokens->find(close_attempt.placement.placement_id);
  return it != tokens->end() && it->second == token_;
}
void RetiredPlacementProof::dispose() {
  if (auto tokens = tokens_.lock()) {
    auto it = tokens->find(close_attempt.placement.placement_id);
    if (it != tokens->end() && it->second == token_)
      tokens->erase(it);
  }
  tokens_.reset();
}
std::optional<S> ProgressPlacementBridge::state(std::string_view id) const {
  auto it = entries_.find(std::string(id));
  return it == entries_.end() ? std::nullopt : std::optional{it->second.state};
}
} // namespace seamless::gateway
