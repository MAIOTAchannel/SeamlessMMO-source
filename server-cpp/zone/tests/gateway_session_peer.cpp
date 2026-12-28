#include <seamless/zone/gateway_session.hpp>
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/outbox_runtime_host.hpp>
#include <seamless/common/crypto.hpp>
#include <chrono>
#include <iostream>
#include <thread>

int main(int argc, char**) {
    using namespace seamless;
    std::string key, secret, generation;
    if (!std::getline(std::cin, key) || !std::getline(std::cin, secret)) return 1;
    auto capacity = gameshared::event_channel_capacity(8, 2);
    auto events = std::make_shared<zone::ZoneEventChannel>(capacity.capacity.value());
    lnl::Settings settings;
    settings.mtu_override = gameshared::BoundedEventChannelCapacity::fixed_mtu;
    settings.channel_three_policy = events;
    lnl::NetManager manager(settings);
    if (!manager.start(0, false)) return 2;
    std::cout << manager.local_port() << std::endl;
    zone::wire::ZoneRegister4Packet registration;
    registration.server_secret = secret;
    registration.zone_id = 1;
    registration.zone_name = "Zone_Default";
    registration.coordinate_protocol_version = 1;
    if (!std::getline(std::cin, registration.zone_manager_id) || !std::getline(std::cin, generation) ||
        !std::getline(std::cin, registration.boot_lifecycle_id)) return 3;
    registration.zone_generation = std::stoll(generation);
    const bool durable = argc == 2;
    std::string address, active_secret, recovery_secret, directory;
    std::unique_ptr<zone::LeaseClient> leases;
    std::unique_ptr<zone::PlacementOutboxRuntime> runtime;
    zone::OutboxLifecycleRegistry registry(8);
    std::unique_ptr<zone::DurableAdmissionCoordinator> coordinator;
    auto ticks = []() -> std::int64_t {
        return 621355968000000000LL + std::chrono::duration_cast<std::chrono::duration<std::int64_t, std::ratio<1,10000000>>>(
            std::chrono::system_clock::now().time_since_epoch()).count();
    };
    std::string joined;
    zone::GatewayHooks hooks;
    hooks.event_channel = events;
    std::optional<std::pair<lnl::NetPeer, zone::TransferControl::Join>> spawn;
    if (durable) {
        if (!std::getline(std::cin, address) || !std::getline(std::cin, active_secret) ||
            !std::getline(std::cin, recovery_secret) || !std::getline(std::cin, directory)) return 5;
        leases = std::make_unique<zone::LeaseClient>(address, active_secret, recovery_secret, std::chrono::seconds(2));
        runtime = std::make_unique<zone::PlacementOutboxRuntime>(directory, zone::JournalLimits{8,32768,36000000000,65536},
            8, 8, [&](const auto& id) { return zone::journal_authority(leases->acquire(id, zone::LeaseMode::active), id); });
        auto catalog = gameshared::TransferSkillCatalogSnapshot::create({}).value();
        coordinator = std::make_unique<zone::DurableAdmissionCoordinator>(*runtime, registry, 8, std::string(32,'k'), catalog, ticks);
        hooks.admission = coordinator.get();
        hooks.lifecycle = &registry;
        hooks.transfers = std::make_shared<zone::TransferControl>(*coordinator, 8, std::string(32,'k'), catalog);
        hooks.spawn_remote = [&](auto peer, auto join, auto) { spawn.emplace(peer, std::move(join)); };
    }
    hooks.remote_join = [&](auto, const auto& packet) { if (!durable) joined = packet.user_id; };
    hooks.spawn = [](const auto&) {};
    hooks.leave = [](auto, bool) {};
    zone::GatewaySession sessions(manager, key, registration, {}, std::move(hooks));
    std::unique_ptr<zone::OutboxEventSender> sender;
    std::unique_ptr<zone::OutboxRuntimeHost> host;
    if (durable) {
        sender = std::make_unique<zone::OutboxEventSender>(*runtime, registry, sessions.event_transport(),
            zone::OutboxEventSender::packet_validation(), 2, [&] { return (ticks() - 621355968000000000LL) / 10000; },
            [] { return common::make_guid().value(); });
        sessions.attach_event_sender(*sender);
        zone::OutboxRuntimeHost::Coordinators coordinators;
        coordinators.admission = coordinator.get();
        coordinators.sender = sender.get();
        host = std::make_unique<zone::OutboxRuntimeHost>(*runtime, registry, coordinators);
        sessions.attach_runtime_host(*host);
    }
    const auto start = std::chrono::steady_clock::now();
    auto deadline = start + std::chrono::seconds(80);
    while (std::chrono::steady_clock::now() < deadline) {
        sessions.update(std::chrono::duration<float>(std::chrono::steady_clock::now() - start).count());
        if (durable) {
            sessions.pump_admission(ticks());
            if (spawn) {
                if (!sessions.complete_spawn(spawn->first, spawn->second, true, zone::EntityId{42})) return 6;
                joined = spawn->second.user_id;
            }
        }
        if (!joined.empty()) {
            std::cout << (durable ? "ACTIVE " : "JOIN ") << joined << std::endl;
            if (durable) { std::string finish; std::getline(std::cin, finish); }
            sessions.on_destroy();
            return 0;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(4));
    }
    return 4;
}
