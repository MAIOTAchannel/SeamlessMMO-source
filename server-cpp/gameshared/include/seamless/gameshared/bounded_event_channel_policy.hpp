/**
 * @file bounded_event_channel_policy.hpp
 * @brief ゾーン進行イベントチャネルの受信バジェット（組み立て/並べ替え予約）を管理するポリシー。
 */
#pragma once

#include <seamless/gameshared/zone_geometry.hpp>
#include <chrono>
#include <functional>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <unordered_set>

namespace seamless::gameshared {

/**
 * @brief イベントチャネル（ゾーン進行イベントの断片組み立て）の受信ポリシー。
 *
 * ピア単位の準備/現在状態、フラグメント組み立て(Assembly)と並べ替えウィンドウ(Window)の
 * メモリ予約をバジェット内に収めるための判定を行う。実バッファは保持せず、予約トークンと統計のみを管理する。
 *
 * @note 公開メンバ関数は内部ミューテックスで保護されており、複数スレッドから呼び出せる。
 * @note 予約トークン(Assembly/Window)は std::shared_ptr で返され、解放は release / release_reorder_window で明示的に行う。
 *       トークンを発行したポリシー以外へ渡した場合や解放済みのトークンは無効として扱われる。
 */
class BoundedEventChannelPolicy {
public:
    /// ピアを識別する値。
    using Peer = std::uint64_t;
    /// 現在時刻を返す関数。既定は steady_clock のエポックからのナノ秒（Duration と同じ単位）。
    using Timestamp = std::function<std::int64_t()>;
    /// 期限などの時間幅の型（ナノ秒）。
    using Duration = std::chrono::nanoseconds;

    /// 受信パケットの配送方式。
    enum class Delivery { reliable_ordered, other };
    /// 予約を解放した理由。expired のときのみ有効期限切れ件数(Statistics::expiries)が加算される。
    enum class ReleaseReason {
        completed, rejected, metadata_mismatch, expired, peer_invalidated,
        peer_disconnected, manager_stopped, policy_fault,
    };
    /// 判定の拒否理由。none は受理を表す。拒否された場合は Statistics::rejects に計上される（missing_peer 等一部を除く）。
    enum class Rejection {
        none, missing_peer, current_peer, peer_limit, not_prepared, window_missing, window_already_reserved,
        window_budget, not_current, invalid_fragment, assembly_budget, invalid_reservation, invalid_length,
        already_completed,
    };

    /// フラグメント組み立て用の予約トークン（定義は後方）。
    class Assembly;
    /// 並べ替えウィンドウ用の予約トークン（定義は後方）。
    class Window;
    /**
     * @brief 予約要求の結果。
     * @tparam Reservation 予約トークンの型（Assembly または Window）。
     */
    template<class Reservation>
    struct ReservationResult {
        std::shared_ptr<Reservation> token; ///< 予約に成功した場合のトークン。失敗時は空。
        Rejection rejection{}; ///< 失敗時の拒否理由。成功時は none。
        /// 予約に成功したか（トークンが有効か）を返す。
        explicit operator bool() const { return static_cast<bool>(token); }
    };

    /// ポリシーの使用状況統計。
    struct Statistics {
        std::int32_t current_assemblies{}; ///< 現在予約中の組み立て数。
        std::int64_t current_assembly_bytes{}; ///< 現在予約中の組み立てバイト数。
        std::int64_t current_reorder_bytes{}; ///< 現在予約中の並べ替えウィンドウのバイト数。
        std::int32_t peak_assemblies{}; ///< 組み立て数の最大値。
        std::int64_t peak_assembly_bytes{}; ///< 組み立てバイト数の最大値。
        std::int64_t peak_reorder_bytes{}; ///< 並べ替えウィンドウのバイト数の最大値。
        std::uint64_t rejects{}; ///< 拒否した累計回数。
        std::uint64_t expiries{}; ///< 有効期限切れで解放された組み立ての累計数。
        std::size_t current_peers{}; ///< 現在(current)状態のピア数（statistics() が算出して設定する）。
        std::size_t prepared_peers{}; ///< 準備(prepared)状態のピア数（statistics() が算出して設定する）。
    };

    /**
     * @brief ポリシーを構築する。
     * @param capacity 容量。event_channel_capacity() の検証を通る値であること。
     * @param allowed_packet_hash 最初のフラグメント先頭8バイト（リトルエンディアン）が一致すべきパケット種別ハッシュ。0 は不可。
     * @param expiry 組み立ての有効期限。0 より大きいこと。
     * @param timestamp 現在時刻の供給関数。空なら steady_clock のナノ秒を使う。
     * @throws std::invalid_argument capacity が不正（原因となるパラメータ名が what）、allowed_packet_hash が 0、または expiry が 0 以下の場合。
     */
    explicit BoundedEventChannelPolicy(BoundedEventChannelCapacity capacity, std::uint64_t allowed_packet_hash,
        Duration expiry = std::chrono::seconds(5), Timestamp timestamp = {});
    /// 検証済みの容量を返す。
    const BoundedEventChannelCapacity& capacity() const { return capacity_; }

    /**
     * @brief ピアを準備(prepared)状態にする。
     * @param peer 対象ピア。未指定なら missing_peer。
     * @return 受理なら none。既に準備済みでも none。現在(current)のピアは current_peer、準備+現在のピア数が上限に達していれば peer_limit。
     */
    Rejection prepare(std::optional<Peer> peer);
    /**
     * @brief 準備済みピアを現在(current)状態へ昇格する。
     * @param peer 対象ピア。未指定なら missing_peer。
     * @return 受理なら none。準備済みでなければ not_prepared、並べ替えウィンドウが未予約なら window_missing。
     */
    Rejection publish_prepared_current(std::optional<Peer> peer);
    /// ピアの準備/現在状態を取り消す（並べ替えウィンドウや組み立ての予約は release 系で別途解放する）。
    void invalidate(std::optional<Peer> peer);
    /// ピアが現在(current)状態かを返す。
    bool is_current(std::optional<Peer> peer) const;
    /// 受信を許可するか。現在(current)のピアからの reliable_ordered 配送のみ true。
    bool can_receive(std::optional<Peer> peer, Delivery delivery = Delivery::reliable_ordered) const;

    /**
     * @brief 準備済みピアの並べ替えウィンドウを予約する。
     * @return 成功時はトークン。未指定は missing_peer、準備済みでなければ not_prepared、予約済みなら window_already_reserved、バジェット超過は window_budget。
     */
    ReservationResult<Window> try_reserve_reorder_window(std::optional<Peer> peer);
    /**
     * @brief フラグメント組み立てを開始し予約する。
     * @param peer 現在(current)状態のピア。
     * @param fragment_id フラグメントID（このポリシーでは使用しない）。
     * @param total 総フラグメント数。
     * @param first_payload 最初のフラグメントのペイロード（先頭にパケット種別ハッシュを含む）。
     * @return 成功時はトークン。not_current / invalid_fragment / assembly_budget などで失敗する。
     */
    ReservationResult<Assembly> try_begin(std::optional<Peer> peer, std::uint16_t fragment_id,
        std::uint16_t total, std::string_view first_payload);
    /// 組み立て中の保持バイト数に length を加算する。トークンが無効なら invalid_reservation、長さが上限超過なら invalid_length。
    Rejection try_retain(const Assembly* reservation, std::uint16_t part, std::int32_t length);
    /// 組み立て完了後のメッセージ確保を一度だけ許可する。2回目以降は already_completed、長さが不正なら invalid_length。
    Rejection try_allocate_completed(const Assembly* reservation, std::int32_t length);
    /// 組み立ての開始から expiry 以上経過していれば true。無効なトークンは false。
    bool is_expired(const Assembly* reservation) const;
    /// 組み立ての予約を解放する。無効・解放済みトークンは無視される。reason が expired なら期限切れ件数を加算する。
    void release(const Assembly* reservation, ReleaseReason reason);
    /// 並べ替えウィンドウの予約を解放する。無効・解放済みトークンは無視される（reason は現状使用しない）。
    void release_reorder_window(const Window* reservation, ReleaseReason reason);
    /// 現在の統計のスナップショットを返す。
    Statistics statistics() const;

    /// 組み立て予約トークン。ポリシーのみが生成でき、コピー不可。
    class Assembly {
        friend class BoundedEventChannelPolicy;
        Assembly(const Assembly&) = delete;
        Assembly& operator=(const Assembly&) = delete;
        Assembly(const BoundedEventChannelPolicy* owner, Peer peer, std::int64_t started)
            : owner_(owner), peer_(peer), started_(started) {}
        const BoundedEventChannelPolicy* owner_;
        Peer peer_;
        std::int64_t started_;
        mutable std::int32_t retained_{};
        mutable bool completed_{};
        mutable bool released_{};
    };
    /// 並べ替えウィンドウ予約トークン。ポリシーのみが生成でき、コピー不可。
    class Window {
        friend class BoundedEventChannelPolicy;
        Window(const Window&) = delete;
        Window& operator=(const Window&) = delete;
        Window(const BoundedEventChannelPolicy* owner, Peer peer) : owner_(owner), peer_(peer) {}
        const BoundedEventChannelPolicy* owner_;
        Peer peer_;
        mutable bool released_{};
    };

private:
    Rejection reject(Rejection reason);

    using Capacity = BoundedEventChannelCapacity;
    const Capacity capacity_;
    const std::uint64_t hash_;
    const Duration expiry_;
    const Timestamp timestamp_;
    mutable std::mutex mutex_;
    std::unordered_set<Peer> prepared_, current_, windows_;
    std::unordered_map<Peer, std::int32_t> by_peer_;
    Statistics stats_;
};

}
