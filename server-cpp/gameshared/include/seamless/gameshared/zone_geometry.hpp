/**
 * @file zone_geometry.hpp
 * @brief ゾーン座標フレームとイベントチャネル容量の計算・検証。
 */
#pragma once

#include <array>
#include <cstdint>
#include <optional>
#include <string_view>

namespace seamless::gameshared {
/**
 * @brief ゾーンのワールド座標系を表す座標フレーム（原点のみ）。
 *
 * 異なるゾーン間で座標を変換する際に、各ゾーンの原点差分を用いる。
 */
struct ZoneCoordinateFrame {
    /// 受理するフレームのプロトコルバージョン。
    static constexpr std::int32_t current_protocol_version = 1;
    std::array<double, 3> origin{}; ///< フレーム原点のワールド座標 (x, y, z)。
    /**
     * @brief フレームを生成する。
     * @param version プロトコルバージョン。current_protocol_version と一致すること。
     * @param origin 原点座標。全成分が有限値であること。
     * @return 生成したフレーム。バージョン不一致または非有限値を含む場合は std::nullopt。
     */
    static std::optional<ZoneCoordinateFrame> create(std::int32_t version, std::array<double, 3> origin);
    /**
     * @brief このフレームのローカル座標を target フレームのローカル座標へ変換する。
     * @param target 変換先フレーム。
     * @param source このフレーム基準のローカル座標。
     * @return 変換後の座標。入力や結果が非有限、または float で表せない範囲の場合は std::nullopt。
     */
    std::optional<std::array<float, 3>> translate_to(
        const ZoneCoordinateFrame& target, std::array<float, 3> source) const;
    /// 原点が等しいかを比較する。NaN 同士は等しいとみなす。
    bool operator==(const ZoneCoordinateFrame&) const;
};

/**
 * @brief イベントチャネルの容量（予約バジェット）と固定の上限定数。
 *
 * 組み立て/並べ替えウィンドウ1件あたりの予約バイト数もここで定義する。
 */
struct BoundedEventChannelCapacity {
    /// シリアライズ後イベントの最大バイト数。
    static constexpr std::int32_t maximum_serialized_bytes = 34816;
    /// 1イベントあたりの最大フラグメント数。
    static constexpr std::int32_t maximum_fragments = 35;
    /// 固定のMTU（バイト）。
    static constexpr std::int32_t fixed_mtu = 1024;
    /// 並べ替えウィンドウのスロット数。
    static constexpr std::int32_t reorder_window_slots = 64;
    /// 組み立て1件あたりの予約バイト数。
    static constexpr std::int32_t assembly_reservation_bytes =
        maximum_fragments * fixed_mtu + maximum_fragments * 8 + maximum_serialized_bytes + 256;
    /// 並べ替えウィンドウ1件あたりの予約バイト数。
    static constexpr std::int32_t reorder_window_reservation_bytes = reorder_window_slots * (fixed_mtu + 64);

    std::int32_t maximum_active_placements{}; ///< ピアあたりの同時アクティブ配置（組み立て）の最大数。
    std::int32_t maximum_current_peers{}; ///< 同時に現在(current)状態にできるピアの最大数。
    std::int32_t maximum_assemblies{}; ///< 全体の同時組み立ての最大数。
    std::int64_t maximum_assembly_bytes{}; ///< 組み立て予約の最大合計バイト数。
    std::int64_t maximum_reorder_bytes{}; ///< 並べ替えウィンドウ予約の最大合計バイト数。
};

/// event_channel_capacity() の結果。
struct BoundedEventChannelCapacityResult {
    std::optional<BoundedEventChannelCapacity> capacity; ///< 算出した容量。不正な入力なら std::nullopt。
    std::string_view invalid_parameter; ///< 不正だったパラメータ名（成功時は空）。
};

/**
 * @brief 配置数とピア数から容量を算出する。
 * @param placements ピアあたりの最大アクティブ配置数。1 以上。
 * @param peers 最大現在ピア数。1 以上で、placements * peers が int32 の範囲に収まること。
 * @return 成功時は capacity を設定。失敗時は invalid_parameter に "maximumActivePlacements" または "maximumCurrentPeers" を設定。
 */
BoundedEventChannelCapacityResult event_channel_capacity(std::int32_t placements, std::int32_t peers);
/// 最初のフラグメントが妥当か（total が 1〜maximum_fragments で、ペイロード先頭8バイト（リトルエンディアン）が allowed_packet_hash と一致）。
bool valid_event_fragment_begin(std::uint16_t total, std::string_view payload, std::uint64_t allowed_packet_hash);
/// フラグメントを保持してよいか（part < maximum_fragments、retained と length が非負で、合計が maximum_serialized_bytes 以下）。
bool valid_event_fragment_retain(std::uint16_t part, std::int32_t retained, std::int32_t length);
/// 完了メッセージの長さが 0 以上 maximum_serialized_bytes 以下か。
bool valid_event_fragment_completion(std::int32_t length);
}
