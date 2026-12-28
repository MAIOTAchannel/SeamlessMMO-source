/**
 * @file registration.cpp
 * @brief ZoneManager へのゾーン登録(Register)と生存通知(UpdateStatus)を、非同期gRPC-Webで行う実装。
 *
 * @note update() はゲームスレッド専用。RPCは std::async で別スレッドに投げ、次回以降の update() が
 *       完了を非ブロッキングで回収する(同時に飛ばすRPCは常に1本)。
 */
#include "zone.pb.h"
#include <algorithm>
#include <boost/locale/encoding_utf.hpp>
#include <seamless/common/grpc_web.hpp>
#include <seamless/zone/registration.hpp>

namespace seamless::zone {
namespace proto = ::zone::zone_manager::v1;
/** @brief 接続先アドレス末尾の '/' を取り除いて保持する。 */
Registration::Registration(std::string address, std::string name, int port, int runtime_id,
                           std::string advertise)
    : address_(std::move(address)), name_(std::move(name)), advertise_(std::move(advertise)), port_(port),
      runtime_id_(runtime_id) {
    while (address_.ends_with('/'))
        address_.pop_back();
}
/**
 * @brief 登録状態を更新する。完了済みRPCの結果を反映し、5秒間隔で次のRPCを発行する。
 * @details 結果反映:
 *          - 通信失敗(例外)は現在の登録を変えない。
 *          - IDが返れば id_/generation_ を更新し、連番(sequence_)を 0 に戻して registered_ とする。
 *          - clear 応答(世代が0以下かIDが空白のみ)では registered_ を false にし、現在の系譜は維持して
 *            次回 Register で再開(resume)を要求する。世代が未確定(0以下)のときだけIDを消す。
 *          発行: 未登録(ID無しまたは registered_ が false)なら Register(タイムアウト10秒)、登録済みなら
 *          UpdateStatus(タイムアウト5秒、zone-idヘッダ付き)。runtime_id_ が 1〜255 の範囲外なら発行しない。
 *          UpdateStatus のセッションIDは StringComparer.Ordinal 互換(UTF-16コード単位順)にソートして送る。
 *          ZoneManager が UpdateStatus を受理しなかった場合は clear 扱いになる。
 * @param now 現在時刻(秒)。
 * @param sessions 現在アクティブなセッションIDの一覧。
 * @return 公開中の系譜(ID・世代)が変わったとき true。
 */
bool Registration::update(float now, const std::vector<std::string> &sessions) {
    using namespace std::chrono_literals;
    bool changed = false;
    if (rpc_.valid() && rpc_.wait_for(0s) == std::future_status::ready) {
        Result reply{};
        try {
            reply = rpc_.get();
        } catch (const std::exception &) { /* A failed transport leaves the current registration intact. */
        }
        if (!started_) {
            started_ = true;
            next_ = now + 5.f;
        }
        if (!reply.id.empty()) {
            changed = id_ != reply.id || generation_ != reply.generation;
            id_ = std::move(reply.id);
            generation_ = reply.generation;
            sequence_ = 0;
            registered_ = true;
        } else if (reply.clear) {
            // Keep publishing the current lineage: the zone and its players are alive, and Register resumes
            // the same generation when ZoneManager issued no newer one. Only a different reply changes it.
            registered_ = false;
            if (generation_ <= 0) {
                changed = !id_.empty();
                id_.clear();
            }
        }
    }
    if (now < next_)
        return changed;
    next_ = now + 5.f;
    if (rpc_.valid() || runtime_id_ < 1 || runtime_id_ > 255)
        return changed;
    common::HttpCall call;
    call.url = address_ + "/zone.zone_manager.v1.ZoneAndZoneManager/";
    if (id_.empty() || !registered_) {
        proto::RegisterRequest request;
        request.set_zone_name(name_);
        request.set_port(port_);
        request.set_runtime_zone_id(runtime_id_);
        if (!id_.empty() && generation_ > 0) {
            request.set_resume_zone_id(id_);
            request.set_resume_zone_generation(generation_);
        }
        if (!advertise_.empty())
            request.set_advertise_host(advertise_);
        call.url += "Register";
        call.timeout = 10s;
        rpc_ = std::async(std::launch::async, [call, request] {
            proto::RegisterReply reply;
            if (common::grpc_unary(call, request, reply).status.code || !reply.success())
                return Result{};
            if (reply.zone_generation() <= 0 ||
                reply.zone_id().find_first_not_of(" \t\r\n") == std::string::npos)
                return Result{true, {}, 0};
            return Result{false, reply.zone_id(), reply.zone_generation()};
        });
    } else {
        proto::UpdateStatusRequest request;
        request.set_player_count(static_cast<int>(sessions.size()));
        request.set_snapshot_sequence(++sequence_);
        request.set_zone_generation(generation_);
        // CopyActiveSessionIdsTo sorts with StringComparer.Ordinal (UTF-16 code units).
        auto active = sessions;
        std::ranges::sort(active, {}, [](const std::string& id) {
            return boost::locale::conv::utf_to_utf<char16_t>(id);
        });
        for (const auto &session : active)
            request.add_active_session_ids(session);
        call.url += "UpdateStatus";
        call.headers.set("zone-id", id_);
        call.timeout = 5s;
        rpc_ = std::async(std::launch::async, [call, request] {
            proto::UpdateStatusReply reply;
            bool ok = common::grpc_unary(call, request, reply).status.code == 0;
            return Result{ok && !reply.accepted(), {}, 0};
        });
    }
    return changed;
}
} // namespace seamless::zone
