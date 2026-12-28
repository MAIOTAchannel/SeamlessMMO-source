#include "test_peer.hpp"
#include <seamless/common/auth_token.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/common/http.hpp>
#include <seamless/gateway/drain.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/metrics.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/progress_placement.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_completed_event.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/recovery_lifecycle.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/transfer_runtime.hpp>
#include <boost/json.hpp>
#include <atomic>
#include <format>
#include <gtest/gtest.h>
#include <mutex>
#include <thread>

namespace seamless::gateway {
namespace {
using seamless::test_support::test_peer;
using namespace transfer_wire;
using namespace std::chrono_literals;
using Phase = HostTransferPhase;
using Kind = gameshared::OrchestrationKind;

std::string guid(int n) { return std::format("00000000-0000-0000-0000-{:012x}", n); }

struct ManualClock : Clock {
    common::AuthTime now{std::chrono::seconds{1700000000}};
    std::chrono::steady_clock::time_point ticks{1s};
    common::AuthTime utc() const override { return now; }
    std::chrono::steady_clock::time_point monotonic() const override { return ticks; }
};

struct Wire : SendPort {
    std::vector<std::pair<PeerKey, std::vector<std::uint8_t>>> frames;
    std::function<void(PeerKey,unsigned)> count_send;
    bool enqueue(PeerKey peer, lnl::View data, unsigned channel, lnl::DeliveryMethod) override {
        if (count_send) count_send(peer,channel);
        frames.emplace_back(peer, std::vector<std::uint8_t>(data.begin(), data.end()));
        return true;
    }
    void flush() override {}
    template<class Packet> std::vector<Packet> packets(PeerKey peer) const {
        std::vector<Packet> result;
        netpacket::NetPacketProcessor decoder;
        decoder.subscribe<Packet>([&](const Packet &p) { result.push_back(p); });
        for (const auto &[target, bytes] : frames)
            if (target == peer) {
                netpacket::NetDataReader reader(bytes);
                decoder.read_all_packets(reader);
            }
        return result;
    }
};

// The real Gateway runs with an in-memory owner store and a local Progress HTTP fixture.
// The test Zone peers acknowledge real packets, and only their delivery and switch HTTP
// completion are under test control. The fixture records the exact placement each Close targets.
class TransferDisconnectLifecycle : public testing::Test {
protected:
    struct Row { RemoteProgressConsumer consumer; std::string state; };
    std::mutex rows_mutex;
    std::map<std::string, Row> rows;
    std::map<std::string, int> auth_epochs;
    common::HttpServer service;
    ManualClock clock;
    Wire wire;
    std::unique_ptr<GatewayMetrics> metrics;
    std::unique_ptr<Ports> host;
    std::shared_ptr<GatewaySession> session;
    std::shared_ptr<ZoneConnection> source, dest;
    ActiveAdmissionSnapshot initial;
    std::shared_ptr<RemoteTransfer> transfer;
    std::deque<std::pair<PlacementRequest, std::function<void(PlacementResponse)>>> calls;
    int consumer_epoch{};
    std::atomic<int> close_requests{};

    Ports &p() { return *host; }
    virtual int placement_capacity() const { return 2; }
    virtual int zone_capacity() const { return 2; }
    virtual void register_more() {}
    void SetUp() override {
        using namespace boost::json;
        service.route(common::http::verb::post, "/api/progress/normal/session",
            [&](const auto &request, const auto &) {
                auto body = parse(request.body()).as_object();
                std::string auth(body.at("AuthSessionId").as_string());
                std::lock_guard lock(rows_mutex);
                auto epoch = auth_epochs.try_emplace(auth, static_cast<int>(auth_epochs.size()) + 1).first->second;
                return common::response(common::http::status::ok, serialize(object{
                    {"Outcome","Ok"}, {"SessionEpoch",epoch}, {"ConsumerEpoch",++consumer_epoch},
                    {"CommandEpoch",1}, {"NextSequence",1}, {"CatalogVersion",1},
                    {"CatalogFingerprint","catalog"}, {"Player",object{
                        {"UserId",body.at("UserId")}, {"CatalogVersion",1}, {"CatalogFingerprint","catalog"},
                        {"ProgressRevision",1}, {"Status",object{{"Level",1}}}}}}));
            });
        service.route(common::http::verb::post, "/api/progress/placements/close",
            [&](const auto &request, const auto &) {
                auto body = parse(request.body()).as_object();
                const auto &placement = body.at("Placement").as_object();
                std::string id(placement.at("PlacementId").as_string());
                RemoteProgressConsumer consumer{
                    std::string(placement.at("UserId").as_string()),
                    std::string(placement.at("AuthSessionId").as_string()),
                    placement.at("SessionEpoch").as_int64(), placement.at("ConsumerEpoch").as_int64(),
                    std::string(placement.at("ConsumerClaimId").as_string()),
                    std::string(placement.at("GatewayInstanceId").as_string()),
                    placement.at("RoutingOwnerFencingToken").as_int64()};
                std::lock_guard lock(rows_mutex);
                ++close_requests;
                auto it = rows.find(id);
                bool current = it != rows.end() && it->second.state == "Active" && it->second.consumer == consumer;
                if (current)
                    it->second.state = "Closed";
                return common::response(common::http::status::ok, serialize(object{
                    {"Outcome",current ? "Ok" : "InvalidPlacement"}, {"PlacementId",id}}), "application/json");
            });
        Options options;
        options.max_placements = placement_capacity();
        options.max_zones = zone_capacity();
        options.gateway_id = "gateway-a";
        options.auth_secret = "unit-test-auth";
        options.progress_address = "http://127.0.0.1:" + std::to_string(service.start());
        options.progress_secret = "unit-test-progress";
        options.handoff_secret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
        options.client_queue_timeout = options.coordinator_queue_timeout = 1s;
        options.request_timeout = 3s;
        host = std::make_unique<Ports>(wire, options, &clock);
        register_gameshared(p());
        register_stores(p());
        register_session(p());
        register_placement(p());
        register_progress(p());
        register_admissions(p());
        register_more();
        p().start();
        p().disconnect = [](PeerKey) { return true; };
        p().peer_is_connected = [](PeerKey) { return true; };
        p().reliable_queue = [](PeerKey, unsigned, bool) { return 0u; };
        ASSERT_TRUE(p().transfer);
        register_transfer_receivers(p());
        p().transfer->skills = std::make_unique<TransferSkillCoordinator>(
            p(), *gameshared::TransferSkillCatalogSnapshot::create({}), p().transfer->key, 4);
        p().transfer->submit = [&](const auto &request, std::stop_token, auto, auto done) {
            calls.emplace_back(request, std::move(done));
        };
        source = zone(1, "source");
        dest = zone(2, "dest");
        ASSERT_NO_FATAL_FAILURE(admit(guid(20), 3, session, initial));
    }
    void TearDown() override {
        if (host) host->stop();
        service.stop();
        service.wait_for_handlers();
    }
    std::shared_ptr<ZoneConnection> zone(int n, std::string name) {
        auto z = std::make_shared<ZoneConnection>();
        z->zone_id = n;
        z->zone_manager_id = guid(n);
        z->zone_name = std::move(name);
        z->zone_generation = 1;
        z->host_generation = static_cast<std::int64_t>(p().state.generation);
        z->connection_attempt = 1;
        z->registration_reference[0] = std::byte{1};
        z->peer = {SocketSide::zone,test_peer(n),1};
        p().state.zones.publish_registration({"localhost",static_cast<std::uint16_t>(7050+n)}, z);
        z->registration_is_current = true;
        return z;
    }
    template<class Check> void drain_progress(Check done) {
        const auto deadline = std::chrono::steady_clock::now() + 3s;
        do {
            p().run(Stage::remote_progress);
            pump_normal_replacements(p());
            if (done()) return;
            std::this_thread::sleep_for(1ms);
        } while (std::chrono::steady_clock::now() < deadline);
        FAIL() << "Progress completion did not arrive";
    }
    void admit(const std::string &auth, int peer, std::shared_ptr<GatewaySession> &s, ActiveAdmissionSnapshot &a,
               std::string user="alice") {
        s = std::make_shared<GatewaySession>();
        s->session_id = auth;
        s->user_id = std::move(user);
        s->client_peer = {SocketSide::client,test_peer(peer),1};
        ASSERT_TRUE(try_begin_hello(p(), s, {s->user_id,auth,"Alice"}, 1, "catalog"));
        ASSERT_NO_FATAL_FAILURE(drain_progress([&] { return s->remote_progress_consumer != nullptr; }));
        const auto &c = *s->remote_progress_consumer;
        s->zone_peer = source->peer;
        s->current_zone_id = source->zone_id;
        s->current_zone_name = source->zone_name;
        s->current_zone_manager_id = source->zone_manager_id;
        p().state.sessions.publish_session(s);
        auto &bridge = progress_placements(p());
        auto placement = bridge.attempt(c, source->zone_manager_id, source->zone_generation, source->zone_name);
        ASSERT_TRUE(placement && bridge.begin(*placement) && bridge.complete(*placement,"Ok"));
        bridge.release(*placement);
        placement = bridge.attempt(c, source->zone_manager_id, source->zone_generation, source->zone_name);
        ASSERT_TRUE(placement && bridge.begin(*placement) && bridge.complete(*placement,"Ok") && bridge.accept(*placement));
        bridge.release(*placement);
        ASSERT_TRUE(bridge.ready(*placement));
        a = {s->session_id,c.user_id,c.auth_session_id,c.session_epoch,c.consumer_epoch,c.consumer_claim_id,
            c.gateway_instance_id,c.routing_owner_fencing_token,placement->placement.placement_id,source->zone_manager_id,
            source->zone_name,source->zone_generation,guid(31),"Initial","",source->peer};
        ASSERT_TRUE(reserve_transfer_destination(p(),a,*source));
        ASSERT_TRUE(activate_transfer_destination(p(),a,*source));
        std::lock_guard lock(rows_mutex);
        rows.emplace(a.placement_id, Row{c,"Active"});
    }
    template<class Packet> void receive(PeerKey peer, const Packet &packet) {
        netpacket::NetDataWriter writer;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer,packet));
        ASSERT_EQ(p().receive({peer,1,lnl::DeliveryMethod::reliable_ordered},writer.bytes()),netpacket::ReadResult::ok);
    }
    std::string state(const std::string &placement) {
        std::lock_guard lock(rows_mutex);
        return rows.at(placement).state;
    }
    void begin() {
        PendingJoin join{};
        join.session_reference = session;
        ASSERT_TRUE(try_begin_remote_transfer(p(),*session,join,*dest));
        transfer = p().transfer->sessions.get(session->session_id);
        ASSERT_TRUE(transfer);
        EXPECT_EQ(transfer->phase,Phase::PrepareInFlight);
    }
    const auto &destination() { return transfer->placement.identity.destination; }
    void reply(PlacementOperation operation, std::string outcome = "Ok") {
        ASSERT_FALSE(calls.empty());
        auto [req, done] = std::move(calls.front());
        calls.pop_front();
        ASSERT_EQ(req.operation,operation);
        const auto id = operation == PlacementOperation::switch_zone ? req.destination.placement_id : req.source.placement_id;
        EXPECT_EQ(id,destination().placement_id);
        if (outcome == "Ok") {
            std::lock_guard lock(rows_mutex);
            switch (operation) {
            case PlacementOperation::prepare:
                EXPECT_EQ(req.source.consumer,transfer->placement.consumer);
                rows.emplace(id,Row{req.source.consumer,"Prepared"});
                break;
            case PlacementOperation::cancel:
                ASSERT_EQ(rows.at(id).state,"Prepared");
                rows.at(id).state = "Closed";
                break;
            case PlacementOperation::switch_zone:
                ASSERT_EQ(rows.at(req.source.placement_id).state,"Active");
                ASSERT_EQ(rows.at(id).state,"Prepared");
                ASSERT_EQ(rows.at(id).consumer,req.destination.consumer);
                rows.at(req.source.placement_id).state = "Closed";
                rows.at(id).state = "Active";
                break;
            default: FAIL() << "Unexpected placement request";
            }
        }
        done({outcome,id,{}});
        pump_transfers(p());
    }
    void begin_drain() {
        ASSERT_EQ(transfer->phase,Phase::HandoffSent);
        auto sent = wire.packets<ZoneTransferSkillHandoff2Packet>(dest->peer);
        ASSERT_FALSE(sent.empty());
        ZoneInitialAdmissionResult2Packet ready;
        ready.protocol_version = 2;
        fields(ready) = fields(destination());
        ready.outcome = "Ready";
        ASSERT_TRUE(try_handle_transfer_ready(p(),dest->peer,ready));
        ZoneTransferSkillHandoffAck2Packet ack;
        ack.protocol_version = 2;
        ack.transfer_id = transfer->placement.identity.transfer_id;
        ack.handoff_id = transfer->placement.identity.handoff_id;
        ack.payload_hash = sent.back().payload_hash;
        ack.payload_base64 = sent.back().payload_base64;
        ack.acknowledgement = ack.payload_base64 + "." + ack.payload_hash;
        receive(dest->peer,ack);
        pump_transfers(p());
        ASSERT_EQ(transfer->phase,Phase::DrainBegun);
        ASSERT_FALSE(wire.packets<ZoneTransferDrainBegin2Packet>(source->peer).empty());
    }
    void finish_drain() {
        ZoneTransferDrainReady2Packet drained;
        populate(drained,transfer->placement.identity,transfer->placement.payload_hash);
        drained.final_event_sequence = 7;
        drained.mac = gameshared::sign_orchestration(read(drained,Kind::drain_ready),p().transfer->key).value();
        receive(source->peer,drained);
        ASSERT_EQ(transfer->phase,Phase::SwitchInFlight);
    }
    void handoff() {
        ASSERT_NO_FATAL_FAILURE(begin_drain());
        finish_drain();
    }
    void activate() {
        auto sent = wire.packets<ZoneTransferCommit2Packet>(dest->peer);
        ASSERT_FALSE(sent.empty());
        ZoneTransferActivated2Packet packet;
        populate(packet,transfer->placement.identity,sent.back().handoff_payload_hash);
        packet.final_event_sequence = sent.back().final_event_sequence;
        packet.switch_input_hash = sent.back().switch_input_hash;
        packet.activation_receipt_id = guid(40);
        packet.mac = gameshared::sign_orchestration(read(packet,Kind::activated),p().transfer->key).value();
        receive(dest->peer,packet);
        receive(dest->peer,packet);
        ASSERT_TRUE(transfer->activated);
        ASSERT_EQ(transfer->phase,Phase::Activated);
    }
    void visit() {
        const auto &d = destination();
        CompletedZoneEvent proof;
        proof.registration = dest;
        proof.current = [] { return true; };
        auto &event = proof.envelope;
        event.kind = gameshared::ZoneProgressEventKind::zone_visited;
        event.transfer_id = event.event_id = d.transfer_id;
        event.user_id = d.user_id;
        event.session_epoch = d.session_epoch;
        event.event_sequence = 1;
        event.placement_id = d.placement_id;
        event.zone_id = d.zone_id;
        auto bytes = gameshared::encode_zone_progress_event(event);
        ASSERT_TRUE(bytes);
        auto &req = proof.request;
        req.attempt_id = guid(41);
        req.placement_id = event.placement_id;
        req.zone_id = event.zone_id;
        req.user_id = event.user_id;
        req.session_epoch = event.session_epoch;
        req.mode = "Active";
        req.runtime_generation = d.zone_generation;
        req.fencing_token = 4;
        req.expires_unix_milliseconds = std::chrono::duration_cast<std::chrono::milliseconds>(
            (clock.now + 1min).time_since_epoch()).count();
        req.saved_bytes.assign(bytes->begin(),bytes->end());
        auto &ack = proof.ack;
        ack.protocol_version = 2;
        ack.attempt_id = req.attempt_id;
        ack.runtime_generation = req.runtime_generation;
        ack.fencing_token = req.fencing_token;
        ack.placement_id = req.placement_id;
        ack.event_id = event.event_id;
        ack.event_sequence = event.event_sequence;
        ack.event_kind = "ZoneVisited";
        ack.saved_bytes_sha256 = proof.hash = saved_event_sha256(*bytes).value();
        ack.recorded = true;
        ack.outcome = "Ok";
        const auto player = decode_player_snapshot(session->remote_progress_snapshot->fields);
        proof.response_json = boost::json::serialize(boost::json::object{
            {"Outcome","Ok"},{"Recorded",true},{"EventId",event.event_id},
            {"ProgressRevision",1},{"ChangedDomains",boost::json::array{"Quest"}},{"Player",player.fields},{"Message",""}});
        auto consume = [&](const auto &value) { return try_accept_transfer_visit_durable(p(),value); };
        ASSERT_TRUE(try_validate_completed_transfer_event(p(),proof,consume));
        EXPECT_FALSE(try_validate_completed_transfer_event(p(),proof,consume));
        pump_transfers(p());
        ASSERT_EQ(transfer->phase,Phase::RetireSent);
    }
    void retire_source() {
        auto sent = wire.packets<ZoneSourceRetire2Packet>(source->peer);
        ASSERT_FALSE(sent.empty());
        ZoneSourceRetireReceipt2Packet receipt;
        receipt.protocol_version = 2;
        fields(receipt) = fields(sent.back());
        receipt.retirement_id = sent.back().retirement_id;
        receipt.retirement_reason = sent.back().retirement_reason;
        receipt.final_event_sequence = sent.back().final_event_sequence;
        receipt.receipt_id = guid(42);
        ASSERT_TRUE(try_handle_transfer_source_retire_receipt(p(),source->peer,receipt));
        EXPECT_TRUE(try_handle_transfer_source_retire_receipt(p(),source->peer,receipt));
        pump_transfers(p());
        ASSERT_EQ(transfer->phase,Phase::ConfirmingRetirement);
    }
    void applied() {
        auto sent = wire.packets<ZoneSourceRetireConfirm2Packet>(source->peer);
        ASSERT_FALSE(sent.empty());
        ZoneTransferRetirementApplied2Packet packet;
        populate(packet,transfer->placement.identity,transfer->placement.payload_hash);
        packet.final_event_sequence = sent.back().final_event_sequence;
        packet.retirement_id = sent.back().retirement_id;
        packet.source_retire_receipt_id = sent.back().receipt_id;
        packet.applied_id = guid(43);
        packet.mac = gameshared::sign_orchestration(read(packet,Kind::retirement_applied),p().transfer->key).value();
        receive(source->peer,packet);
        receive(source->peer,packet);
        EXPECT_FALSE(has_dedicated_remote_transfer_obligation(p(),*session));
        EXPECT_EQ(wire.packets<ZoneTransferRetirementAppliedReceipt2Packet>(source->peer).size(),2u);
    }
    void disconnect_client() {
        remove_peer(p(),session->client_peer);
        EXPECT_EQ(p().state.sessions.find_by_client(session->client_peer),nullptr);
        EXPECT_TRUE(is_normal_disconnect_pending(p(),*session));
        pump_normal_disconnects(p());
    }
    void elapsed(std::chrono::seconds duration) {
        while (duration > 0s) {
            auto step = std::min(10s,duration);
            clock.now += step;
            clock.ticks += step;
            duration -= step;
            p().run(Stage::lease_renewal);
            pump_normal_disconnects(p());
            pump_transfers(p());
        }
    }
    void assert_no_close() {
        EXPECT_FALSE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
        EXPECT_TRUE(wire.packets<ZoneNormalCloseBegin2Packet>(source->peer).empty());
        EXPECT_TRUE(wire.packets<ZoneNormalCloseBegin2Packet>(dest->peer).empty());
    }
    void hello(const std::string &auth, int id) {
        auto token = common::issue_auth_token(common::AuthTokenVersion::v3,"alice","Alice",auth,clock.now,1h,p().config.auth_secret);
        ASSERT_TRUE(token);
        const PeerKey peer{SocketSide::client,test_peer(id),1};
        SessionHello2Packet request;
        request.protocol_version = 2;
        request.user_id = "alice";
        request.auth_token = *token;
        request.initial_zone_name = "source";
        receive(peer,request);
        auto rejected = wire.packets<SessionRejectedPacket>(peer);
        ASSERT_EQ(rejected.size(),1u);
        EXPECT_EQ(rejected.back().reason,"SessionRetiring");
    }
    ZoneNormalCloseReady2Packet old_close{};
    void close_on(const ZoneConnection &zone, const std::string &placement) {
        pump_normal_disconnects(p());
        pump_normal_replacements(p());
        auto sent = wire.packets<ZoneNormalCloseBegin2Packet>(zone.peer);
        ASSERT_EQ(sent.size(),1u);
        ASSERT_EQ(sent.back().placement_id,placement);
        auto identify = [&]<class Packet>(Packet &pkt) {
            pkt.protocol_version = 2;
            fields(pkt) = fields(sent.back());
            pkt.retirement_id = sent.back().retirement_id;
            pkt.final_event_sequence = 1;
            if constexpr (requires { pkt.retirement_reason; }) pkt.retirement_reason = "Close";
        };
        identify(old_close);
        ASSERT_TRUE(handle_normal_close_ready(p(),zone.peer,old_close));
        ASSERT_NO_FATAL_FAILURE(drain_progress([&] {
            auto packets = wire.packets<ZoneSourceRetire2Packet>(zone.peer);
            return std::ranges::any_of(packets,[&](const auto &x) { return x.retirement_id == old_close.retirement_id; });
        }));
        EXPECT_EQ(state(placement),"Closed");
        ZoneSourceRetireReceipt2Packet receipt;
        identify(receipt);
        receipt.receipt_id = guid(50);
        ASSERT_TRUE(handle_normal_retire_receipt(p(),zone.peer,receipt));
        pump_normal_replacements(p());
        ZoneNormalRetirementApplied2Packet packet;
        identify(packet);
        packet.source_retire_receipt_id = receipt.receipt_id;
        packet.applied_id = guid(51);
        ASSERT_TRUE(handle_normal_retire_applied(p(),zone.peer,packet));
        pump_normal_disconnects(p());
        EXPECT_FALSE(admission_ledger(p())->active.get(placement));
        EXPECT_FALSE(is_normal_disconnect_user_pending(p(),session->user_id));
        EXPECT_EQ(close_requests.load(),1);
        EXPECT_FALSE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
    }
};

TEST_F(TransferDisconnectLifecycle, PrepareInFlightCancelsDestinationAndClosesSource) {
    ASSERT_NO_FATAL_FAILURE(begin());
    disconnect_client();
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_EQ(transfer->phase,Phase::CancelInFlight);
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::cancel));
    EXPECT_FALSE(has_dedicated_remote_transfer_obligation(p(),*session));
    EXPECT_EQ(state(destination().placement_id),"Closed");
    close_on(*source,initial.placement_id);
}

TEST_F(TransferDisconnectLifecycle, PrepareRetryResolvesBeforeCancelingAndClosingSource) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare,"Busy"));
    ASSERT_EQ(transfer->phase,Phase::PrepareRetry);
    disconnect_client();
    elapsed(1s);
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_EQ(transfer->phase,Phase::CancelInFlight);
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::cancel));
    EXPECT_EQ(state(destination().placement_id),"Closed");
    close_on(*source,initial.placement_id);
}

TEST_F(TransferDisconnectLifecycle, HandoffCancellationRetriesBeforeClosingSource) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_EQ(transfer->phase,Phase::HandoffSent);
    disconnect_client();
    pump_transfers(p());
    ASSERT_FALSE(wire.packets<ZoneInitialAdmissionCancel2Packet>(dest->peer).empty());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::cancel,"Unavailable"));
    ASSERT_EQ(transfer->phase,Phase::CancelRetry);
    elapsed(1s);
    ASSERT_EQ(transfer->phase,Phase::CancelInFlight);
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::cancel));
    EXPECT_FALSE(has_dedicated_remote_transfer_obligation(p(),*session));
    EXPECT_EQ(state(destination().placement_id),"Closed");
    close_on(*source,initial.placement_id);
}

TEST_F(TransferDisconnectLifecycle, OrdinaryDisconnectStillTimesOutAfterThirtySecondsWithoutZone) {
    source->registration_is_current = false;
    disconnect_client();
    elapsed(29s);
    assert_no_close();
    elapsed(1s);
    EXPECT_TRUE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
    EXPECT_EQ(close_requests.load(),0);
}

TEST_F(TransferDisconnectLifecycle, ReportsDisconnectedTransferWaitUntilApplied) {
    metrics = std::make_unique<GatewayMetrics>();
    p().metrics = metrics.get();
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_NO_FATAL_FAILURE(handoff());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone));
    ASSERT_NO_FATAL_FAILURE(activate());
    ASSERT_NO_FATAL_FAILURE(visit());
    ASSERT_NO_FATAL_FAILURE(retire_source());

    const auto contains = [](std::string_view value, std::string_view fragment) {
        return value.find(fragment) != value.npos;
    };
    const auto gauge = [&](int count) {
        return contains(metrics->render(), "\ngateway_disconnected_transfer_waits_over_60s " + std::to_string(count) + "\n");
    };
    testing::internal::CaptureStderr();
    elapsed(61s);
    EXPECT_TRUE(gauge(0));
    disconnect_client();
    elapsed(60s);
    EXPECT_TRUE(gauge(0));
    EXPECT_FALSE(contains(testing::internal::GetCapturedStderr(), "Disconnected transfer still pending"));

    testing::internal::CaptureStderr();
    elapsed(1s);
    EXPECT_TRUE(gauge(1));
    EXPECT_TRUE(contains(testing::internal::GetCapturedStderr(),
        "Disconnected transfer still pending: user=alice sourcePlacement=" + initial.placement_id +
        " destinationPlacement=" + destination().placement_id + " phase=ConfirmingRetirement elapsedSeconds=61"));

    testing::internal::CaptureStderr();
    elapsed(59s);
    EXPECT_TRUE(gauge(1));
    EXPECT_FALSE(contains(testing::internal::GetCapturedStderr(), "Disconnected transfer still pending"));

    testing::internal::CaptureStderr();
    elapsed(1s);
    EXPECT_TRUE(contains(testing::internal::GetCapturedStderr(), "phase=ConfirmingRetirement elapsedSeconds=121"));
    ASSERT_NO_FATAL_FAILURE(applied());
    pump_transfers(p());
    EXPECT_TRUE(gauge(0));
    close_on(*dest,destination().placement_id);
}

TEST_F(TransferDisconnectLifecycle, ClosesDestinationWhenDisconnectPrecedesDrainReady) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_NO_FATAL_FAILURE(begin_drain());
    disconnect_client();
    elapsed(31s);
    assert_no_close();
    ASSERT_NO_FATAL_FAILURE(finish_drain());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone));
    ASSERT_NO_FATAL_FAILURE(activate());
    ASSERT_NO_FATAL_FAILURE(visit());
    ASSERT_NO_FATAL_FAILURE(retire_source());
    ASSERT_NO_FATAL_FAILURE(applied());
    close_on(*dest,destination().placement_id);
}

TEST_F(TransferDisconnectLifecycle, ClosesSourceWhenDisconnectFollowsCancellation) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    abort_transfer(p(),transfer);
    pump_transfers(p());
    ASSERT_EQ(transfer->phase,Phase::CancelInFlight);
    disconnect_client();
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::cancel));
    EXPECT_EQ(state(destination().placement_id),"Closed");
    close_on(*source,initial.placement_id);
}

TEST_F(TransferDisconnectLifecycle, ThirtySecondRetirementDeadlineStartsAfterApplied) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_NO_FATAL_FAILURE(handoff());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone));
    ASSERT_NO_FATAL_FAILURE(activate());
    ASSERT_NO_FATAL_FAILURE(visit());
    ASSERT_NO_FATAL_FAILURE(retire_source());
    disconnect_client();
    elapsed(59s);
    assert_no_close();
    ASSERT_NO_FATAL_FAILURE(applied());
    dest->registration_is_current = false;
    pump_normal_disconnects(p());
    elapsed(29s);
    assert_no_close();
    elapsed(1s);
    EXPECT_TRUE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
    EXPECT_EQ(state(destination().placement_id),"Active");
    EXPECT_EQ(close_requests.load(),0);
}

class DisconnectBurst : public TransferDisconnectLifecycle {
    int placement_capacity() const override { return 400; }
};

TEST_F(DisconnectBurst, CompletesQueuedLogoutsAndFallsBackOnlyForStalledZoneReply) {
    constexpr int count=128;
    std::vector<std::shared_ptr<GatewaySession>> users{session};
    std::vector<ActiveAdmissionSnapshot> snapshots{initial};
    for (int i=1;i<count;++i) {
        std::shared_ptr<GatewaySession> next;
        ActiveAdmissionSnapshot snapshot;
        ASSERT_NO_FATAL_FAILURE(admit(guid(100+i),100+i,next,snapshot,"burst-"+std::to_string(i)));
        users.push_back(std::move(next));
        snapshots.push_back(std::move(snapshot));
    }
    for (const auto &user:users) remove_peer(p(),user->client_peer);
    ASSERT_EQ(normal_disconnects_in_progress(p()),count);

    unsigned depth=59, peak=0, completed=0;
    p().reliable_queue=[&](PeerKey peer,unsigned channel,bool ordered) {
        EXPECT_EQ(peer,source->peer);
        EXPECT_EQ(channel,1u);
        EXPECT_TRUE(ordered);
        return depth;
    };
    wire.count_send=[&](PeerKey peer,unsigned channel) {
        if (peer==source->peer && channel==1) peak=std::max(peak,++depth);
    };
    auto identify=[]<class Packet>(const auto &from) {
        Packet packet;
        packet.protocol_version=2;
        fields(packet)=fields(from);
        packet.retirement_id=from.retirement_id;
        packet.final_event_sequence=1;
        if constexpr (requires {packet.retirement_reason;}) packet.retirement_reason="Close";
        return packet;
    };
    bool queued_past_deadline=false, progressed_past_deadline=false;
    // users[1] answers late: each step takes under 30 s, the whole retirement takes longer.
    std::optional<ZoneNormalCloseBegin2Packet> slow_begin;
    std::optional<ZoneSourceRetire2Packet> slow_retire;
    int closing=0;
    auto ready=[&](const ZoneNormalCloseBegin2Packet &begin) {
        ++closing;
        return handle_normal_close_ready(p(),source->peer,identify.template operator()<ZoneNormalCloseReady2Packet>(begin));
    };
    auto retired=[&](const ZoneSourceRetire2Packet &retire) {
        auto receipt=identify.template operator()<ZoneSourceRetireReceipt2Packet>(retire);
        receipt.receipt_id=guid(500);
        return handle_normal_retire_receipt(p(),source->peer,receipt);
    };
    for (int tick=0;tick<250 && completed<count-1;++tick) {
        depth=59; // Other traffic already occupies most of channel 1.
        wire.frames.clear();
        p().run(Stage::remote_progress);
        pump_normal_replacements(p());
        pump_normal_disconnects(p());
        const auto begins=wire.packets<ZoneNormalCloseBegin2Packet>(source->peer);
        const auto retires=wire.packets<ZoneSourceRetire2Packet>(source->peer);
        const auto confirms=wire.packets<ZoneSourceRetireConfirm2Packet>(source->peer);
        EXPECT_LE(begins.size(),4u);
        for (const auto &begin:begins) {
            if (begin.user_id==users[0]->user_id) continue; // Silent Zone for one placement.
            if (begin.user_id==users[1]->user_id) {slow_begin=begin;continue;}
            ASSERT_TRUE(ready(begin));
            if (tick>=15) queued_past_deadline=true;
        }
        if (tick==12) {
            ASSERT_TRUE(slow_begin);
            ASSERT_TRUE(ready(*slow_begin));
        }
        for (const auto &retire:retires) {
            if (retire.user_id==users[1]->user_id) slow_retire=retire;
            else ASSERT_TRUE(retired(retire));
        }
        if (tick>=22 && slow_retire && !progressed_past_deadline) {
            ASSERT_TRUE(retired(*slow_retire));
            progressed_past_deadline=true;
        }
        // The clock is virtual but Progress HTTP is real, so let the Close requests arrive before advancing.
        for (int wait=0;close_requests.load()<closing && wait<3000;++wait) std::this_thread::sleep_for(1ms);
        // Model ACKs draining the outgoing queue before the Zone sends Applied.
        depth=0;
        for (const auto &confirm:confirms) {
            auto applied=identify.template operator()<ZoneNormalRetirementApplied2Packet>(confirm);
            applied.source_retire_receipt_id=guid(500);
            applied.applied_id=guid(501);
            ASSERT_TRUE(handle_normal_retire_applied(p(),source->peer,applied));
            ++completed;
        }
        for (std::size_t i=1;i<users.size();++i)
            ASSERT_FALSE(is_normal_disconnect_handed_to_recovery(p(),users[i]->user_id)) << users[i]->user_id;
        clock.ticks+=2s;
        clock.now+=2s;
        std::this_thread::sleep_for(2ms);
    }
    pump_normal_disconnects(p());
    EXPECT_LT(peak,64u);
    EXPECT_TRUE(queued_past_deadline);
    EXPECT_TRUE(progressed_past_deadline);
    EXPECT_EQ(completed,count-1);
    EXPECT_EQ(close_requests.load(),count-1);
    EXPECT_TRUE(is_normal_disconnect_handed_to_recovery(p(),users[0]->user_id));
    EXPECT_EQ(state(initial.placement_id),"Active");
    EXPECT_EQ(normal_disconnects_in_progress(p()),0u);
    for (std::size_t i=1;i<snapshots.size();++i)
        EXPECT_EQ(state(snapshots[i].placement_id),"Closed");

    // The handoff must not reject the Zone's late answer, or the user could never log in here again.
    depth=0;
    ASSERT_TRUE(has_active_replacement(p(),users[0]->user_id));
    wire.frames.clear();
    clock.ticks+=2s;
    pump_normal_replacements(p());
    const auto begins=wire.packets<ZoneNormalCloseBegin2Packet>(source->peer);
    ASSERT_EQ(begins.size(),1u);
    ASSERT_TRUE(handle_normal_close_ready(p(),source->peer,
        identify.template operator()<ZoneNormalCloseReady2Packet>(begins[0])));
    ASSERT_NO_FATAL_FAILURE(drain_progress([&] {return !wire.packets<ZoneSourceRetire2Packet>(source->peer).empty();}));
    auto receipt=identify.template operator()<ZoneSourceRetireReceipt2Packet>(begins[0]);
    receipt.receipt_id=guid(500);
    ASSERT_TRUE(handle_normal_retire_receipt(p(),source->peer,receipt));
    pump_normal_replacements(p());
    auto applied=identify.template operator()<ZoneNormalRetirementApplied2Packet>(begins[0]);
    applied.source_retire_receipt_id=guid(500);
    applied.applied_id=guid(501);
    ASSERT_TRUE(handle_normal_retire_applied(p(),source->peer,applied));
    pump_normal_disconnects(p());
    EXPECT_EQ(state(initial.placement_id),"Closed");
    EXPECT_FALSE(has_active_replacement(p(),users[0]->user_id));
    EXPECT_FALSE(is_normal_disconnect_user_pending(p(),users[0]->user_id));
}

TEST_F(DisconnectBurst, SilentZoneDoesNotHoldUpAnotherZone) {
    std::vector<std::shared_ptr<GatewaySession>> users{session};
    auto add=[&](int n) {
        std::shared_ptr<GatewaySession> next;
        ActiveAdmissionSnapshot snapshot;
        admit(guid(100+n),100+n,next,snapshot,"burst-"+std::to_string(n));
        users.push_back(std::move(next));
    };
    for (int i=1;i<70;++i) ASSERT_NO_FATAL_FAILURE(add(i));
    std::swap(source,dest); // admit() places users on source.
    for (int i=70;i<75;++i) ASSERT_NO_FATAL_FAILURE(add(i));
    std::swap(source,dest);
    for (const auto &user:users) remove_peer(p(),user->client_peer);
    for (int tick=0;tick<10;++tick) {
        pump_normal_disconnects(p());
        pump_normal_replacements(p());
    }
    EXPECT_EQ(wire.packets<ZoneNormalCloseBegin2Packet>(source->peer).size(),32u);
    EXPECT_EQ(wire.packets<ZoneNormalCloseBegin2Packet>(dest->peer).size(),5u);

    // Started retirements stall after 30 s. The ones that only waited for a slot do not.
    clock.now+=30s;
    clock.ticks+=30s;
    pump_normal_disconnects(p());
    EXPECT_EQ(std::ranges::count_if(users,[&](const auto &user) {
        return is_normal_disconnect_handed_to_recovery(p(),user->user_id);
    }),37);
    EXPECT_EQ(normal_disconnects_in_progress(p()),38u);
}

TEST_F(DisconnectBurst, FullControlQueueReceivesNoRetirementPacket) {
    unsigned depth=63;
    p().reliable_queue=[&](PeerKey,unsigned,bool) {return depth;};
    remove_peer(p(),session->client_peer);
    pump_normal_disconnects(p());
    pump_normal_replacements(p());
    for (int i=0;i<6;++i) { // Waiting for room is queueing, even past 30 s.
        clock.now+=10s;
        clock.ticks+=10s;
        pump_normal_replacements(p());
        pump_normal_disconnects(p());
    }
    EXPECT_TRUE(wire.packets<ZoneNormalCloseBegin2Packet>(source->peer).empty());
    EXPECT_FALSE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
    depth=62;
    clock.ticks+=2s;
    pump_normal_replacements(p());
    EXPECT_EQ(wire.packets<ZoneNormalCloseBegin2Packet>(source->peer).size(),1u);
    depth=63; // Once sent, a missing reply does count.
    clock.ticks+=29s;
    pump_normal_replacements(p());
    pump_normal_disconnects(p());
    EXPECT_FALSE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
    clock.ticks+=1s;
    pump_normal_disconnects(p());
    EXPECT_TRUE(is_normal_disconnect_handed_to_recovery(p(),session->user_id));
}

// Zones that answer after a delay in virtual seconds, or never.
class ManyZones : public TransferDisconnectLifecycle {
protected:
    using Users = std::vector<std::shared_ptr<GatewaySession>>;
    struct Answers { int ready{-1}, receipt{-1}, applied{-1}; };
    std::vector<std::pair<std::shared_ptr<ZoneConnection>,Answers>> zones;
    std::map<std::string,int> begins; // CloseBegin packets sent so far, by Zone name.
    std::multimap<int,std::function<void()>> due;
    std::map<std::string,std::string> placements; // By user.
    int tick{}, next_user{1000};
    int placement_capacity() const override { return 400; }
    int zone_capacity() const override { return 10; }

    std::shared_ptr<ZoneConnection> add_zone(Answers answers) {
        const int n = 10 + static_cast<int>(zones.size());
        zones.emplace_back(zone(n,"zone-"+std::to_string(n)),answers);
        return zones.back().first;
    }
    Users put(const std::shared_ptr<ZoneConnection> &where, int count) {
        Users users;
        const auto keep = std::exchange(source,where);
        for (int i=0;i<count && !HasFatalFailure();++i) {
            std::shared_ptr<GatewaySession> next;
            ActiveAdmissionSnapshot admission;
            const int n = next_user++;
            admit(guid(n),n,next,admission,"user-"+std::to_string(n));
            placements[next->user_id] = admission.placement_id;
            users.push_back(std::move(next));
        }
        source = keep;
        return users;
    }
    void log_out(const Users &users) {
        for (const auto &user:users) remove_peer(p(),user->client_peer);
    }
    bool finished(const Users &users) {
        return std::ranges::all_of(users,[&](const auto &user) {
            return !is_normal_disconnect_user_pending(p(),user->user_id) && state(placements.at(user->user_id)) == "Closed";
        });
    }
    template<class Reply,class Request> static Reply answer(const Request &request) {
        Reply reply;
        reply.protocol_version = 2;
        fields(reply) = fields(request);
        reply.retirement_id = request.retirement_id;
        reply.final_event_sequence = 1;
        if constexpr (requires {reply.retirement_reason;}) reply.retirement_reason = "Close";
        if constexpr (requires {reply.receipt_id;}) reply.receipt_id = guid(500);
        if constexpr (requires {reply.source_retire_receipt_id;}) reply.source_retire_receipt_id = guid(500);
        if constexpr (requires {reply.applied_id;}) reply.applied_id = guid(501);
        return reply;
    }
    // One Gateway tick and one virtual second. Repeated requests get repeated answers, as from a real Zone.
    void step() {
        pump_normal_disconnects(p());
        p().run(Stage::remote_progress);
        pump_normal_replacements(p());
        for (const auto &[z,delay]:zones) {
            const auto peer = z->peer;
            for (const auto &request:wire.packets<ZoneNormalCloseBegin2Packet>(peer)) {
                ++begins[z->zone_name];
                if (delay.ready>=0) due.emplace(tick+delay.ready,[this,peer,reply=answer<ZoneNormalCloseReady2Packet>(request)] {
                    handle_normal_close_ready(p(),peer,reply);
                });
            }
            for (const auto &request:wire.packets<ZoneSourceRetire2Packet>(peer))
                if (delay.receipt>=0) due.emplace(tick+delay.receipt,[this,peer,reply=answer<ZoneSourceRetireReceipt2Packet>(request)] {
                    handle_normal_retire_receipt(p(),peer,reply);
                });
            for (const auto &request:wire.packets<ZoneSourceRetireConfirm2Packet>(peer))
                if (delay.applied>=0) due.emplace(tick+delay.applied,[this,peer,reply=answer<ZoneNormalRetirementApplied2Packet>(request)] {
                    handle_normal_retire_applied(p(),peer,reply);
                });
        }
        wire.frames.clear();
        while (!due.empty() && due.begin()->first<=tick) {
            auto reply = std::move(due.begin()->second);
            due.erase(due.begin());
            reply();
        }
        // The clock is virtual but Progress HTTP is real.
        for (int wait=0;progress_placements(p()).outstanding() && wait<3000;++wait) {
            std::this_thread::sleep_for(1ms);
            p().run(Stage::remote_progress);
        }
        ++tick;
        clock.now += 1s;
        clock.ticks += 1s;
    }
};

class SilentZones : public ManyZones, public testing::WithParamInterface<int> {};

TEST_P(SilentZones, DoNotDelayAHealthyZone) {
    Users stuck;
    for (int i=0;i<GetParam();++i) {
        auto users = put(add_zone({}),70);
        ASSERT_FALSE(HasFatalFailure());
        stuck.insert(stuck.end(),users.begin(),users.end());
    }
    const auto healthy = add_zone({0,0,0});
    auto first = put(healthy,5), late = put(healthy,5);
    ASSERT_FALSE(HasFatalFailure());
    log_out(stuck);
    log_out(first);
    for (int i=0;i<12;++i) step();
    EXPECT_TRUE(finished(first));
    for (const auto &[z,delay]:zones)
        EXPECT_GT(begins[z->zone_name],0) << z->zone_name;

    // By now the silent Zones have stalled logouts that keep retrying as well as fresh ones.
    while (tick<70) step();
    EXPECT_TRUE(std::ranges::any_of(stuck,[&](const auto &user) {
        return is_normal_disconnect_handed_to_recovery(p(),user->user_id);
    }));
    log_out(late);
    for (int i=0;i<12;++i) step();
    EXPECT_TRUE(finished(late));
}

INSTANTIATE_TEST_SUITE_P(Count,SilentZones,testing::Values(2,8));

TEST_F(ManyZones, SlowZonesFinishWithoutDelayingAHealthyZone) {
    Users slow;
    for (int i=0;i<2;++i) {
        auto users = put(add_zone({20,20,20}),40);
        ASSERT_FALSE(HasFatalFailure());
        slow.insert(slow.end(),users.begin(),users.end());
    }
    const auto quick = put(add_zone({0,0,0}),5);
    ASSERT_FALSE(HasFatalFailure());
    log_out(slow);
    log_out(quick);
    for (int i=0;i<12;++i) step();
    EXPECT_TRUE(finished(quick));
    while (tick<250 && !finished(slow)) {
        step();
        for (const auto &user:slow)
            ASSERT_FALSE(is_normal_disconnect_handed_to_recovery(p(),user->user_id)) << user->user_id << " at " << tick;
    }
    EXPECT_TRUE(finished(slow));
}

class SmallPlacementBudget : public ManyZones {
    int placement_capacity() const override { return 40; } // Also the placement bridge limit.
};

TEST_F(SmallPlacementBudget, ZonesHoldingRetireReceiptsLeaveRoomForAHealthyZone) {
    Users slow;
    for (int i=0;i<2;++i) {
        auto users = put(add_zone({0,25,0}),32);
        ASSERT_FALSE(HasFatalFailure());
        slow.insert(slow.end(),users.begin(),users.end());
    }
    const auto quick = put(add_zone({0,0,0}),5);
    ASSERT_FALSE(HasFatalFailure());
    log_out(slow);
    for (int i=0;i<15;++i) step();
    ASSERT_EQ(close_requests.load(),64); // Every slow placement is closed and waits for its receipt.
    log_out(quick);
    for (int i=0;i<8;++i) step();
    EXPECT_TRUE(finished(quick));
    EXPECT_FALSE(finished(slow));
    while (tick<80 && !finished(slow)) step();
    EXPECT_TRUE(finished(slow));
}

TEST_F(ManyZones, OwnershipLossAfterTheRetirementStalledEndsTheIntent) {
    const auto users = put(add_zone({}),1);
    ASSERT_FALSE(HasFatalFailure());
    const auto &user = *users[0];
    log_out(users);
    while (tick<33) step();
    ASSERT_TRUE(is_normal_disconnect_handed_to_recovery(p(),user.user_id));
    ASSERT_TRUE(record_normal_disconnect_ownership_loss(p(),user));
    step();
    EXPECT_FALSE(is_normal_disconnect_user_pending(p(),user.user_id));
    EXPECT_EQ(p().state.sessions.find_by_id(user.session_id),nullptr);
    // The placement was never proven closed, so the user still may not come back in through this Gateway.
    EXPECT_EQ(state(placements.at(user.user_id)),"Active");
    EXPECT_TRUE(has_active_replacement(p(),user.user_id));
}

struct ThrowingCleanup : IChatRateLimitStore, IChatRateLimitCleanup {
    std::string user;
    bool thrown{};
    bool try_consume(std::string_view, StoreTime, StoreDuration, int) override { return true; }
    void forget(std::string_view forgotten) override {
        if (forgotten == user && !std::exchange(thrown,true)) throw std::runtime_error("Redis command timed out");
    }
};

TEST_F(ManyZones, DrainOutlivesOneFailingPlayerAndOneFailingIteration) {
    const auto users = put(add_zone({0,0,0}),6);
    ASSERT_FALSE(HasFatalFailure());
    remove_peer(p(),session->client_peer); // Its Zone never answers. Hand it over first.
    for (int i=0;i<32;++i) step();
    ASSERT_EQ(normal_disconnects_in_progress(p()),0u);
    auto cleanup = std::make_shared<ThrowingCleanup>();
    cleanup->user = users[0]->user_id;
    p().stores->chat_rate_limits = cleanup;
    std::set<PeerKey> disconnected;
    p().disconnect = [&](PeerKey peer) { disconnected.insert(peer); return true; };
    int iterations = 0;
    const int before = tick;
    auto iterate = [&] {
        if (!iterations++) throw std::runtime_error("Redis command timed out");
        step();
    };
    testing::internal::CaptureStderr();
    EXPECT_NO_THROW(drain_sessions(p(),iterate));
    const auto log = testing::internal::GetCapturedStderr();
    // The iteration fails with the same text, so only the first source is named.
    const auto line = "[ERROR] Gateway drain failure: source=client peer " + std::to_string(users[0]->client_peer.peer.id()) +
                      ", error=Redis command timed out\n";
    EXPECT_NE(log.find(line),std::string::npos) << log;
    EXPECT_EQ(log.find("source=main loop iteration"),std::string::npos) << log;
    EXPECT_TRUE(cleanup->thrown);
    EXPECT_EQ(disconnected.size(),users.size());
    EXPECT_EQ(p().state.sessions.client_count(),0u);
    EXPECT_TRUE(finished(users));
    EXPECT_LT(tick-before,30);
}

TEST_F(ManyZones, DrainChecksItsDeadlineBetweenPlayers) {
    const auto users = put(add_zone({0,0,0}),20);
    ASSERT_FALSE(HasFatalFailure());
    int disconnected = 0, iterations = 0;
    p().disconnect = [&](PeerKey) {
        ++disconnected;
        clock.now += 10s;
        clock.ticks += 10s;
        return true;
    };
    auto iterate = [&] { ++iterations; };
    drain_sessions(p(),iterate);
    EXPECT_EQ(disconnected,4); // Started at 0, 10, 20 and 30 s of the 35 s limit.
    EXPECT_EQ(iterations,1);
    EXPECT_TRUE(p().draining);
}

TEST_F(ManyZones, DrainNamesAFailingIteration) {
    int iterations = 0;
    auto iterate = [&] {
        if (!iterations++) throw std::runtime_error("worker died");
        clock.ticks += 10s;
    };
    testing::internal::CaptureStderr();
    drain_sessions(p(),iterate);
    EXPECT_NE(testing::internal::GetCapturedStderr().find("source=main loop iteration, error=worker died"),std::string::npos);
}

// Every release takes 0.5 s, as with an overloaded Redis.
struct SlowRelease : ISessionOwnershipStore {
    std::shared_ptr<ISessionOwnershipStore> inner;
    ManualClock &clock;
    int releases{};
    bool hangs{}; // Each release runs into the default command timeout.
    SlowRelease(std::shared_ptr<ISessionOwnershipStore> store, ManualClock &time) : inner(std::move(store)), clock(time) {}
    bool try_acquire(std::string_view s, std::string_view g, int z, StoreTime t, StoreDuration d, SessionOwnership &o) override {
        return inner->try_acquire(s,g,z,t,d,o);
    }
    std::chrono::milliseconds renew_time{};
    std::map<std::string,StoreTime,std::less<>> renewed; // Last time by session.
    StoreDuration longest{}; // Longest time any lease went without a renewal.
    int renewals{};
    bool try_renew(std::string_view s, std::string_view g, std::int64_t f, int z, StoreTime t, StoreDuration d, SessionOwnership &o) override {
        ++renewals;
        clock.now += renew_time;
        clock.ticks += renew_time;
        if (auto it=renewed.find(s); it!=renewed.end()) {
            longest = std::max(longest,clock.now-it->second);
            it->second = t; // The lease runs from the time given, not from the end of the call.
        }
        return inner->try_renew(s,g,f,z,t,d,o);
    }
    bool try_renew_preserving_zone(std::string_view s, std::string_view g, std::int64_t f, StoreTime t, StoreDuration d, SessionOwnership &o) override {
        return inner->try_renew_preserving_zone(s,g,f,t,d,o);
    }
    SessionOwnershipLookup lookup(std::string_view s, std::string_view g, StoreTime t) override { return inner->lookup(s,g,t); }
    bool try_release(std::string_view s, std::string_view g, std::int64_t f) override {
        ++releases;
        if (hangs) {
            clock.now += 5s;
            clock.ticks += 5s;
            throw StoreRedisTimeout("Redis command timed out");
        }
        clock.now += 500ms;
        clock.ticks += 500ms;
        return inner->try_release(s,g,f);
    }
    std::vector<SessionOwnership> list_owned_by(std::string_view g, StoreTime t) override { return inner->list_owned_by(g,t); }
};

// Sessions with no placement: stop() ends them itself instead of retaining them for a logout.
class BoundedStop : public ManyZones {
protected:
    std::set<PeerKey> disconnected;
    std::shared_ptr<SlowRelease> owners;
    void fill(int count) {
        owners = std::make_shared<SlowRelease>(p().stores->session_owners,clock);
        p().stores->session_owners = owners;
        p().disconnect = [this](PeerKey peer) { disconnected.insert(peer); return true; };
        for (int i=0;i<count;++i) {
            auto s = std::make_shared<GatewaySession>();
            s->session_id = std::format("idle-{}",i);
            s->user_id = std::format("idle-user-{}",i);
            s->client_peer = {SocketSide::client,test_peer(5000+i),1};
            ASSERT_TRUE(acquire_session_ownership(p(),*s));
            p().state.sessions.publish_session(s);
        }
    }
};

TEST_F(BoundedStop, SlowRedisLeavesTheRestToLeaseExpiryAndClosesTheirClients) {
    fill(150);
    ASSERT_FALSE(HasFatalFailure());
    const auto clients = p().state.sessions.client_count();
    const auto started = clock.ticks;
    p().stop();
    EXPECT_LE(clock.ticks-started,6s); // 75 s without the deadline.
    EXPECT_GE(owners->releases,9);
    EXPECT_LE(owners->releases,11);
    EXPECT_GE(disconnected.size(),139u);
    EXPECT_LT(disconnected.size(),clients);
}

TEST_F(BoundedStop, AnOverrunningDrainLeavesNoTimeForMoreRedisCalls) {
    fill(20);
    ASSERT_FALSE(HasFatalFailure());
    p().shutdown_started = clock.ticks - 46s;
    const auto started = clock.ticks;
    p().stop();
    EXPECT_EQ(clock.ticks,started);
    EXPECT_EQ(owners->releases,0);
    EXPECT_GE(disconnected.size(),20u);
}

TEST_F(BoundedStop, TheFirstRedisTimeoutEndsTheRedisWork) {
    fill(150);
    ASSERT_FALSE(HasFatalFailure());
    owners->hangs = true;
    p().shutdown_started = clock.ticks - 44s;
    const auto started = clock.ticks;
    p().stop();
    EXPECT_EQ(owners->releases,1);
    EXPECT_EQ(clock.ticks-started,5s);
    EXPECT_GE(disconnected.size(),150u);
}

struct HungPresence : IPlayerPresenceStore {
    ManualClock &clock;
    int calls{};
    explicit HungPresence(ManualClock &time) : clock(time) {}
    bool fail() {
        ++calls;
        clock.now += 5s;
        clock.ticks += 5s;
        throw StoreRedisConnectionError("Redis connection unavailable within syncTimeout");
    }
    bool try_upsert(const PlayerPresence &, StoreTime, StoreDuration) override { return fail(); }
    bool try_get(std::string_view, StoreTime, PlayerPresence &) override { return fail(); }
    bool try_remove(std::string_view, std::string_view, std::string_view, std::int64_t) override { return fail(); }
    std::vector<PlayerPresence> list_live(StoreTime) override { fail(); return {}; }
};

TEST_F(BoundedStop, AHandledRedisErrorAlsoSkipsTheSameSessionsNextCall) {
    fill(20);
    ASSERT_FALSE(HasFatalFailure());
    auto presence = std::make_shared<HungPresence>(clock);
    p().stores->player_presence = presence;
    p().stop();
    EXPECT_EQ(presence->calls,1);
    EXPECT_EQ(owners->releases,0);
    EXPECT_GE(disconnected.size(),20u);
}

TEST_F(BoundedStop, APartyLeadersSuccessorSearchStopsAtTheFirstRedisError) {
    fill(1);
    ASSERT_FALSE(HasFatalFailure());
    auto &parties = *p().stores->party_store;
    auto written = parties.try_create_party("party","idle-user-0");
    ASSERT_EQ(written.outcome,StoreWriteOutcome::committed);
    for (int i=0;i<4;++i) {
        std::optional<PartyData> data;
        ASSERT_TRUE(parties.try_get_party("party",data));
        ASSERT_EQ(parties.try_add_member("party",data->revision,std::format("remote-{}",i),5).outcome,StoreWriteOutcome::committed);
    }
    auto presence = std::make_shared<HungPresence>(clock);
    p().stores->player_presence = presence;
    const auto started = clock.ticks;
    p().stop();
    EXPECT_EQ(presence->calls,1); // One per member and more without the check.
    EXPECT_EQ(clock.ticks-started,5s);
    EXPECT_EQ(owners->releases,0);
    EXPECT_TRUE(disconnected.contains({SocketSide::client,test_peer(5000),1}));
}

class LeaseSchedule : public BoundedStop {
protected:
    // 400 leases that all fall due in one turn.
    void storm(std::chrono::milliseconds renew_time) {
        fill(400);
        owners->renew_time = renew_time;
        for (auto &s:p().state.sessions.select([](const GatewaySession &s) { return s.session_id.starts_with("idle-"); })) {
            owners->renewed[s->session_id] = clock.now;
            s->ownership_renew_due_utc = clock.now;
        }
    }
    int turn() {
        const int before = owners->renewals;
        p().run(Stage::lease_renewal);
        clock.now += 1ms;
        clock.ticks += 1ms;
        return owners->renewals-before;
    }
    std::size_t held() {
        return p().state.sessions.select([](const GatewaySession &s) {
            return s.session_id.starts_with("idle-") && s.ownership_fencing_token;
        }).size();
    }
};

TEST_F(LeaseSchedule, ManyLeasesDueAtOnceAreRenewedInSmallGroupsAndSpreadOut) {
    storm(0ms);
    ASSERT_FALSE(HasFatalFailure());
    int most = 0;
    for (int i=0;i<60000;++i) most = std::max(most,turn());
    EXPECT_LE(most,16);
    EXPECT_EQ(held(),400u);
    EXPECT_LE(owners->longest,10s+100ms); // Never later than the fixed interval was.
    EXPECT_LE(owners->renewals,401*10); // About 0.85 of the interval on average.
    most = 0;
    for (int second=0;second<10;++second) {
        int count = 0;
        for (int i=0;i<1000;++i) count += turn();
        most = std::max(most,count);
    }
    EXPECT_LE(most,120) << "still bunched"; // 400 in 10 s is 40 a second.
}

TEST_F(LeaseSchedule, NoLeaseExpiresWhenRedisIsSlow) {
    storm(60ms); // One round takes 24 s of the 30 s lease.
    ASSERT_FALSE(HasFatalFailure());
    const auto until = clock.now+5min;
    while (clock.now<until) turn();
    EXPECT_EQ(held(),400u);
    EXPECT_LT(owners->longest,p().config.lease);
}

TEST_F(LeaseSchedule, ALeasePastHalfItsTimeIgnoresTheGroupSize) {
    storm(0ms);
    ASSERT_FALSE(HasFatalFailure());
    clock.now += 15s; // The loop stood still.
    EXPECT_GE(turn(),400);
    EXPECT_EQ(held(),400u);
}

enum class Restart { before_close, close_in_flight, awaiting_receipt };
class ZoneRestartDuringLogout : public TransferDisconnectLifecycle, public testing::WithParamInterface<Restart> {
protected:
    std::string recovery_id{guid(80)};
    void register_more() override {
        register_outbox_validation(p());
        auto submit = [this](LifecycleRoute route, const boost::json::object &request) {
            std::promise<LifecycleHttpReply> reply;
            if (route == LifecycleRoute::lookup)
                reply.set_value({"RecoveryAlreadyCompleted",{{"UserId",""},{"RecoveryId",""},{"OriginalAuthorityKey",""},
                    {"SidecarGeneration",0},{"SidecarSha256",""},{"CurrentOrdinaryConsumer",nullptr}}});
            else {
                EXPECT_EQ(route,LifecycleRoute::completion_query);
                auto completion = request;
                completion.erase("ProtocolVersion");
                completion["Outcome"] = "Completed";
                reply.set_value({"Completed",{{"Message",""},{"Claim",nullptr},{"Completion",std::move(completion)}}});
            }
            return reply.get_future();
        };
        register_lifecycle_recovery(p(),submit,[](const OutboxLeaseProof &) {
            std::promise<bool> valid;
            valid.set_value(true);
            return valid.get_future();
        });
    }
    // The restarted Zone reports that it closed the old placement during its own recovery.
    void complete_zone_recovery() {
        using namespace gameshared;
        ZoneLifecycleAuthorityRecord record;
        record.generation = 5;
        record.role = ZoneLifecycleAuthorityRole::main;
        record.phase = ZoneLifecycleAuthorityPhase::confirmed;
        record.permit_phase = ZoneLifecyclePermitPhase::none;
        record.operation_intent = ZoneLifecycleOperationIntent::close;
        record.recovery_action = ZoneLifecycleRecoveryAction::none;
        auto &old = record.original_c2;
        old.protocol_version = 2;
        fields(old) = fields(initial);
        const ZoneLifecyclePlacementIdentity identity{old.zone_id,old.zone_generation,old.user_id,old.session_epoch,old.placement_id};
        record.original_lease = {identity,ZoneLifecycleLeaseMode::active,1};
        record.outbox = {identity,ZoneLifecycleOutboxSealState::sealed,1,1,1};
        record.correlations.recovery_id = recovery_id;
        record.correlations.retirement_id = guid(81);
        record.receipt = ZoneLifecycleRetirementReceipt{guid(81),ZoneLifecycleReceiptReason::close,1,guid(82)};
        const auto bytes = ZoneLifecycleAuthorityCodec::encode(record);
        ASSERT_TRUE(bytes);
        ZoneLifecycleRecoveryOffer2Packet offer;
        offer.protocol_version = 2;
        offer.bootstrap_attempt_id = guid(83);
        offer.proof_revision = offer.owner_binding_revision = 1;
        offer.recovery_id = recovery_id;
        offer.original_authority_key = lifecycle_original_authority_key(old).value();
        offer.original_authority_sha256 = lifecycle_original_authority_hash(old).value();
        offer.zone_id = offer.recovery_lease_zone_id = offer.outbox_zone_id = old.zone_id;
        offer.zone_name = old.zone_name;
        offer.zone_generation = offer.recovery_lease_runtime_generation = offer.outbox_runtime_generation = old.zone_generation;
        offer.recovery_lease_holder_id = std::string(32,'9');
        offer.recovery_lease_request_id = std::string(32,'8');
        offer.recovery_lease_user_id = offer.outbox_user_id = old.user_id;
        offer.recovery_lease_session_epoch = offer.outbox_session_epoch = old.session_epoch;
        offer.recovery_lease_placement_id = offer.outbox_placement_id = old.placement_id;
        offer.recovery_lease_mode = "Recovery";
        offer.recovery_lease_fencing_token = 11;
        offer.recovery_lease_expires_unix_milliseconds =
            std::chrono::duration_cast<std::chrono::milliseconds>((clock.now+5min).time_since_epoch()).count();
        offer.current_authority_generation = record.generation;
        offer.current_authority_sha256 = saved_event_sha256(*bytes).value();
        offer.current_authority_base64 = common::base64_encode(*bytes);
        offer.outbox_seal_state = static_cast<int>(record.outbox.seal_state);
        offer.outbox_last_issued_sequence = offer.outbox_last_acknowledged_sequence = offer.outbox_final_sequence = 1;
        offer.zone_registration_reference = "00000001-0000-0000-0000-000000000000";
        offer.zone_connection_attempt = source->connection_attempt;
        offer.gateway_host_generation = source->host_generation;
        offer.gateway_instance_id = p().config.gateway_id;
        offer.routing_owner_fencing_token = old.routing_owner_fencing_token;
        ASSERT_TRUE(validate_lifecycle_recovery(offer,ZoneLifecycleAuthorityCodec::maximum_encoded_authority_record_bytes));
        receive(source->peer,offer);
        for (int i=0;i<20;++i) p().run(Stage::lifecycle_recovery);
    }
    std::string log_in(const std::string &auth, int id) {
        auto token = common::issue_auth_token(common::AuthTokenVersion::v3,"alice","Alice",auth,clock.now,1h,p().config.auth_secret);
        const PeerKey peer{SocketSide::client,test_peer(id),1};
        SessionHello2Packet request;
        request.protocol_version = 2;
        request.user_id = "alice";
        request.auth_token = token.value();
        request.initial_zone_name = "source";
        receive(peer,request);
        const auto rejected = wire.packets<SessionRejectedPacket>(peer);
        return rejected.empty() ? "" : rejected.back().reason;
    }
};

TEST_P(ZoneRestartDuringLogout, AdmitsTheUserOnlyAfterTheOldPlacementIsProvenClosed) {
    p().peer_connection_state = [](PeerKey) { return PeerConnectionState::disconnected; };
    remove_peer(p(),session->client_peer);
    pump_normal_disconnects(p());
    pump_normal_replacements(p());
    const auto begun = wire.packets<ZoneNormalCloseBegin2Packet>(source->peer);
    ASSERT_EQ(begun.size(),1u);
    if (GetParam() != Restart::before_close) {
        ZoneNormalCloseReady2Packet ready;
        ready.protocol_version = 2;
        fields(ready) = fields(begun[0]);
        ready.retirement_id = begun[0].retirement_id;
        ready.final_event_sequence = 1;
        ASSERT_TRUE(handle_normal_close_ready(p(),source->peer,ready));
    }
    if (GetParam() == Restart::awaiting_receipt) {
        ASSERT_NO_FATAL_FAILURE(drain_progress([&] { return progress_placements(p()).outstanding() == 0; }));
    }

    source->zone_generation = 2;
    notify_recovery_registration(p(),*source);
    for (int i=0;i<3;++i) {
        pump_normal_replacements(p());
        pump_normal_disconnects(p());
    }
    ASSERT_TRUE(is_normal_disconnect_handed_to_recovery(p(),"alice"));
    // Without the Zone's proof the old placement may still be owned.
    EXPECT_EQ(log_in(guid(90),20),"RecoveryRequired");
    EXPECT_TRUE(has_active_replacement(p(),"alice"));
    EXPECT_TRUE(has_active_admission_by_user(p(),"alice"));

    ASSERT_NO_FATAL_FAILURE(complete_zone_recovery());
    ASSERT_TRUE(has_completed_initial_close(p(),initial,*source));
    EXPECT_FALSE(try_retire_recovered_initial_disconnect(p(),"alice",initial.auth_session_id));
    if (GetParam() == Restart::close_in_flight) {
        EXPECT_EQ(log_in(guid(91),21),"RecoveryRequired");
        EXPECT_TRUE(has_active_admission_by_user(p(),"alice"));
        ASSERT_NO_FATAL_FAILURE(drain_progress([&] { return progress_placements(p()).outstanding() == 0; }));
    }
    // This host has no game catalog, so the login passes the recovery checks and stops at the next step.
    EXPECT_EQ(log_in(guid(92),22),"Remote admission is unavailable.");
    EXPECT_FALSE(has_active_replacement(p(),"alice"));
    EXPECT_FALSE(has_active_admission_by_user(p(),"alice"));
    EXPECT_FALSE(is_normal_disconnect_user_pending(p(),"alice"));
    EXPECT_FALSE(progress_placements(p()).state(initial.auth_session_id));
    EXPECT_EQ(progress_placements(p()).pending_entries(),0u);
    std::shared_ptr<GatewaySession> next;
    ActiveAdmissionSnapshot admitted;
    ASSERT_NO_FATAL_FAILURE(admit(guid(93),23,next,admitted));
    EXPECT_EQ(admitted.zone_generation,2);
    EXPECT_NE(admitted.placement_id,initial.placement_id);
}

std::string restart_name(const testing::TestParamInfo<Restart> &info) {
    constexpr std::array names{"BeforeClose","CloseInFlight","AwaitingReceipt"};
    return names.at(static_cast<std::size_t>(info.param));
}
INSTANTIATE_TEST_SUITE_P(At,ZoneRestartDuringLogout,
    testing::Values(Restart::before_close,Restart::close_in_flight,Restart::awaiting_receipt),restart_name);

enum class Cut { switch_in_flight, switch_retry, commit, visit, retire, applied, completed };
class TransferDisconnectBoundary : public TransferDisconnectLifecycle, public testing::WithParamInterface<Cut> {};

std::string cut_name(const testing::TestParamInfo<Cut> &info) {
    constexpr std::array names{"SwitchInFlight","SwitchRetry","CommitSent","Activated",
                               "RetireSent","ConfirmingRetirement","Completed"};
    return names.at(static_cast<std::size_t>(info.param));
}

TEST_P(TransferDisconnectBoundary, ClosesDestinationAfterLateDuplicateProofs) {
    const auto cut = GetParam();
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_NO_FATAL_FAILURE(handoff());
    auto cut_here = [&](Cut at) {
        if (cut != at) return;
        disconnect_client();
        if (at == Cut::completed) return;
        ASSERT_NO_FATAL_FAILURE(hello(session->session_id,10));
        ASSERT_NO_FATAL_FAILURE(hello(guid(60),11));
        elapsed(29s);
        assert_no_close();
        elapsed(1s);
        assert_no_close();
        elapsed(1s);
        assert_no_close();
    };
    ASSERT_NO_FATAL_FAILURE(cut_here(Cut::switch_in_flight));
    if (cut == Cut::switch_retry) {
        ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone,"Busy"));
        ASSERT_EQ(transfer->phase,Phase::SwitchRetry);
        ASSERT_NO_FATAL_FAILURE(cut_here(Cut::switch_retry));
    }
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone));
    ASSERT_EQ(transfer->phase,Phase::CommitSent);
    ASSERT_NO_FATAL_FAILURE(cut_here(Cut::commit));
    ASSERT_NO_FATAL_FAILURE(activate());
    ASSERT_NO_FATAL_FAILURE(cut_here(Cut::visit));
    ASSERT_NO_FATAL_FAILURE(visit());
    ASSERT_NO_FATAL_FAILURE(cut_here(Cut::retire));
    ASSERT_NO_FATAL_FAILURE(retire_source());
    ASSERT_NO_FATAL_FAILURE(cut_here(Cut::applied));
    ASSERT_NO_FATAL_FAILURE(applied());
    ASSERT_NO_FATAL_FAILURE(cut_here(Cut::completed));
    ASSERT_NO_FATAL_FAILURE(close_on(*dest,destination().placement_id));
    EXPECT_EQ(state(initial.placement_id),"Closed");
}

INSTANTIATE_TEST_SUITE_P(DisconnectAt,TransferDisconnectBoundary,
    testing::Values(Cut::switch_in_flight,Cut::switch_retry,Cut::commit,Cut::visit,Cut::retire,Cut::applied,Cut::completed),
    cut_name);

class TransferDisconnectRelogin : public TransferDisconnectLifecycle, public testing::WithParamInterface<bool> {};

TEST_P(TransferDisconnectRelogin, OldCloseProofCannotTouchNewPlacement) {
    disconnect_client();
    ASSERT_NO_FATAL_FAILURE(close_on(*source,initial.placement_id));
    std::shared_ptr<GatewaySession> next;
    ActiveAdmissionSnapshot reconnected;
    const auto auth = GetParam() ? session->session_id : guid(71);
    ASSERT_NO_FATAL_FAILURE(admit(auth,4,next,reconnected));
    if (GetParam())
        EXPECT_EQ(reconnected.session_epoch,initial.session_epoch);
    else
        EXPECT_GT(reconnected.session_epoch,initial.session_epoch);
    EXPECT_GT(reconnected.consumer_epoch,initial.consumer_epoch);
    EXPECT_GT(reconnected.routing_owner_fencing_token,initial.routing_owner_fencing_token);
    EXPECT_FALSE(handle_normal_close_ready(p(),source->peer,old_close));

    remove_peer(p(),next->client_peer);
    pump_normal_disconnects(p());
    pump_normal_replacements(p());
    auto sent = wire.packets<ZoneNormalCloseBegin2Packet>(source->peer);
    ASSERT_EQ(sent.size(),2u);
    ASSERT_EQ(sent.back().placement_id,reconnected.placement_id);
    ASSERT_NE(sent.back().retirement_id,old_close.retirement_id);
    auto stale = old_close;
    fields(stale) = fields(sent.back());
    stale.retirement_id = sent.back().retirement_id;
    if (!GetParam()) {
        stale.session_epoch = old_close.session_epoch;
        EXPECT_FALSE(handle_normal_close_ready(p(),source->peer,stale));
        stale.session_epoch = reconnected.session_epoch;
    }
    stale.consumer_epoch = old_close.consumer_epoch;
    EXPECT_FALSE(handle_normal_close_ready(p(),source->peer,stale));
    stale.consumer_epoch = reconnected.consumer_epoch;
    stale.routing_owner_fencing_token = old_close.routing_owner_fencing_token;
    EXPECT_FALSE(handle_normal_close_ready(p(),source->peer,stale));
    EXPECT_EQ(state(reconnected.placement_id),"Active");
    EXPECT_EQ(close_requests.load(),1);
}

INSTANTIATE_TEST_SUITE_P(Auth,TransferDisconnectRelogin,testing::Bool(),
    [](const auto &info) { return info.param ? "SameAuth" : "FreshAuth"; });

TEST_F(TransferDisconnectLifecycle, LostLeaseAfterDisconnectFencesLateSwitch) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_NO_FATAL_FAILURE(handoff());
    disconnect_client();
    ASSERT_TRUE(stores(p()).session_owners->try_release(session->session_id,p().config.gateway_id,session->ownership_fencing_token));
    session->ownership_renew_due_utc = clock.now; // The loss shows at the next renewal.
    elapsed(1s);
    EXPECT_EQ(p().state.sessions.find_by_id(session->session_id),nullptr);
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone));
    EXPECT_EQ(transfer->phase,Phase::RecoveryRequired);
    EXPECT_TRUE(wire.packets<ZoneTransferCommit2Packet>(dest->peer).empty());
    EXPECT_EQ(close_requests.load(),0);
}

class TransferPollFailure : public TransferDisconnectLifecycle, public testing::WithParamInterface<std::string> {
    void SetUp() override {
        service.route(common::http::verb::post, "/api/progress/invalidations/read",
            [outcome = GetParam()](const auto &, const auto &) {
                return common::response(common::http::status::ok,
                    boost::json::serialize(boost::json::object{{"Outcome",outcome}}), "application/json");
            });
        TransferDisconnectLifecycle::SetUp();
    }
};

TEST_P(TransferPollFailure, RejectsClientAndOnlyRetainsTransferForBusy) {
    ASSERT_NO_FATAL_FAILURE(begin());
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::prepare));
    ASSERT_NO_FATAL_FAILURE(handoff());
    ASSERT_EQ(transfer->phase,Phase::SwitchInFlight);
    session->remote_next_invalidation_poll_utc = clock.now;
    ASSERT_NO_FATAL_FAILURE(drain_progress([&] {
        return !wire.packets<SessionRejectedPacket>(session->client_peer).empty();
    }));
    EXPECT_EQ(wire.packets<SessionRejectedPacket>(session->client_peer).back().reason,GetParam());
    EXPECT_EQ(p().state.sessions.find_by_client(session->client_peer),nullptr);
    if (GetParam() != "Busy") {
        EXPECT_EQ(p().state.sessions.find_by_id(session->session_id),nullptr);
        ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone,"Unavailable"));
        EXPECT_EQ(transfer->phase,Phase::RecoveryRequired);
        EXPECT_TRUE(calls.empty());
        return;
    }
    ASSERT_EQ(p().state.sessions.find_by_id(session->session_id),session.get());
    ASSERT_TRUE(is_normal_disconnect_pending(p(),*session));
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone,"Unavailable"));
    ASSERT_EQ(transfer->phase,Phase::SwitchRetry);
    elapsed(1s);
    ASSERT_NO_FATAL_FAILURE(reply(PlacementOperation::switch_zone));
    ASSERT_NO_FATAL_FAILURE(activate());
    ASSERT_NO_FATAL_FAILURE(visit());
    ASSERT_NO_FATAL_FAILURE(retire_source());
    ASSERT_NO_FATAL_FAILURE(applied());
    ASSERT_NO_FATAL_FAILURE(close_on(*dest,destination().placement_id));
    EXPECT_EQ(state(initial.placement_id),"Closed");
}

INSTANTIATE_TEST_SUITE_P(BackgroundInvalidation,TransferPollFailure,
    testing::Values("Busy","SessionExpired","ConsumerSuperseded"),
    [](const auto &info) { return info.param; });
} // namespace
} // namespace seamless::gateway
