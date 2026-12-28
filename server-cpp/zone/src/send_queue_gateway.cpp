/**
 * @file send_queue_gateway.cpp
 * @brief ゲートウェイ(GatewaySession)への送信キュー投入と、可視性(Interest)・ゴースト提示・
 *        ゾーン間遷移要求のディスパッチを実装する。
 *
 * @note ここの処理はいずれもゲームスレッドから呼ばれる前提で、実際のネットワーク送信は
 *       GatewaySession 側のキューに積むだけである。
 */
#include "seamless/zone/send_queue_gateway.hpp"
namespace seamless::zone {
/** @brief 認証済みのゲートウェイピアを列挙順のまま返す。 */
std::vector<lnl::NetPeer> GatewaySession::visibility_gateway_peers() const {
    std::vector<lnl::NetPeer> result;
    for (auto peer : authenticated_)
        result.push_back(peer);
    return result;
}
/** @brief 可視性/ゲームプレイ用ペイロードを指定ピアへ送る(送信可否はマネージャの戻り値)。 */
bool GatewaySession::send_visibility_payload(lnl::NetPeer peer, const Payload &payload, unsigned channel,
                                             lnl::DeliveryMethod method) {
    return manager_.send(peer, payload, channel, method);
}
/** @brief 宛先セッション付きパケットを順に送る。snapshot 指定のものはスナップショット経路、他は通常のターゲット送信。 */
void send_targeted(GatewaySession &gateway, std::span<const TargetedPayload> packets) {
    for (auto &p : packets) {
        if (p.snapshot)
            gateway.send_snapshot(p.session, p.payload);
        else
            gateway.send_targeted(p.session, p.payload);
    }
}
/**
 * @brief 可視性判定の対象アクターを列挙する(プレイヤー → NPC → ゴーストの順)。
 * @details プリウォーム中のセッションは除外する。@p lookup で姿勢が取れないIDは含めない。
 * @param lookup ID→姿勢の取得関数。id・kind・prefab は本関数で上書きする。
 * @param result 出力(先にクリアされる)。
 */
void GatewayInterest::actors(const Lookup &lookup, std::vector<InterestActor> &result) {
    result.clear();
    auto &entities = gateway_.entities();
    result.reserve(entities.sessions.count() + entities.npcs.count() + entities.ghosts.count());
    auto add = [&](int id, VisibleKind kind, const std::string &type) {
        if (auto a = lookup(id)) {
            a->id = id;
            a->kind = kind;
            a->prefab = type;
            result.push_back(std::move(*a));
        }
    };
    for (auto &[sid, id] : entities.sessions)
        if (!entities.prewarmed.contains(sid))
            add(id, VisibleKind::player, "Entity/Player");
    for (auto &[id, type] : entities.npcs)
        add(id, VisibleKind::npc, type);
    for (auto &[id, type] : entities.ghosts)
        add(id, VisibleKind::ghost, type);
}
/**
 * @brief セッションの視点情報(視界距離・人数上限・有効な観測指定)を組み立てる。
 * @details 設定(set_settings 済み)が無いセッションは空を返す。観測(observe)は期限内のものだけ付与し、
 *          期限切れ(expires_at < now)ならここで削除する。
 */
std::optional<InterestViewer> GatewayInterest::viewer(const std::string &sid, int id, float now) {
    auto it = settings_.find(sid);
    if (it == settings_.end())
        return {};
    InterestViewer v{sid, id, it->second.distance, it->second.cap};
    auto o = observations_.find(sid);
    if (o != observations_.end()) {
        if (o->second.expires_at >= now)
            v.observation = o->second;
        else
            observations_.erase(o);
    }
    return v;
}
/** @brief プリウォーム中でない全セッションの視点で可視性を再計算し、差分パケットを送る。 */
void GatewayInterest::refresh_interest(const Lookup &lookup, float now) {
    auto &entities = gateway_.entities();
    viewers_.clear();
    viewers_.reserve(entities.sessions.count());
    for (auto &[sid, id] : entities.sessions)
        if (!entities.prewarmed.contains(sid))
            if (auto v = viewer(sid, id, now))
                viewers_.push_back(std::move(*v));
    actors(lookup, actors_);
    grid_.refresh_interest(actors_, viewers_, now, packets_);
    send_targeted(gateway_, packets_);
}
/**
 * @brief プレイヤーの可視性設定を反映し、そのセッションだけ即時に再計算して送る。
 * @details 視界距離は [0, max_distance]、人数上限は [0, max_players] にクランプする。
 *          エンティティIDに一致するプリウォーム中でないセッションが無ければ何もしない。
 */
void GatewayInterest::set_settings(const wire::NetworkPackets::Entity::PlayerInterestSettingsPacket &p,
                                   const Lookup &lookup, float now) {
    auto &entities = gateway_.entities();
    for (auto &[sid, id] : entities.sessions)
        if (id == p.entity_id && !entities.prewarmed.contains(sid)) {
            settings_[sid] = {clamp(p.visibility_distance, 0.f, max(0.f, max_distance)),
                              clamp(p.max_other_players, 0, max(0, max_players))};
            actors(lookup, actors_);
            send_targeted(gateway_, grid_.refresh_session(actors_, *viewer(sid, id, now), now));
            return;
        }
}
/** @brief 観測(別視点での可視化)指定を記録する。半径は [1, 500] にクランプし、有効期限は now + 2 秒。 */
void GatewayInterest::observe(const std::string &sid, Vec3 center, float radius, float now) {
    observations_[sid] = {center, clamp(radius, 1.f, 500.f), now + 2.f};
}
/** @brief セッション退出に伴い、観測・設定・グリッド上の視点を消し、エンティティ削除を通知する。 */
void GatewayInterest::leave(const std::string &session, int id) {
    observations_.erase(session);
    settings_.erase(session);
    grid_.leave(session);
    send_targeted(gateway_, grid_.unregister_entity(id));
}
/** @brief ゴースト制御パケットを符号化し、指定したゲートウェイピアへ reliable_ordered(チャンネル1)で送る。 */
void send_ghost_controls(GatewaySession &gateway, std::span<const lnl::NetPeer> peers,
                         std::span<const GhostControl> packets) {
    for (auto &p : packets) {
        auto bytes = std::visit([](auto &packet) { return encode_gameplay(packet); }, p);
        for (auto peer : peers)
            gateway.send_visibility_payload(peer, bytes, 1, lnl::DeliveryMethod::reliable_ordered);
    }
}
/** @brief 接続が最も古い(policy_key が最小の)ゲートウェイピアを返す。ピアが無ければ空。 */
std::optional<lnl::NetPeer> primary_gateway(std::span<const lnl::NetPeer> peers) {
    const auto it = std::ranges::min_element(peers, {}, &lnl::NetPeer::policy_key);
    if (it == peers.end())
        return {};
    return *it;
}
/**
 * @brief ゲームプレイパケットを宛先種別に従って送る。
 * @details peer: 指定ピアのみ。broadcast: 全ピア。except_peer: 指定ピア以外の全ピア。
 * @param peers 接続中のピア(順序つき)。
 */
void dispatch_gameplay(GatewaySession &gateway, std::span<const lnl::NetPeer> peers,
                       const OutgoingPacket &p) {
    if (p.target == NetworkTargetKind::peer)
        gateway.send_visibility_payload(p.peer, p.payload, p.channel, p.method);
    else
        for (auto peer : peers) {
            if (p.target == NetworkTargetKind::broadcast ||
                (p.target == NetworkTargetKind::except_peer && peer != p.peer))
                gateway.send_visibility_payload(peer, p.payload, p.channel, p.method);
        }
}
/**
 * @brief ゴーストを提示対象から外す。
 * @details ゴースト一覧に無ければ何もしない。あれば可視性グリッドから削除を通知し、
 *          表示用に確保した登録(世代が一致するもの)をレジストリから解放する。
 */
void GhostPresentation::erase(int id) {
    if (!gateway_.entities().ghosts.remove(id))
        return;
    send_targeted(gateway_, interest_.unregister_entity(id));
    auto pose = registry_.find({id});
    auto it = display_generations_.find(id);
    if (it != display_generations_.end()) {
        if (pose && pose->generation == it->second)
            registry_.release({id}, false);
        display_generations_.erase(it);
    }
}
/** @brief セッションに紐づくゴーストストリームを廃止し、そのゴーストを提示から外す。 */
void GhostPresentation::remove_session(const std::string &session) {
    if (auto id = streams_.session_entity(session)) {
        streams_.retire(*id);
        erase(*id);
    }
}
/** @brief ストリーム側で期限切れと判定されたゴーストを提示から外す。 */
void GhostPresentation::sweep(float now) {
    for (int id : streams_.sweep(now))
        erase(id);
}
/** @brief 現行の送信元ピアからのゴースト削除通知を受け、ストリームが受理したら提示から外す。 */
void GhostPresentation::receive(lnl::NetPeer peer, const GhostRemove &p) {
    if (streams_.receive(p, gateway_.current_outbox_peer(peer)))
        erase(p.entity_id);
}
/**
 * @brief 他ゾーンからのゴースト更新を受け取り、表示用エンティティの生成・移動を行う。
 * @details 次の場合は無視する: 現行の送信元ピアでない / 自ゾーン発のゴースト(source_zone_id == zone)。
 *          同じセッションIDが自ゾーンで接続済み(プリウォーム中でない)ならゴーストは破棄して終了する。
 *          ストリームの判定が reject / heartbeat なら何もせず、replace なら既存ゴーストを一度消して作り直す。
 *          世代だけが変わり同じエンティティが続く場合は apply になり、消さずに更新する。
 *          新規作成時はプレハブの有無とレジストリ登録に成功した場合のみ生成する。
 *          既存の更新では位置を反映し、可視性グリッド経由で周囲へ移動スナップショットを配る。
 *          停止した時の更新は、送信元が静止中の再送を間引くため、距離による間引きをせず全員へ配る。
 *          表示用の登録の世代が変わっていた場合はゴーストを廃止して消す。
 * @param zone 自ゾーンのID。
 * @param now 非スケール時間(秒)。
 * @param frame 現在のフレーム番号。
 */
void GhostPresentation::receive(lnl::NetPeer peer, const GhostUpdate &p, int zone, float now,
                                std::uint32_t frame) {
    if (!gateway_.current_outbox_peer(peer) || zone == p.source_zone_id)
        return;
    auto &entities = gateway_.entities();
    if (!p.session_id.empty() && entities.sessions.contains_key(p.session_id) &&
        !entities.prewarmed.contains(p.session_id)) {
        remove_session(p.session_id);
        return;
    }
    const bool stopped = streams_.comes_to_rest(p);
    auto decision = streams_.receive(p, true, zone, false, now);
    if (decision == GhostDecision::reject || decision == GhostDecision::heartbeat)
        return;
    if (decision == GhostDecision::replace)
        erase(p.entity_id);
    Vec3 pos{p.x, p.y, p.z}, velocity{p.velocity_x, p.velocity_y, p.velocity_z};
    bool create = !entities.ghosts.contains_key(p.entity_id);
    if (create) {
        if ((prefab_available_ && !prefab_available_(p.entity_type)) || !registry_.register_entity({p.entity_id})) {
            streams_.retire(p.entity_id);
            return;
        }
        entities.ghosts.insert_or_assign(p.entity_id, p.entity_type);
        display_generations_[p.entity_id] = registry_.find({p.entity_id})->generation;
        interest_.register_entity(p.entity_id);
    }
    auto display = registry_.find({p.entity_id});
    if (!display || display->generation != display_generations_.at(p.entity_id)) {
        streams_.retire(p.entity_id);
        erase(p.entity_id);
        return;
    }
    display->position = pos;
    if (!create)
        interest_.publish_to({MovementEmission::Kind::update, p.entity_id, pos, velocity, stopped}, frame,
                             [&](const std::string &target, const Payload &payload) {
                                 gateway_.send_snapshot(target, payload);
                             },
                             p.snapshot_sequence);
}
/**
 * @brief 自ゾーンのエンティティの姿勢を、ゲートウェイ経由で隣接ゾーンへ配信する。
 * @details 配信先に新しいピアが加わった時は、間引き中の静止エンティティも含めて全件を送り直す。
 */
void GhostPresentation::publish(float now, int zone, const GhostEpoch &epoch, const OwnedPose &lookup) {
    auto peers = gateway_.visibility_gateway_peers();
    if (peers.empty() || !streams_.broadcast_due(now))
        return;
    if (single_gateway)
        peers = {*primary_gateway(peers)};
    if (std::ranges::any_of(peers, [&](const auto &peer) {
            return std::ranges::find(publish_targets_, peer) == publish_targets_.end();
        }))
        streams_.republish();
    publish_targets_ = peers;
    auto &entities = gateway_.entities();
    std::vector<OwnedGhost> actors;
    auto add = [&](int id, const std::string &type, const std::string &sid) {
        if (auto a = lookup(id)) {
            a->pose.entity_id = id;
            a->pose.entity_type = type;
            a->pose.session_id = sid;
            a->pose.snapshot_sequence = interest_.sequence(id);
            actors.push_back(std::move(*a));
        }
    };
    if (!epoch.manager.empty() && epoch.generation > 0) {
        for (auto &[sid, id] : entities.sessions)
            if (!entities.prewarmed.contains(sid))
                add(id, "Entity/Player", sid);
        for (auto &[id, type] : entities.npcs)
            add(id, type, {});
    }
    send_ghost_controls(gateway_, peers, streams_.publish(now, true, zone, epoch, actors));
}
bool dispatch_route(GatewaySession &gateway, const RouteAction &a, const BoundaryVitals &v) {
    if (a.kind == RouteKind::cancel)
        return gateway.cancel_prewarm(a.actor.session);
    if (a.kind != RouteKind::npc_transfer)
        return gateway.request_transfer(a.actor.session, a.target, a.kind == RouteKind::prewarm,
                                        a.actor.position, a.actor.velocity, v.player_health);
    auto &npcs = gateway.entities().npcs;
    if (a.target.find_first_not_of(" \t\r\n") == std::string::npos || !npcs.contains_key(a.actor.id))
        return false;
    auto peers = gateway.visibility_gateway_peers();
    if (peers.empty())
        return false;
    auto p = a.actor.position, vel = a.actor.velocity;
    wire::NpcTransferPacket packet{
        a.target, npcs.at(a.actor.id), p.x,          p.y,      p.z,      vel.x, vel.y,
        vel.z,    v.remaining,         v.npc_health, v.damage, v.faction};
    gateway.send_visibility_payload(peers.front(), encode_gameplay(packet), 1,
                                    lnl::DeliveryMethod::reliable_ordered);
    return true; // Unity RequestNpcTransfer succeeds once sent to the selected peer.
}
} // namespace seamless::zone
