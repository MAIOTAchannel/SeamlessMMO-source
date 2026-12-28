/**
 * @file
 * @brief 管理者(Admin)機能の登録フック。管理操作リクエストの受付とゾーンへの転送を Ports に登録する。
 */
#pragma once
namespace seamless::gateway {
class Ports;
/**
 * @brief 管理者向けパケット処理（リクエスト受付・ゾーン結果/オブジェクト状態の中継・定期スイープ）を Ports に登録する。
 * @param ports ゲートウェイの共有ポート集合（登録先）
 */
void register_admin(Ports &);
} // namespace seamless::gateway

namespace seamless::gateway {
struct PendingJoin;
struct ZoneConnection;
// GatewayServer.cs:7253-7268. Admission and completion for an admin-originated handoff.
bool accept_pending_admin_topology_transfer(Ports &, const PendingJoin &, const ZoneConnection &);
void complete_pending_admin_topology_transfer(Ports &, const PendingJoin &, bool started);
}
