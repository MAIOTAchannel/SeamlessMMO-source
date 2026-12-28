/**
 * @file zone_loop.cpp
 * @brief ゾーンのフレーム駆動(固定更新 .02 秒 + 可変更新)を実装する。
 */
#include <algorithm>
#include <chrono>
#include <seamless/zone/zone_loop.hpp>
namespace seamless::zone {
/**
 * @brief 1フレーム分の経過時間を受け取り、固定更新・Update・LateUpdate 相当の各システムを順に呼ぶ。
 * @details 経過時間は 0〜1/3 秒にクランプして蓄積し、.02 秒ごとに固定更新を繰り返す。
 *          呼び出し順は次のとおり(空の Tick は飛ばされる)。
 *          - 固定更新(0回以上): bounded_metrics, admission, respawn, vitals, guardian, drain_wave, interest,
 *            boundary, router, enemy_ownership
 *          - Update: enemy_registration, movement_input, poll, ai, movement, spawn, combat, skill,
 *            projectiles, drain
 *          - LateUpdate: movement_publish, npc, ghost, flush
 *          measure_span が設定されていれば fixedupdate / update / between_update_and_lateupdate /
 *          lateupdate / update_to_lateupdate の所要時間(秒)を通知する。
 * @param elapsed 前フレームからの実経過時間(秒)。
 * @param utc_ticks 現在のUTC時刻(.NET ticks)。クロックへそのまま設定する。
 * @param s 各フェーズで呼ぶシステム群。
 */
void ZoneLoop::frame(double elapsed, std::int64_t utc_ticks, const FrameSystems &s) {
    const float delta = static_cast<float>(std::clamp(elapsed, 0., double(0.33333334f)));
    clock_.advance_frame(delta, std::max(0., elapsed));
    clock_.set_utc_ticks(utc_ticks);
    accumulator_ += delta;
    constexpr float fixed = .02f;
    auto run = [](FrameTime time, std::initializer_list<const FrameSystems::Tick *> systems) {
        for (const auto *system : systems)
            if (*system)
                (*system)(time);
    };
    using Clock = std::chrono::steady_clock;
    const auto record = [&](std::string_view span, Clock::time_point begin, Clock::time_point end) {
        if (s.measure_span)
            s.measure_span(span, std::chrono::duration<double>(end - begin).count());
    };
    while (accumulator_ >= fixed) {
        const auto begin = Clock::now();
        accumulator_ -= fixed;
        clock_.advance_fixed(fixed, fixed);
        run(clock_.snapshot(true), {&s.bounded_metrics, &s.admission, &s.respawn, &s.vitals, &s.guardian,
                                    &s.drain_wave, &s.interest, &s.boundary, &s.router, &s.enemy_ownership});
        record("fixedupdate", begin, Clock::now());
    }
    const auto time = clock_.snapshot(false);
    const auto begin = Clock::now();
    run(time, {&s.enemy_registration, &s.movement_input, &s.poll, &s.ai, &s.movement, &s.spawn, &s.combat,
               &s.skill, &s.projectiles, &s.drain});
    const auto update_end = Clock::now();
    record("update", begin, update_end);
    const auto late_begin = Clock::now();
    record("between_update_and_lateupdate", update_end, late_begin);
    run(time, {&s.movement_publish, &s.npc, &s.ghost, &s.flush});
    const auto end = Clock::now();
    record("lateupdate", late_begin, end);
    record("update_to_lateupdate", begin, end);
}
} // namespace seamless::zone
