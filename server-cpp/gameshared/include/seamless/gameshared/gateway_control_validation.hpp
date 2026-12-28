/**
 * @file gateway_control_validation.hpp
 * @brief ゲートウェイ⇔ゾーン間の制御パケット検証関数と関連する上限定数。
 */
#pragma once

#include <packets.hpp>

namespace seamless::gameshared {

/// ゾーン制御プロトコルのバージョン。
inline constexpr std::int32_t zone_control_protocol_version = 2;
/// ゾーンイベントの saved_bytes の最小サイズ（バイト）。
inline constexpr std::size_t minimum_zone_event_saved_bytes = 1;
/// ゾーンイベントの saved_bytes の最大サイズ（バイト）。
inline constexpr std::size_t maximum_zone_event_saved_bytes = 32 * 1024;
/// シリアライズ後のゾーンイベント要求の最大サイズ（バイト）。
inline constexpr std::size_t maximum_serialized_zone_event_request_bytes = 34 * 1024;
/// ゾーンハンドオフ確認応答の最大文字数。
inline constexpr std::size_t maximum_zone_handoff_acknowledgement_characters = 20 * 1024;
/// 採集許可の凍結リクエストバイト数の最小値。
inline constexpr std::int32_t minimum_gather_permit_frozen_request_bytes = 1;
/// 採集許可の凍結リクエストバイト数の最大値。
inline constexpr std::int32_t maximum_gather_permit_frozen_request_bytes = 32 * 1024;
/// 採集許可リースの有効期限として許容する最大 Unix 時刻（ミリ秒）。
inline constexpr std::int64_t maximum_gather_permit_lease_expiry_unix_milliseconds = 253'402'300'799'999;

/// saved_bytes の長さが最小〜最大の範囲内か。
bool valid_zone_event_saved_bytes_length(std::size_t size);
/// event_kind が既知（EnemyKilled/ZoneVisited）で、outcome が既知の終端結果かを判定する。
bool known_zone_event_terminal_outcome(std::string_view event_kind, std::string_view outcome);
/// 受け入れ目的(purpose)と transfer_id の組み合わせが妥当かを判定する。
bool valid_zone_control_admission_purpose(std::string_view purpose, std::string_view transfer_id);

/**
 * @name ゲートウェイ制御パケットの検証
 * パケットのフィールド（ID形式・文字数・列挙値・数値範囲など）が仕様を満たすかを判定する。
 * @param packet 検証対象のパケット。
 * @return 妥当なら true。
 * @{
 */
bool valid_gateway_control_packet(const netpacket::packets::ZoneAdmissionCommitted2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneAdmissionCommittedReceipt2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneProgressEventRequest2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneProgressEventTerminal2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneNormalCloseBegin2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneNormalCloseReady2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneSourceRetire2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneSourceRetireReceipt2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneSourceRetireConfirm2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneNormalRetirementApplied2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneNormalRetirementAppliedReceipt2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneTransferSkillHandoff2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneTransferSkillHandoffAck2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneGatherPermitRequest2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneGatherPermitGrant2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneGatherPermitRelease2Packet& packet);
bool valid_gateway_control_packet(const netpacket::packets::ZoneGatherPermitReleaseReceipt2Packet& packet);
/// 終端パケットが確認応答(Acknowledge)可能な内容かを判定する。
/** @} */
bool acknowledgable_zone_progress_event(const netpacket::packets::ZoneProgressEventTerminal2Packet& packet);

// Pass UTC Unix time in milliseconds captured at the point of validation.
/**
 * @brief 採集許可の復旧オファー/クレームを検証する。
 * @param packet 検証対象のパケット。
 * @param now_unix_milliseconds 検証時点の UTC Unix 時刻（ミリ秒）。リース期限の判定に使う。
 * @return 妥当なら true。
 */
bool valid_gateway_control_packet(const netpacket::packets::ZoneGatherPermitRecoveryOffer2& packet,
    std::int64_t now_unix_milliseconds);
bool valid_gateway_control_packet(const netpacket::packets::ZoneGatherPermitRecoveryClaim2& packet,
    std::int64_t now_unix_milliseconds);

}
