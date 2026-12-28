#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway::session_test {
std::vector<std::string> admission_calls;
bool accept_admission = true;
std::shared_ptr<GatewaySession> staged;
}

namespace seamless::gateway {
using session_test::admission_calls;
void cancel_progress_commands(Ports &, const GatewaySession &) noexcept { admission_calls.emplace_back("CancelCommands"); }
void revoke_adventure_permit_session(Ports &, const std::string &) { admission_calls.emplace_back("RevokePermit"); }
void forget_remote_adventure_operations(Ports &, const GatewaySession &) { admission_calls.emplace_back("ForgetAdventure"); }
void remove_skill_execution_session(Ports &, const std::string &) { admission_calls.emplace_back("RemoveSkill"); }
void cancel_peer(Ports &, PeerKey) { admission_calls.emplace_back("CancelPeer"); }
void cancel_auth_session(Ports &, std::string_view) { admission_calls.emplace_back("CancelAuthSession"); }
void cancel_session(Ports &, const GatewaySession &) { admission_calls.emplace_back("CancelSession"); }
void disconnect_session(Ports &, const std::shared_ptr<GatewaySession> &) { admission_calls.emplace_back("Disconnect"); }
bool try_begin_hello(Ports &, std::shared_ptr<GatewaySession> session, RemoteProgressAuthMetadata auth,
                     std::int32_t version, std::string fingerprint) {
    admission_calls.emplace_back("TryBeginHello");
    EXPECT_EQ(session->user_id, auth.user_id);
    EXPECT_EQ(session->session_id, auth.auth_session_id);
    EXPECT_EQ(version, 7);
    EXPECT_EQ(fingerprint, "test-fingerprint");
    if (!session_test::accept_admission) return false;
    session_test::staged = std::move(session);
    return true;
}
std::optional<std::pair<std::int32_t,std::string>> current_progress_catalog(Ports &) {
    admission_calls.emplace_back("Catalog");
    return std::pair{7, std::string("test-fingerprint")};
}
}

// The ownership cases install their stores directly and can hold two logical hosts
// at the same time. Give each its own real game-state runtime for presence reads.
#undef install_stores
#include <seamless/gateway/stores.hpp>
namespace seamless::gateway {
void install_stores(Ports &,std::shared_ptr<Stores>);
void session_test_install_stores(Ports &ports,std::shared_ptr<Stores> memory) {
    install_stores(ports,std::move(memory));
    Options config;
    config.quest_catalog="quests.json";
    config.item_catalog="items.json";
    config.skill_catalog="skills.json";
    Ports catalogs(ports.send,std::move(config));
    register_gameshared(catalogs);
    catalogs.start();
    ports.gameshared=catalogs.gameshared;
    catalogs.stop();
}
}
