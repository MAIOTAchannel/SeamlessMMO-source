/**
 * @file canonical.hpp
 * @brief 通常進行コマンドとゾーン配置切替要求の正準バイト列・ハッシュ計算。
 */
#pragma once

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace seamless::gameshared {
/// 通常進行コマンドの正規化前の入力。フィールドはコマンドハッシュの入力になる。
struct NormalProgressCommand {
    std::string operation; ///< 操作名。
    std::int64_t command_epoch{}; ///< コマンドエポック。
    std::int64_t sequence{}; ///< シーケンス番号。
    std::int64_t expected_progress_revision{}; ///< 期待する進行リビジョン。
    std::int32_t slot_index{-1}; ///< スロット番号（未指定は -1）。
    std::int64_t count{}; ///< 数量。
    std::string item_id; ///< アイテムID。
    std::string recipe_id; ///< レシピID。
    std::int32_t equipment_slot{-1}; ///< 装備スロット（未指定は -1）。
    std::string quest_id; ///< クエストID。
    std::string skill_id; ///< スキルID。
    std::int32_t loadout_slot{-1}; ///< ロードアウトスロット（未指定は -1）。
    std::int32_t character_class{-1}; ///< キャラクタークラス（未指定は -1）。
    std::string gather_node_id; ///< 採集ノードID。
};

/// ゾーン配置を識別する要求。operator== で全フィールドを比較する。
struct ZonePlacementRequest {
    std::int32_t protocol_version{2};
    std::string user_id;
    std::int64_t session_epoch{};
    std::string auth_session_id;
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id;
    std::string gateway_instance_id;
    std::int64_t routing_owner_fencing_token{};
    std::string placement_id;
    std::string zone_id;
    std::string zone_name;

    bool operator==(const ZonePlacementRequest&) const = default;
};

/// ゾーン配置の切替（移動元→移動先）の要求。ハッシュ計算の入力になる。
struct ZonePlacementSwitchRequest {
    ZonePlacementRequest source; ///< 切替元の配置。
    ZonePlacementRequest destination; ///< 切替先の配置。
    std::int64_t source_final_sequence{}; ///< 切替元の最終シーケンス。
    std::string transfer_id;
    std::string handoff_id;
    std::string handoff_payload_hash; ///< ハンドオフペイロードのハッシュ。
};

/**
 * @brief 通常進行コマンドの正準バイト列を作る。
 * @return 正準バイト列。文字列に UTF-16 サロゲートの置換ができない不正なものが含まれる場合は std::nullopt。
 */
std::optional<std::string> normal_progress_command_bytes(const NormalProgressCommand& command);
/// 正準バイト列の SHA-256（小文字16進、wire::sha256 の第2引数 true）。バイト列が作れなければ std::nullopt。
std::optional<std::string> normal_progress_command_hash(const NormalProgressCommand& command);
/// 配置切替要求の正準バイト列を作る。書き込めない文字列を含む場合は std::nullopt。
std::optional<std::string> zone_placement_switch_bytes(const ZonePlacementSwitchRequest& request);
/// 配置切替要求の正準バイト列の SHA-256。バイト列が作れなければ std::nullopt。
std::optional<std::string> zone_placement_switch_hash(const ZonePlacementSwitchRequest& request);
/// 64文字の小文字16進（SHA-256 のハッシュ文字列）かを判定する。
bool is_lower_hex_sha256(std::string_view value);
}
