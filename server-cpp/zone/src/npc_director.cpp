/**
 * @file npc_director.cpp
 * @brief NPC(敵)の管理対象集合と、レガシー方式の初期スポーン位置決定を実装する。
 *
 * NpcDirector は管理対象ID(managed_)・自ゾーンが所有するID(owned_)・静止済みID(settled_)を
 * .NET互換のハッシュ集合/辞書(列挙順がUnity Mono実装と一致する)で保持し、
 * late() で毎フレームの移動通知(MovementEmission)を生成する。
 */
#include "seamless/zone/npc_director.hpp"

namespace seamless::zone {
/**
 * @brief 地面コライダー群から、NPCをスポーンさせる領域を決定する。
 * @details 有効(enabled && active)で、トリガーでなく、短辺が .001 より大きく、かつ高さが短辺以下の
 *          コライダーのうち、XZ面積が最大のものを選ぶ。領域の中心は天面中心の 1.5 上、
 *          半径は max(0, 短辺/2 - 0.5)。条件を満たすものが無ければ @p result をそのまま返す。
 * @param ground 地面候補のバウンディング情報。
 * @param result 候補が無いときに返すフォールバック領域。
 * @return 決定したスポーン領域。
 */
NpcSpawnArea NpcDirector::resolve_spawn_area(std::span<const NpcGroundBounds> ground, NpcSpawnArea result) {
    float largest = 0;
    for (const auto &b : ground) {
        float narrow = min(b.size.x, b.size.z);
        if (!b.enabled || !b.active || b.trigger || narrow <= .001f || b.size.y > narrow)
            continue;
        float area = b.size.x * b.size.z;
        if (area <= largest)
            continue;
        largest = area;
        result = {{b.center.x, (b.center.y + b.size.y * .5f) + 1.5f, b.center.z},
                  max(0.f, narrow * .5f - .5f)};
    }
    return result;
}
/**
 * @brief スポーン領域内の円内一様乱数から次のスポーン位置を返す(高さは領域中心のまま)。
 * @param area スポーン領域。
 * @param random 乱数源(状態が進む)。
 */
Vec3 NpcDirector::next_legacy_spawn(NpcSpawnArea area, Random &random) {
    auto v = random.inside_unit_circle();
    return area.center + Vec3{v.x * area.radius, 0, v.y * area.radius};
}
void NpcDirector::register_managed(int id, bool owned) {
    managed_.insert_or_assign(id, true);
    if (owned)
        owned_.add(id);
}
/**
 * @brief レガシー方式で @p count 体のNPCを確保し、成功したものを自ゾーン所有として管理対象に登録する。
 * @param allocate プレハブ名("Entity/Enemy")と位置を受け取り、確保したIDを返す関数。失敗時は空のoptional。
 */
void NpcDirector::spawn_legacy(NpcSpawnArea area, Random &random,
                               const std::function<std::optional<int>(std::string_view, Vec3)> &allocate,
                               int count) {
    for (int i = 0; i < count; ++i) {
        auto id = allocate("Entity/Enemy", next_legacy_spawn(area, random));
        if (id)
            register_managed(*id, true);
    }
}
/** @brief 管理対象・所有・静止済みの全集合からIDを除去する。 */
void NpcDirector::unregister_managed(int id) {
    managed_.remove(id);
    owned_.remove(id);
    settled_.remove(id);
}
/**
 * @brief LateUpdate相当の処理。管理対象を走査し、移動更新の通知と消滅したNPCの解除を行う。
 * @details 各IDについて @p lookup で現在姿勢を取得する。取得できない(消滅した)IDは走査後に管理対象から外し、
 *          所有していたものは NpcFrame::unregister_owned に積む。
 *          静止判定は「移動コンポーネントあり・接地・速度の二乗が .0001 未満」。静止へ遷移した初回だけ通知し、
 *          静止し続けている間は通知しない。動いている間は毎フレーム通知する。
 * @param lookup ID→姿勢の取得関数。
 * @return 通知する移動更新と、所有IDの登録解除リスト。
 */
NpcFrame NpcDirector::late(const std::function<std::optional<NpcPose>(int)> &lookup) {
    NpcFrame result;
    std::vector<int> gone;
    for (int id : managed_.keys()) {
        auto p = lookup(id);
        if (!p) {
            gone.push_back(id);
            continue;
        }
        bool settled = p->has_movement && p->grounded && dot(p->velocity, p->velocity) < .0001f;
        if (settled && !settled_.add(id))
            continue;
        if (!settled && p->has_movement)
            settled_.remove(id);
        result.movement.push_back({MovementEmission::Kind::update, id, p->position, p->velocity, settled});
    }
    for (int id : gone) {
        if (owned_.contains(id))
            result.unregister_owned.push_back(id);
        unregister_managed(id);
    }
    return result;
}
/**
 * @brief 全管理状態を破棄し、破棄時点で自ゾーンが所有していたIDの一覧を返す。
 */
std::vector<int> NpcDirector::destroy() {
    std::vector<int> ids;
    for (int id : owned_)
        ids.push_back(id);
    managed_.clear();
    owned_.clear();
    settled_.clear();
    return ids;
}
} // namespace seamless::zone
