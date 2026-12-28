#include <fstream>
#include <iostream>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/stores_connection.hpp>
#include <thread>

int main(int argc, char **argv) {
    using namespace seamless::gateway;
    if (argc < 5 || argc > 6)
        return 2;
    const bool memory = std::string_view(argv[4]) == "memory";
    auto s = memory ? make_in_memory_stores() : make_redis_stores(argv[1], argv[2]);
    if (memory) {
        GatewaySession a, b, c;
        a.session_id = "A";
        b.session_id = "a";
        c.session_id = "C";
        auto &directory = *s->sessions;
        directory.register_session(a);
        directory.register_session(b);
        auto before = directory.all_sessions();
        if (directory.try_unregister("A", b) || !directory.try_unregister("A", a))
            return 1;
        directory.register_session(c);
        if (before != std::vector<GatewaySession *>{&a, &b} || directory.all_sessions() != std::vector<GatewaySession *>{&c, &b})
            return 1;
        directory.unregister("C");
        directory.unregister("a");
    }
    if (std::string_view(argv[4]) == "listen" || std::string_view(argv[4]) == "publish") {
        const std::string text = "こんにちは + <test>";
        if (std::string_view(argv[4]) == "publish") {
            s->realtime_bus->publish({"m", "gateway", ChatChannel::global, "leader", 1, "town", text, "", ""});
            s->party_realtime_bus->publish(
                {"m", "gateway", PartyRealtimeKind::party_chat, "p", "leader", "", 1, text, {"leader"}, ""});
            s->guild_realtime_bus->publish(
                {"m", "gateway", GuildRealtimeKind::guild_chat, "g", 1, "leader", "", text, "", ""});
            return 0;
        }
        if (argc != 6)
            return 2;
        std::ofstream(argv[5]) << "ready";
        auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(10);
        bool c = false, pt = false, g = false;
        while (std::chrono::steady_clock::now() < deadline && !(c && pt && g)) {
            s->realtime_bus->drain(8, [&](const auto &e) { c = e.text == text && e.channel == ChatChannel::global; });
            s->party_realtime_bus->drain(8, [&](const auto &e) {
                pt = e.text == text && e.affected_user_ids == std::vector<std::string>{"leader"};
            });
            s->guild_realtime_bus->drain(
                8, [&](const auto &e) { g = e.text == text && e.kind == GuildRealtimeKind::guild_chat; });
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
        std::cout << "buses " << c << ' ' << pt << ' ' << g << '\n';
        return c && pt && g ? 0 : 1;
    }
    StoreTime now{std::chrono::milliseconds{std::stoll(argv[3])}};
    if (std::string_view(argv[4]) == "faults") {
        store_detail::Connection control(argv[1]);
        SessionOwnership first, renewed;
        auto &owners = *s->session_owners;
        if (!owners.try_acquire("fault", "gateway", 17, now, std::chrono::minutes(10), first))
            return 1;
        if (!owners.try_renew_preserving_zone("fault", "gateway", first.fencing_token, now, std::chrono::minutes(10), renewed))
            return 1;
        control.command({"SCRIPT", "FLUSH", "SYNC"});
        if (!owners.try_renew_preserving_zone("fault", "gateway", first.fencing_token, now, std::chrono::minutes(10), renewed))
            return 1;
        control.command({"CLIENT", "KILL", "TYPE", "normal", "SKIPME", "yes"});
        auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(15);
        while (std::chrono::steady_clock::now() < deadline) {
            try {
                auto seen = owners.lookup("fault", "gateway", now);
                if (seen.status == SessionOwnershipStatus::owned_by_self && seen.ownership.fencing_token == first.fencing_token) {
                    std::cout << seen.ownership.zone_id << ' ' << first.fencing_token << ' ' << seen.ownership.fencing_token << '\n';
                    return 0;
                }
            } catch (const std::runtime_error &) {
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
        }
        return 1;
    }
    if (std::string_view(argv[4]) == "ghost-start" || std::string_view(argv[4]) == "ghost-finish") {
        auto &ghost = *s->ghost_topology;
        GhostRuntimeZoneTopologyEntry source, target;
        if (!s->zone_epochs->try_resolve(1, "one", "zone", now, source) ||
            !s->zone_epochs->try_resolve(2, "two", "zone", now, target))
            return 1;
        if (std::string_view(argv[4]) == "ghost-start") {
            auto relay = ghost.try_acquire(GhostLeaseRole::relay, source.zone, "gateway", std::chrono::minutes(10));
            auto delivery = ghost.try_acquire(GhostLeaseRole::delivery, target.zone, "other", std::chrono::minutes(10));
            if (!relay || !delivery)
                return 1;
            auto at = std::chrono::time_point_cast<StoreDuration>(std::chrono::system_clock::now());
            GhostBusEnvelope e{
                "update", GhostEnvelopeKind::update, "gateway", 1, "one", 1,  relay->fencing_token,        2, "two",
                1,        delivery->fencing_token,   1,         1, {255}, at, at + std::chrono::minutes(2)};
            if (ghost.publish(e).empty())
                return 1;
        } else {
            GhostTopologyLease relay, delivery;
            if (!ghost.try_get_lease(GhostLeaseRole::relay, 1, relay) ||
                !ghost.try_get_lease(GhostLeaseRole::delivery, 2, delivery))
                return 1;
            auto rows = ghost.read(2, "0-0", 10);
            if (rows.size() != 1)
                return 1;
            auto e = parse_ghost_stream_entry(rows.front());
            if (!e || e->payload != std::vector<std::uint8_t>{255} || !ghost.try_release(relay) ||
                !ghost.try_release(delivery))
                return 1;
        }
        std::cout << "ghost 1\n";
        return 0;
    }
    auto duration = std::chrono::minutes{10};
    auto guild = s->guild_store->try_create_guild("g", "guild", "leader");
    if (!guild.guild || guild.guild->revision != 1 || !s->guild_store->replace_guild("g", {}, 2) ||
        !s->guild_store->restore_guild("g", guild.guild, 2) || s->guild_store->export_guild("g").guild->revision != 3)
        return 1;
    const std::string auth = "0689e8b1-4baa-486a-a2bf-25bbf5bfe884", op = "62eaffd7-47cc-49dc-a736-7c1b0b7efdfa";
    SessionOwnership owned;
    GuildInviteAcceptanceClaim claim;
    if (memory || std::string_view(argv[4]) == "acquire") {
        if (!s->session_owners->try_acquire("shared", "gateway", 17, now, duration, owned))
            return 1;
        PlayerPresence presence{"leader", "shared", "gateway", owned.fencing_token, "zm", "town", 20, 100,
                                10,       50,       1,         now + duration};
        if (!s->player_presence->try_upsert(presence, now, duration) ||
            !s->chat_rate_limits->try_consume("leader", now, duration, 1))
            return 1;
        GuildInviteRecord issued;
        std::optional<GuildInviteRecord> previous;
        if (!s->guild_invite_store->try_issue("invitee", "g", "leader", now + duration, now, issued, previous) ||
            previous ||
            !s->guild_invite_store->try_claim_acceptance("invitee", "g", "leader", issued.revision, auth, op, now,
                                                         claim))
            return 1;
        std::optional<PartyInviteData> old;
        if (!s->party_store->try_create_party("p", "leader").party ||
            !s->party_store->try_save_invite("invitee", {"p", "leader", now + duration}, 1, now, old))
            return 1;
        if (!memory)
            s->targeted_forward_publisher->publish({"packet+あ<>",
                                                "other",
                                                "gateway",
                                                "shared",
                                                owned.fencing_token,
                                                17,
                                                0,
                                                TargetedForwardKind::reliable_gameplay,
                                                {251, 255},
                                                now},
                                               now);
    }
    if (memory || std::string_view(argv[4]) == "continue") {
        auto current = s->session_owners->lookup("shared", "gateway", now);
        if (current.status != SessionOwnershipStatus::owned_by_self ||
            !s->session_owners->try_renew_preserving_zone("shared", "gateway", current.ownership.fencing_token, now,
                                                          duration, owned))
            return 1;
        PlayerPresence seen;
        if (!s->player_presence->try_get("leader", now, seen) || seen.session_id != "shared" ||
            seen.current_health != 20 ||
            !s->player_presence->try_remove("leader", "shared", "gateway", owned.fencing_token) ||
            s->chat_rate_limits->try_consume("leader", now, duration, 1))
            return 1;
        if (!s->guild_invite_store->try_get_pending_acceptance("invitee", auth, op, claim) ||
            !s->guild_invite_store->try_complete_acceptance(claim))
            return 1;
        PartyInviteData i;
        if (!s->party_store->try_consume_invite("invitee", "p", 1, now, i) ||
            !s->party_store->try_add_member("p", 1, "invitee", 4).party)
            return 1;
        int received = 0;
        if ((!memory && (s->targeted_forward_consumer->drain(4, now,
                                                [&](const auto &e) {
                                                    if (e.payload == std::vector<std::uint8_t>{251, 255})
                                                        ++received;
                                                    return TargetedForwardDisposition::accept;
                                                }) != 1 ||
            received != 1)) || !s->session_owners->try_release("shared", "gateway", owned.fencing_token))
            return 1;
    }
    std::cout << owned.zone_id << ' ' << owned.fencing_token << ' ' << claim.invite_revision << '\n';
}
