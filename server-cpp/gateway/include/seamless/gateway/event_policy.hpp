/**
 * @file
 * @brief 進捗イベント用チャネル(チャネル3)の断片化メッセージ受信ポリシー。BoundedEventChannelPolicy へ委譲して予約・メモリ上限を制御する。
 */
#pragma once
#include <seamless/lnl/net_manager.hpp>
#include <memory>

namespace seamless::gameshared { class BoundedEventChannelPolicy; }
namespace seamless::gateway {
/** @brief イベントチャネルのリソース使用状況。 */
struct EventUsage {
    std::size_t assemblies{}, peak_assemblies{}, windows{}, peak_windows{}, rejects{}, expiries{}; ///< 現在/ピークの再組み立て数、現在/ピークのリオーダーウィンドウ数、拒否数、期限切れ数
};
/**
 * @brief lnl のチャネル3断片化ポリシー実装。
 * @note 実際の上限管理は gameshared::BoundedEventChannelPolicy に委譲する。
 */
class EventPolicy final : public lnl::IChannelThreeFragmentPolicy {
    using Peer = lnl::NetPeer;
    std::unique_ptr<gameshared::BoundedEventChannelPolicy> policy_; ///< 委譲先の上限付きポリシー

  public:
    /**
     * @brief 配置数とゾーン数から容量を決めて構築する。
     * @param placements 最大配置数
     * @param zones 最大ゾーン数
     * @throws std::invalid_argument 容量計算に失敗した場合（引数が不正）
     */
    EventPolicy(std::size_t placements, std::size_t zones);
    ~EventPolicy() override;
    /**
     * @brief ピアのポリシー状態を準備する。
     * @return 受理されたら true
     */
    bool prepare(Peer);
    /**
     * @brief prepare 済みのピアを現行として公開する。
     * @return 受理されたら true
     */
    bool publish(Peer);
    /** @brief ピアのポリシー状態を無効化する。 */
    void invalidate(Peer);
    /** @brief 現在の使用状況を返す。 */
    EventUsage usage();
    /** @brief 指定ピアが現行として公開済みか。 */
    bool is_current(Peer) const;
    /** @brief 指定ピアからの受信を受け付けられるか（lnl::IChannelThreeFragmentPolicy の実装。以降の override も同様で、内部ポリシーの結果を lnl の型へ変換して返す）。 */
    bool can_receive(std::uint32_t) override;
    lnl::Token try_reserve_reorder_window(std::uint32_t) override;
    lnl::Token try_begin(std::uint32_t, unsigned, unsigned, lnl::View) override;
    bool try_retain(lnl::Reservation &, unsigned, std::size_t) override;
    bool try_allocate_completed(lnl::Reservation &, std::size_t) override;
    bool is_expired(lnl::Reservation &) override;
    void release(lnl::Token, lnl::ReleaseReason) override;
    void release_reorder_window(lnl::Token, lnl::ReleaseReason) override;
};
} // namespace seamless::gateway
