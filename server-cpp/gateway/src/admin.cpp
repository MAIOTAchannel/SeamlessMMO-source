/**
 * @file admin.cpp
 * @brief 管理者(admin)コマンドの中継・ワールド保存/読込・プレイヤー転送を扱うゲートウェイ側ランタイム。
 * 管理者セッションからの AdminRequestPacket を検証し、ゲートウェイ内で完結する操作は AdminStore で処理し、
 * ゾーン権威の操作は対象ゾーンへ ZoneAdminCommandPacket として転送して結果を管理者へ返す。
 */

#include <seamless/gateway/admin.hpp>
#include <seamless/gateway/admin_store.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <packets.hpp>
#include <set>

namespace seamless::gateway {
namespace {
using namespace netpacket::packets;
using namespace gameshared;
using namespace std::chrono_literals;
namespace json = boost::json;

/**
 * @brief ゾーンへ転送済みで結果待ちの管理者コマンド。
 * @note owner / generation は転送時点のセッションの所有権フェンシングトークンと再接続世代で、
 *       応答時に一致しなければ結果は破棄される(current() 参照)。
 */
struct PendingCommand {
    std::shared_ptr<GatewaySession> session;
    std::shared_ptr<const ZoneConnection> zone;
    AdminRequestPacket request;
    common::AuthTime deadline;
    std::int64_t owner, generation;
};
/**
 * @brief ゾーンマネージャのトポロジ応答から取り込んだ、1ゾーンインスタンスの接続先情報。
 * @note expires を過ぎたエントリは list_zones や転送先解決で無視される。
 */
struct TopologyEntry {
    std::string manager, name;
    Endpoint endpoint;
    std::int32_t id;
    std::int64_t generation;
    common::AuthTime expires;
};
/**
 * @brief 未登録のゾーンへ接続して開始した管理者によるプレイヤー転送の待ち状態。
 * @note 対象ゾーンの登録完了(または deadline 超過)で解決される。キーは対象セッションID。
 */
struct PendingTopologyTransfer {
    std::shared_ptr<GatewaySession> target, admin;
    std::string request_id;
    TopologyEntry expected;
    common::AuthTime deadline;
};
template<class T> using Ordered = common::DotnetDictionary<std::string, T, common::DotnetRuntime::net10>;
}

/**
 * @brief 管理者機能の実行時状態(ワールドストア・許可リスト・保留コマンド・トポロジキャッシュ)。
 * @note Start::transient_state で生成され Stop::transient_state で破棄される。
 *       許可リストは設定 admin_user_ids(カンマ区切り)から作られ、空要素・256 UTF-16 単位超・NUL/CR/LF 含みは無視される。
 */
class AdminRuntime {
public:
    explicit AdminRuntime(Ports &p)
        : store(p.config.admin_world_store.empty() ? "admin-worlds" : p.config.admin_world_store,
                p.config.admin_build_queue) {
        std::string_view raw = p.config.admin_user_ids;
        while (!raw.empty()) {
            const auto comma = raw.find(',');
            const auto entry = trim(raw.substr(0, comma));
            if (!entry.empty() && utf16_length(entry) <= 256 && entry.find_first_of(std::string_view("\0\r\n", 3)) == entry.npos)
                allowlist.emplace(entry);
            if (comma == raw.npos) break;
            raw.remove_prefix(comma + 1);
        }
    }
    AdminStore store;
    std::set<std::string, std::less<>> allowlist;
    Ordered<PendingCommand> commands;
    Ordered<TopologyEntry> topology;
    Ordered<PendingTopologyTransfer> transfers;
    std::future<zone_rpc::RuntimeZoneTopologyReply> refresh;
    common::AuthTime next_refresh{minimum_utc};
};

namespace {
/**
 * @brief 管理者クライアントへ AdminResultPacket(結果応答)を制御送信する。
 * @param p ポート群。
 * @param peer 送信先のクライアントピア。
 * @param id 対応する要求ID。
 * @param ok 成功したか。
 * @param code 失敗時のエラーコード。
 * @param message 補足メッセージ。
 * @param world 対象ワールドID。
 * @param revision ワールドのリビジョン(未指定は -1)。
 * @param payload JSON 文字列のペイロード。
 */
void result(Ports &p, PeerKey peer, const std::string &id, bool ok, std::string code = {},
            std::string message = {}, std::string world = {}, std::int64_t revision = -1,
            std::string payload = {}) {
    p.send_control(peer, AdminResultPacket{id, ok, std::move(code), std::move(message), std::move(world),
                                           revision, std::move(payload)});
}

/**
 * @brief セッションがまだ現在のクライアント接続として登録されているかを返す。
 */
bool current(Ports &p, const GatewaySession &s) {
    return p.state.sessions.find_by_client(s.client_peer) == &s;
}
/**
 * @brief 保留コマンドの発行元セッションが現在も有効か返す。
 * @note 接続の存続に加え、所有権フェンシングトークンと再接続世代が発行時と一致することも要求する。
 */
bool current(Ports &p, const PendingCommand &command) {
    const auto &s = *command.session;
    return current(p, s) && s.ownership_fencing_token == command.owner &&
           s.remote_attempt_generation == command.generation;
}
/**
 * @brief 保留トポロジ転送の対象・管理者の両セッションがともに有効か返す。
 */
bool current(Ports &p, const PendingTopologyTransfer &transfer) {
    return current(p, *transfer.target) && current(p, *transfer.admin);
}
/**
 * @brief セッションが現在接続しているゾーン接続を返す。
 * @return 現行登録のゾーンなら接続、未接続または登録が古い場合は nullptr。
 */
std::shared_ptr<const ZoneConnection> session_zone(Ports &p, const GatewaySession &s) {
    auto zone = s.zone_peer ? p.state.zones.retain_by_peer(*s.zone_peer) : nullptr;
    return zone && is_current_zone_registration(p, *zone) ? zone : nullptr;
}

/**
 * @brief 要求が指す対象ゾーン接続を解決する。
 * @param error 解決失敗時の理由("NotFound" または "StaleTarget")を受け取る。
 * @return 対象ゾーン。対象指定が全て空なら要求者セッションの現在ゾーン。見つからない/古い場合は nullptr。
 * @note ゾーン名・起動ライフサイクルIDが登録内容と食い違う場合は StaleTarget とする。
 */
std::shared_ptr<const ZoneConnection> target_zone(Ports &p, const AdminRequestPacket &r,
                                                  const GatewaySession &s, std::string &error) {
    error = "NotFound";
    if (r.target_zone_name.empty() && r.target_zone_instance_id.empty() && r.target_zone_boot_lifecycle_id.empty())
        return session_zone(p, s);
    if (!is_admin_identifier(r.target_zone_instance_id) || !is_admin_identifier(r.target_zone_boot_lifecycle_id))
        return {};
    auto zone = p.state.zones.retain_by_manager(r.target_zone_instance_id);
    if (!zone || !is_current_zone_registration(p, *zone)) return {};
    if (zone->zone_name != r.target_zone_name || zone->boot_lifecycle_id != r.target_zone_boot_lifecycle_id) {
        error = "StaleTarget";
        return {};
    }
    return zone;
}

/**
 * @brief 管理者コマンドを対象ゾーンへ転送し、結果待ちとして保留コマンドに登録する。
 * @note 対象が権威ゾーンでなければ即座に失敗を返す。同一セッション・同一 request_id が処理中なら
 *       RequestInProgress で拒否する。保留の期限は 15 秒で、送信に失敗した場合は登録を取り消して ZoneUnavailable を返す。
 */
void forward(Ports &p, const std::shared_ptr<GatewaySession> &s, const AdminRequestPacket &r) {
    std::string error;
    const auto zone = target_zone(p, r, *s, error);
    if (!zone) {
        result(p, s->client_peer, r.request_id, false, error, "The target zone is not authoritative.");
        return;
    }
    for (const auto &row : p.admin->commands) {
        if (row.second.session == s && row.second.request.request_id == r.request_id) {
            result(p, s->client_peer, r.request_id, false, "RequestInProgress", "That request id is already in progress for this session.");
            return;
        }
    }
    const auto nonce = admin_guid(p.entropy);
    p.admin->commands.insert_or_assign(nonce, PendingCommand{s, zone, r, p.clock.utc() + 15s,
                                        s->ownership_fencing_token, s->remote_attempt_generation});
    if (!p.send_control(zone->peer, ZoneAdminCommandPacket{r.request_id, s->user_id, r.operation,
          zone->zone_name, zone->zone_manager_id, zone->boot_lifecycle_id, r.expected_revision, r.payload_json, nonce})) {
        p.admin->commands.remove(nonce);
        result(p, s->client_peer, r.request_id, false, "ZoneUnavailable", "The target zone could not receive the command.");
    }
}

/**
 * @brief 対象セッションを転送中状態にし、転送開始時刻(モノトニック時計のナノ秒)を記録する。
 */
void begin_transfer(Ports &p, GatewaySession &target) {
    target.is_transfer_pending = true;
    target.transfer_start_time_ticks = std::chrono::duration_cast<std::chrono::nanoseconds>(
        p.clock.monotonic().time_since_epoch()).count();
}

/**
 * @brief TransferPlayer 操作を処理する。
 * @details payload の転送先座標・速度で PendingJoin を組み立てる。player_user_id が空なら管理者自身、
 * 指定があればこのゲートウェイに接続中のそのプレイヤーを対象とする。
 * 対象ゾーンが登録済みなら即座にハンドオフを開始する。未登録でトポロジキャッシュに有効なエントリがある場合は
 * そのゾーンへ接続して PendingTopologyTransfer に登録し、登録完了を待つ。
 * @note 失敗コード: InvalidRequest / NotFound / StaleTarget / ZoneUnavailable / NoAuthoritativeSource /
 *       SameInstance / TransferPending。
 */
void transfer_player(Ports &p, const std::shared_ptr<GatewaySession> &admin, const AdminRequestPacket &r) {
    auto parsed = admin_parse(r.payload_json);
    AdminTransferPlayerRequest transfer;
    if (!parsed || !admin_decode(*parsed, transfer)) {
        result(p, admin->client_peer, r.request_id, false, "InvalidRequest", "The transfer request is malformed.");
        return;
    }
    auto target = admin;
    if (!is_null_or_whitespace(transfer.player_user_id)) {
        target.reset();
        p.state.sessions.for_each_by_client([&](const GatewaySession &s) {
            if (!target && s.user_id == transfer.player_user_id)
                target = p.state.sessions.retain_by_client(s.client_peer);
        });
    }
    if (!target) {
        result(p, admin->client_peer, r.request_id, false, "NotFound", "The target player is not connected to this gateway.");
        return;
    }
    PendingJoin join;
    join.session = {target->session_id, target->auth_session_id, target->user_id};
    join.session_reference = target;
    join.owner_fencing_token = target->ownership_fencing_token;
    join.session_generation = target->remote_attempt_generation;
    join.spawn = {transfer.spawn_x, transfer.spawn_y, transfer.spawn_z};
    join.velocity = {transfer.velocity_x, transfer.velocity_y, transfer.velocity_z};

    std::string error;
    const auto destination = target_zone(p, r, *admin, error);
    if (!destination) {
        TopologyEntry entry;
        const bool found = p.admin->topology.try_get_value(r.target_zone_instance_id, entry);
        if (is_admin_identifier(r.target_zone_instance_id) && found && entry.expires > p.clock.utc() &&
            r.target_zone_name == entry.name && r.target_zone_boot_lifecycle_id.empty() &&
            target->zone_peer && !target->is_transfer_pending && !p.admin->transfers.contains_key(target->session_id)) {
            if (ensure_zone_connection(p, entry.endpoint, join)) {
                begin_transfer(p, *target);
                p.admin->transfers.insert_or_assign(target->session_id, PendingTopologyTransfer{
                    target, admin, r.request_id, entry, p.clock.utc() + 15s});
                return;
            }
            error = "ZoneUnavailable";
        }
        result(p, admin->client_peer, r.request_id, false, error, "The target zone is not authoritative.");
        return;
    }
    const auto source = session_zone(p, *target);
    if (!source)
        result(p, admin->client_peer, r.request_id, false, "NoAuthoritativeSource", "The target player has no authoritative source zone.");
    else if (source == destination)
        result(p, admin->client_peer, r.request_id, false, "SameInstance", "The target player is already in that zone instance.");
    else if (target->is_transfer_pending)
        result(p, admin->client_peer, r.request_id, false, "TransferPending", "The target player already has a transfer in progress.");
    else {
        begin_transfer(p, *target);
        complete_handoff(p, join, *target, *destination);
        result(p, admin->client_peer, r.request_id, true, {}, "TransferStarted");
    }
}

/**
 * @brief ゾーンマネージャからのトポロジ取得を駆動する(Stage::admin_refresh から毎ティック呼ばれる)。
 * @details 取得中の future があれば完了を確認し、完了していればトポロジキャッシュを置き換える。
 * 不正なエントリ(識別子・ID・世代・IP・ポート・期限が不正)は読み飛ばす。
 * 成功なら次回更新は 2 秒後、失敗なら 500 ミリ秒後。次回更新時刻に達していれば新しい問い合わせをゾーン問い合わせ
 * 用スレッドへ投入する(期限 2 秒)。
 */
void refresh(Ports &p) {
    auto &a = *p.admin;
    const auto now = p.clock.utc();
    if (a.refresh.valid()) {
        if (a.refresh.wait_for(0ms) != std::future_status::ready) return;
        try {
            const auto reply = a.refresh.get();
            a.topology.clear();
            for (const auto &entry : reply.zones()) {
                if (!is_admin_identifier(entry.manager_zone_id()) || !is_admin_identifier(entry.zone_name()) ||
                    entry.runtime_zone_id() <= 0 || entry.generation() <= 0 || is_null_or_whitespace(entry.ip()) ||
                    entry.port() < 1 || entry.port() > 65535 || entry.expires_unix_time_ms() <= admin_unix_ms(p.clock.utc()))
                    continue;
                // DateTimeOffset.FromUnixTimeMilliseconds rejects dates beyond year 9999.
                if (entry.expires_unix_time_ms() > 253402300799999LL)
                    throw std::out_of_range("Admin topology expiry exceeds DateTimeOffset range");
                const auto expires = common::AuthTime(std::chrono::milliseconds(entry.expires_unix_time_ms()));
                a.topology.insert_or_assign(entry.manager_zone_id(), TopologyEntry{entry.manager_zone_id(),
                    entry.zone_name(), {entry.ip(), static_cast<std::uint16_t>(entry.port())}, entry.runtime_zone_id(),
                    entry.generation(), expires});
            }
            a.next_refresh = now + 2s;
        } catch (const std::exception &) {
            a.next_refresh = now + 500ms;
        }
    }
    if (now < a.next_refresh || !p.placement) return;
    auto completion = std::make_shared<std::promise<zone_rpc::RuntimeZoneTopologyReply>>();
    auto future = completion->get_future();
    try {
        submit_zone_query(p, [completion, address = p.config.zone_manager_address,
                              deadline = std::chrono::steady_clock::now() + 2s](std::stop_token stop) {
            try {
                auto remaining = std::chrono::ceil<std::chrono::milliseconds>(deadline - std::chrono::steady_clock::now());
                if (remaining <= 0ms) throw std::runtime_error("Admin topology deadline elapsed");
                completion->set_value(placement_get_topology(address, remaining, stop));
            } catch (...) {
                completion->set_exception(std::current_exception());
            }
        });
        a.refresh = std::move(future);
    } catch (const std::exception &) {
        a.next_refresh = now + 500ms;
    }
}

/**
 * @brief 現在把握しているゾーンの一覧を JSON で返す。
 * @details 現行登録済みのゾーン接続を優先し、未登録でも期限内のトポロジキャッシュのエントリを補完する。
 * ゾーンインスタンスID(マネージャID)昇順で出力する。
 */
json::object list_zones(Ports &p) {
    std::map<std::string, json::object> rows;
    p.state.zones.for_each_by_manager([&](const ZoneConnection &zone) {
        if (is_current_zone_registration(p, zone))
            rows[zone.zone_manager_id] = {{"ZoneName", zone.zone_name}, {"ZoneInstanceId", zone.zone_manager_id},
                {"BootLifecycleId", zone.boot_lifecycle_id}, {"ZoneGeneration", zone.zone_generation}, {"ZoneId", zone.zone_id}};
    });
    for (const auto &[manager, row] : p.admin->topology) {
        if (row.expires > p.clock.utc() && !rows.contains(manager))
            rows[manager] = {{"ZoneName", row.name}, {"ZoneInstanceId", manager}, {"BootLifecycleId", ""},
                             {"ZoneGeneration", row.generation}, {"ZoneId", row.id}};
    }
    json::array zones;
    for (auto &[manager, row] : rows) zones.push_back(std::move(row));
    return {{"Zones", std::move(zones)}};
}

/**
 * @brief AdminOperation の数値(添字)に対応する操作名。get_capabilities の応答にも使う。
 */
constexpr std::string_view operation_names[] = {
    "ListZones", "GetCapabilities", "GetCatalog", "GetSnapshot", "Observe", "TransferPlayer",
    "SpawnNpc", "UpdateWorldObject", "DeleteWorldObject", "UpdateEnemyTuning", "SaveWorld",
    "LoadWorld", "BuildWorld", "BuildStatus", "ListWorlds", "GetWorldMetadata"};
/**
 * @brief 操作が expected_revision(ライブなワールドのリビジョン)を必須とするか返す。
 * @note spawn_npc から load_world までの範囲が対象。
 */
constexpr bool needs_revision(AdminOperation operation) {
    return operation >= AdminOperation::spawn_npc && operation <= AdminOperation::load_world;
}

/**
 * @brief AdminRequestPacket を処理する入口。
 * @details 要求形式と管理者許可リスト(開発トークンのセッションは不可)を検証し、必要なら expected_revision を検査する。
 * ListZones / GetCapabilities / ワールド一覧・メタデータ・ビルド・ビルド状態は
 * ゲートウェイ内で応答する。TransferPlayer は transfer_player で処理する。
 * LoadWorld は AdminStore で読み出したドキュメントを payload にしたうえでゾーンへ転送する。それ以外はゾーンへ転送する。
 */
void request(Ports &p, PeerKey peer, AdminRequestPacket r) {
    auto s = p.state.sessions.retain_by_client(peer);
    if (!s) return;
    if (!is_admin_request_id(r.request_id) || !is_admin_payload_json(r.payload_json) || r.operation < 0 ||
        static_cast<std::size_t>(r.operation) >= std::size(operation_names)) {
        result(p, peer, {}, false, "InvalidRequest", "The admin request is malformed.");
        return;
    }
    if (s->is_development_token_session || !p.admin->allowlist.contains(s->user_id)) {
        result(p, peer, r.request_id, false, "Unauthorized", "This authenticated session is not an administrator.");
        return;
    }
    r.admin_user_id = s->user_id;
    const auto operation = static_cast<AdminOperation>(r.operation);
    if (needs_revision(operation) && r.expected_revision < 0) {
        result(p, peer, r.request_id, false, "ExpectedRevisionRequired",
               operation == AdminOperation::load_world ? "Load requires a live world revision." :
                                                         "This operation requires a live world revision.");
        return;
    }
    switch (operation) {
    case AdminOperation::list_zones:
        result(p, peer, r.request_id, true, {}, {}, {}, -1, admin_json(list_zones(p)));
        return;
    case AdminOperation::get_capabilities: {
        json::array operations, revisions;
        for (std::size_t i = 0; i < std::size(operation_names); ++i) {
            operations.emplace_back(operation_names[i]);
            if (needs_revision(static_cast<AdminOperation>(i))) revisions.emplace_back(operation_names[i]);
        }
        result(p, peer, r.request_id, true, {}, "Capabilities", {}, -1,
               admin_json(json::object{{"Operations", std::move(operations)}, {"RequiresExpectedRevision", std::move(revisions)}}));
        return;
    }
    case AdminOperation::transfer_player:
        transfer_player(p, s, r);
        return;
    case AdminOperation::list_worlds:
    case AdminOperation::get_world_metadata:
    case AdminOperation::build_world:
    case AdminOperation::build_status:
    case AdminOperation::load_world: {
        auto response = p.admin->store.request(p.clock, p.entropy, operation, r.payload_json);
        if (operation == AdminOperation::load_world && response.error.empty()) {
            r.payload_json = std::move(response.payload);
            break;
        }
        const bool succeeded = response.error.empty();
        result(p, peer, r.request_id, succeeded, std::move(response.error), std::move(response.message),
               std::move(response.world), response.revision, std::move(response.payload));
        return;
    }
    default: break;
    }
    forward(p, s, r);
}

/**
 * @brief ゾーンからの ZoneAdminResultPacket を保留コマンドと突き合わせ、管理者へ結果を返す。
 * @note 要求ID・応答元ピア・ゾーン登録・セッション有効性のいずれかが合わなければ無視する。
 * SaveWorld が成功した場合は AdminStore::save_snapshot で保存した結果を返す。
 * LoadWorld が成功しても、ライブリビジョンが expected_revision を超えて進んでいなければ StaleLoadRevision とする。
 */
void zone_result(Ports &p, PeerKey peer, const ZoneAdminResultPacket &r) {
    PendingCommand command;
    if (!p.admin->commands.try_get_value(r.command_nonce, command) || command.request.request_id != r.request_id || command.zone->peer != peer ||
        !is_current_zone_registration(p, *command.zone) || !current(p, command)) return;
    auto pending = std::move(command);
    p.admin->commands.remove(r.command_nonce);
    const auto client = pending.session->client_peer;
    const auto operation = static_cast<AdminOperation>(pending.request.operation);
    if (r.succeeded && operation == AdminOperation::save_world) {
        auto saved = p.admin->store.save_snapshot(p.clock, p.entropy, r.request_id, pending.zone->zone_name,
                      pending.request.payload_json, r.world_id, r.world_revision, r.payload_json);
        const bool succeeded = saved.error.empty();
        result(p, client, r.request_id, succeeded, std::move(saved.error), std::move(saved.message),
               std::move(saved.world), saved.revision, std::move(saved.payload));
    } else if (r.succeeded && operation == AdminOperation::load_world && r.world_revision <= pending.request.expected_revision) {
        result(p, client, r.request_id, false, "StaleLoadRevision", "The zone did not advance its live revision.");
    } else {
        result(p, client, r.request_id, r.succeeded, r.error_code, r.message, r.world_id, r.world_revision, r.payload_json);
    }
}

/**
 * @brief ゾーンからのワールドオブジェクト状態(AdminObjectStatePacket)を、そのゾーンに接続中の全クライアントへ中継する。
 * @note 送信元が現行登録のゾーンでない、またはフィールド検証に失敗した場合は破棄する。
 */
void object_state(Ports &p, PeerKey peer, const AdminObjectStatePacket &packet) {
    const auto *source = p.state.zones.find_by_peer(peer);
    if (!source || !is_current_zone_registration(p, *source) || packet.entity_id <= 0 ||
        !is_admin_identifier(packet.object_id) || !is_admin_catalog_key(packet.prefab_id) ||
        packet.world_revision < 0) return;
    netpacket::NetDataWriter writer;
    write_packet_or_throw(writer, packet);
    for (auto &recipient : p.state.sessions.entries_by_client())
        if (recipient.zone_peer == peer) send_zone_payload(recipient, writer.bytes(), p.send, p.disconnect);
}

/**
 * @brief 期限切れの保留コマンドと保留トポロジ転送を取り除き、管理者へ ZoneTimeout を通知する(Stage::admin_timeout)。
 */
void sweep(Ports &p) {
    const auto now = p.clock.utc();
    auto &a = *p.admin;
    std::vector<std::string> expired;
    for (const auto &[key, command] : a.commands)
        if (command.deadline <= now) expired.push_back(key);
    for (const auto &key : expired) {
        auto command = a.commands.at(key);
        a.commands.remove(key);
        if (current(p, command)) result(p, command.session->client_peer, command.request.request_id, false,
                                      "ZoneTimeout", "The zone did not complete the admin command in time.");
    }
    expired.clear();
    for (const auto &[key, transfer] : a.transfers)
        if (transfer.deadline <= now) expired.push_back(key);
    for (const auto &key : expired) {
        auto transfer = a.transfers.at(key);
        a.transfers.remove(key);
        if (!current(p, transfer)) continue;
        transfer.target->is_transfer_pending = false;
        result(p, transfer.admin->client_peer, transfer.request_id, false, "ZoneTimeout", "The selected zone did not register in time.");
    }
}
}

bool accept_pending_admin_topology_transfer(Ports &p, const PendingJoin &join, const ZoneConnection &zone) {
    PendingTopologyTransfer transfer;
    if (!p.admin || !p.admin->transfers.try_get_value(join.session.session_id, transfer)) return true;
    if (current(p, transfer) && zone.zone_manager_id == transfer.expected.manager &&
        zone.zone_name == transfer.expected.name && zone.zone_generation == transfer.expected.generation) return true;
    p.admin->transfers.remove(join.session.session_id);
    transfer.target->is_transfer_pending = false;
    if (current(p, transfer)) result(p, transfer.admin->client_peer, transfer.request_id, false,
                                    "StaleTarget", "The registering zone did not match the selected topology.");
    return false;
}

void complete_pending_admin_topology_transfer(Ports &p, const PendingJoin &join, bool started) {
    PendingTopologyTransfer transfer;
    if (!p.admin || !p.admin->transfers.try_get_value(join.session.session_id, transfer)) return;
    p.admin->transfers.remove(join.session.session_id);
    if (!current(p, transfer)) return;
    if (!started) transfer.target->is_transfer_pending = false;
    result(p, transfer.admin->client_peer, transfer.request_id, started, started ? "" : "StaleTarget",
           started ? "TransferStarted" : "The transfer source changed before the target registered.");
}

void register_admin(Ports &p) {
    p.on(Start::transient_state, [&p] { p.admin = std::make_shared<AdminRuntime>(p); });
    p.on(Stop::transient_state, [&p] { p.admin.reset(); });
    p.on(Stage::admin_refresh, [&p] { if (p.admin) refresh(p); });
    p.on(Stage::admin_timeout, [&p] { if (p.admin) sweep(p); });
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        p.subscribe<AdminRequestPacket>(side, 1, [&p](PacketSource src, const AdminRequestPacket &packet) {
            if (p.admin) request(p, src.peer, packet);
        });
        p.subscribe<ZoneAdminResultPacket>(side, 1, [&p](PacketSource src, const ZoneAdminResultPacket &packet) {
            if (p.admin) zone_result(p, src.peer, packet);
        });
        p.subscribe<AdminObjectStatePacket>(side, 1, [&p](PacketSource src, const AdminObjectStatePacket &packet) {
            object_state(p, src.peer, packet);
        });
    }
}
}
