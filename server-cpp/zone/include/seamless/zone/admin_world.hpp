#pragma once
#include <chrono>
#include <deque>
#include <filesystem>
#include <functional>
#include <future>
#include <optional>
#include <packets.hpp>
#include <seamless/common/dotnet_dictionary.hpp>
#include <seamless/gameshared/contracts.hpp>
#include <unordered_map>

namespace seamless::zone {
using AdminPlacement = gameshared::AdminWorldPlacementDto;
using AdminTuning = gameshared::AdminEnemyTuningOverrideDto;
using AdminSpec = gameshared::AdminWorldZoneSpecificationDto;
using AdminDocument = gameshared::AdminWorldDocumentDto;
using AdminCommand = netpacket::packets::ZoneAdminCommandPacket;
using AdminResult = netpacket::packets::ZoneAdminResultPacket;
struct AdminCatalog {
    std::vector<std::pair<std::string, std::string>> enemies;
    std::vector<AdminSpec> scenes;
    static AdminCatalog load(const std::filesystem::path &directory);
    std::string definition(std::string_view enemy) const;
};
using AdminClock = std::chrono::steady_clock;
struct AdminNpcAsset {
    bool available;
    AdminClock::time_point finished;
};
struct AdminWorldHooks {
    std::function<std::shared_future<AdminNpcAsset>(std::string)> prepare_npc;
    // Stage allocates an unpublished object. Activate/Release mirror AdminWorldRuntime.cs:678–745.
    std::function<std::optional<int>(const AdminPlacement &)> stage;
    std::function<void(int, const AdminPlacement &)> activate;
    std::function<void(int, bool published)> release;
    std::function<int(const AdminTuning &)> tune;
    std::function<bool(std::string_view, std::string_view)> transfer;
    std::function<bool(std::string_view, float, float, float, float)> observe;
};
class AdminWorldRuntime {
  public:
    explicit AdminWorldRuntime(std::filesystem::path path) : path_(std::move(path)) {}
    void configure(std::string zone, std::string scene, AdminCatalog catalog, AdminWorldHooks hooks);
    bool load_world(std::string &error);
    std::optional<AdminSpec> snapshot_binding() const;
    std::string client_scene() const;
    const std::vector<AdminTuning> &stored_tuning() const { return tuning_; }
    std::int64_t revision() const { return revision_; }
    using Deliver = std::function<void(const AdminResult &)>;
    void poll_spawn(AdminClock::time_point now);
    std::optional<AdminResult> apply_admin_request(const AdminCommand &, const std::string &incarnation,
                                                   const std::string &boot, std::int64_t utc_ms,
                                                   Deliver deliver = {},
                                                   AdminClock::time_point started = AdminClock::now());

  private:
    struct Object {
        int handle;
        AdminPlacement placement;
    };
    struct Completed {
        std::string fingerprint;
        AdminResult result;
    };
    enum class Preparation { ready, missing, failed, timed_out };
    struct PendingSpawn {
        std::shared_future<AdminNpcAsset> asset;
        AdminClock::time_point deadline;
        std::function<AdminResult(Preparation)> finish;
        Deliver deliver;
    };
    std::optional<PendingSpawn> pending_;
    std::vector<std::shared_future<AdminNpcAsset>> late_;
    std::filesystem::path path_;
    std::string zone_, scene_, world_{"default"};
    std::int64_t revision_{};
    AdminCatalog catalog_;
    AdminWorldHooks hooks_;
    std::vector<AdminSpec> specs_;
    std::vector<AdminTuning> tuning_;
    common::DotnetDictionary<std::string, Object, common::DotnetRuntime::unity_mono> objects_;
    std::unordered_map<std::string, Completed> completed_;
    std::deque<std::string> completed_order_;
    bool apply(const AdminDocument &, std::string &error);
    AdminDocument snapshot(bool transient, std::int64_t now);
};
} // namespace seamless::zone
