/**
 * @file
 * @brief ゲートウェイ全体の実行基盤。メインループのステージ/起動・停止フェーズのコールバック登録、パケット配送、ワーカー実行器、各ランタイムへの共有ポート(Ports)を定義する。
 */
#pragma once
#include "send.hpp"
#include "config.hpp"
#include "metrics.hpp"
#include <seamless/common/crypto.hpp>
#include <seamless/netpacket/packet_processor.hpp>
#include <mutex>
#include <condition_variable>
#include <thread>
#include <future>
#include <limits>
#include <cstdio>
#include <cstdlib>

namespace seamless::gateway {
class Stores;
class SessionRuntime;
class PlacementRuntime;
class ProgressRuntime;
class TopologyRuntime;
class SocialRuntime;
class GameSharedRuntime;
class RecoveryRuntime;
class AdminRuntime;
class TransferRuntime;
/**
 * @brief メインループ tick()/housekeeping() が毎周回で順に実行する処理ステージ。
 * @note Ports::on(Stage, ...) で登録したコールバックが、このステージ順に呼ばれる。tick()/housekeeping() 内の実行順は host.cpp を参照。
 * @note Stage::housekeeping_lease は Ports::on / Ports::run で Stage::lease_renewal に読み替えられる。
 */
enum class Stage {
    starter_town,
    client_poll,
    zone_poll,
    channel_activation,
    zone_event_completion,
    zone_event_tick,
    gather_authority,
    gather_permit,
    gather_recovery,
    lifecycle_recovery,
    replacement_tick,
    replacement_disconnect,
    replacement_diagnostic,
    fresh_auth,
    remote_transfer,
    exhausted_disconnect,
    player_query,
    npc_query,
    legacy_save,
    remote_progress,
    replacement_successor,
    fresh_auth_drain,
    realtime,
    targeted,
    ghost_refresh,
    admin_refresh,
    ghost_drain,
    lease_renewal,
    transfer_timeout,
    party_invite,
    recovery_attempt,
    recovery_disconnect,
    housekeeping_lease,
    admin_timeout,
    gauges,
    count
};
/** @brief LiteNetLib ピアの接続状態。 */
enum class PeerConnectionState {
    outgoing, connected, shutdown_requested, disconnected, endpoint_change, missing, stale
};
/** @brief 切断済み（disconnected）または世代が古い（stale）ピアかを判定する。 */
constexpr bool peer_was_disconnected(PeerConnectionState state) {
    return state == PeerConnectionState::disconnected || state == PeerConnectionState::stale;
}
/** @brief 受信パケットの送信元情報。 */
struct PacketSource {
    PeerKey peer; ///< 送信元ピア
    unsigned channel; ///< 受信チャネル番号
    lnl::DeliveryMethod method; ///< 配送方式
};

/**
 * @brief ワーカースレッドからメインスレッドへ完了結果を渡す、世代タグ付きキュー。
 * @tparam T 結果の型
 * @note push() は任意スレッドから、drain() はメインループから呼ぶ想定。内部は mutex で保護される。drain() は現行世代と異なるタグの要素を破棄する。
 */
template <class T> class CompletionQueue {
    std::mutex mutex_;
    std::deque<std::pair<std::uint64_t, T>> entries_;

  public:
    /**
     * @brief 世代タグ付きで結果を追加する。
     * @param generation 結果を生成した時点のゲートウェイ世代
     * @param value 結果
     */
    void push(std::uint64_t generation, T value) {
        std::lock_guard lock(mutex_);
        entries_.emplace_back(generation, std::move(value));
    }
    /**
     * @brief 溜まっている全件を取り出し、世代が一致するものだけ handler へ渡す。
     * @param generation 現行の世代
     * @param handler 結果を処理する呼び出し可能オブジェクト
     */
    template <class Handler> void drain(std::uint64_t generation, Handler handler) {
        drain(generation, std::numeric_limits<std::size_t>::max(), std::move(handler));
    }
    /**
     * @brief 最大 limit 件を取り出し、世代が一致するものだけ handler へ渡す。
     * @param generation 現行の世代
     * @param limit 1回で取り出す最大件数（超過分はキューに残る）
     * @param handler 結果を処理する呼び出し可能オブジェクト
     * @note 世代が一致しない要素は handler に渡されず捨てられる。handler はロック外で呼ばれる。
     */
    template <class Handler> void drain(std::uint64_t generation, std::size_t limit, Handler handler) {
        decltype(entries_) entries;
        {
            std::lock_guard lock(mutex_);
            if (entries_.size() <= limit) {
                entries.swap(entries_);
            } else {
                while (entries.size() < limit) {
                    entries.push_back(std::move(entries_.front()));
                    entries_.pop_front();
                }
            }
        }
        for (auto &[owner, result] : entries)
            if (owner == generation)
                handler(std::move(result));
    }
};

/** @brief スレッド終了待ちの期限（steady_clock の時刻）。 */
using JoinDeadline = std::chrono::steady_clock::time_point;
/** @brief 停止シーケンスから呼ばれる実行器の制御フック。 */
struct ExecutorHooks {
    std::function<void()> close_intake, request_stop; ///< 新規投入の受付終了 / 停止要求
    std::function<bool(JoinDeadline)> join_until; ///< 期限までに終了を待つ。期限内に終了したら true
};

/**
 * @brief ブロッキング処理（RPC 等）をメインループ外で実行するワーカースレッドプール。
 * @note ジョブは std::stop_token を受け取る。ジョブが例外を投げるとキューに保存され、メインスレッドが rethrow_failure() で再送出する。
 * @warning join() は 2 秒以内にワーカーが終了しない場合、致命エラーを stderr に出して std::_Exit する。
 */
class WorkerExecutor {
    std::mutex mutex_;
    bool accepting_{true};
    std::condition_variable_any ready_;
    std::deque<std::exception_ptr> errors_;
    std::deque<std::function<void(std::stop_token)>> jobs_;
    struct Thread {
        std::future<void> exited;
        std::jthread thread;
    };
    std::vector<Thread> threads_;
    void run(std::stop_token stop) {
        while (!stop.stop_requested()) {
            std::unique_lock lock(mutex_);
            if (!ready_.wait(lock, stop, [&] { return !accepting_ || !jobs_.empty(); }) || !accepting_)
                return;
            auto job = std::move(jobs_.front());
            jobs_.pop_front();
            lock.unlock();
            try {
                job(stop);
            } catch (...) {
                std::lock_guard guard(mutex_);
                errors_.push_back(std::current_exception());
            }
        }
    }

  public:
    /**
     * @brief ワーカースレッドを起動する。
     * @param concurrency スレッド数（既定 1）
     * @throws std::invalid_argument concurrency が 0 の場合
     */
    explicit WorkerExecutor(std::size_t concurrency = 1) {
        if (!concurrency)
            throw std::invalid_argument("WorkerExecutor requires positive concurrency");
        threads_.reserve(concurrency);
        for (std::size_t i = 0; i < concurrency; ++i) {
            std::promise<void> exit;
            auto notice = exit.get_future();
            std::jthread worker([this, exit = std::move(exit)](std::stop_token stop) mutable {
                exit.set_value_at_thread_exit();
                run(stop);
            });
            threads_.push_back({std::move(notice), std::move(worker)});
        }
    }
    /** @brief stop() を呼んでスレッドを停止・join する。 */
    ~WorkerExecutor() { stop(); }
    /**
     * @brief ジョブが投げた例外が保存されていれば、先頭の1件を再送出する。
     * @note メインループ側で毎 tick 呼ぶ想定（host.cpp の tick）。
     */
    void rethrow_failure() {
        std::lock_guard guard(mutex_);
        if (errors_.empty())
            return;
        auto error = errors_.front();
        errors_.pop_front();
        std::rethrow_exception(error);
    }
    /** @brief 新規ジョブの受付を終了し、待機中のワーカーを起こす。 */
    void close_intake() {
        {
            std::lock_guard lock(mutex_);
            accepting_ = false;
        }
        ready_.notify_all();
    }
    /** @brief 受付を終了し、全ワーカーへ stop を要求する。 */
    void request_stop() {
        close_intake();
        for (auto &worker : threads_)
            worker.thread.request_stop();
    }
    /**
     * @brief 期限まで全ワーカーの終了を待って join する。
     * @param deadline 待機期限
     * @return 全ワーカーが期限内に終了したら true。未終了があれば false
     * @note 成功時、未実行のまま残ったジョブはロック外で破棄される。
     */
    bool join_until(JoinDeadline deadline) {
        for (auto &worker : threads_) {
            if (!worker.thread.joinable())
                continue;
            if (worker.exited.wait_until(deadline) != std::future_status::ready)
                return false;
            worker.thread.join();
        }
        // Destroy queued captures outside the lock, after their owners have issued cancellation.
        decltype(jobs_) discarded;
        {
            std::lock_guard guard(mutex_);
            discarded.swap(jobs_);
        }
        return true;
    }
    /**
     * @brief 2秒以内にワーカーの終了を待つ。
     * @warning 期限内に終了しない場合はプロセスを std::_Exit(EXIT_FAILURE) で強制終了する。
     */
    void join() {
        if (!join_until(std::chrono::steady_clock::now() + std::chrono::seconds(2))) {
            std::fputs("[FATAL] Gateway worker did not exit within 2 seconds of the shutdown barrier.\n", stderr);
            std::_Exit(EXIT_FAILURE);
        }
    }
    /** @brief request_stop() して join() する。 */
    void stop() {
        request_stop();
        join();
    }
    /**
     * @brief ジョブをキューに追加する。
     * @param job ワーカースレッド上で実行される処理
     * @throws std::logic_error 受付終了後（停止中）に呼んだ場合
     */
    void submit(std::function<void(std::stop_token)> job) {
        std::lock_guard lock(mutex_);
        if (!accepting_)
            throw std::logic_error("Executor stopped");
        jobs_.push_back(std::move(job));
        ready_.notify_one();
    }
};
/** @brief 実システム時計による Clock 実装。UTC はシステム時計、monotonic は steady_clock。 */
struct SystemClock final : Clock {
    common::AuthTime utc() const override {
        return std::chrono::time_point_cast<common::AuthTime::duration>(std::chrono::system_clock::now());
    }
    std::chrono::steady_clock::time_point monotonic() const override {
        return std::chrono::steady_clock::now();
    }
};
/**
 * @brief OS の安全な乱数源による Entropy 実装。
 * @throws std::runtime_error 乱数源が利用できない場合（fill）
 */
struct SystemEntropy final : Entropy {
    void fill(std::span<std::byte> bytes) override {
        if (!common::secure_random({reinterpret_cast<unsigned char *>(bytes.data()), bytes.size()}))
            throw std::runtime_error("Entropy source unavailable");
    }
};
/** @brief Ports::start() が上から順に実行する起動フェーズ。Ports::on(Start, ...) で登録する。 */
enum class Start {
    transient_state,
    stores,
    zone_manager,
    catalogs,
    lifecycle,
    commands,
    guild,
    friends,
    placement,
    zone_events,
    replacement,
    fresh_auth,
    transfer,
    lease_validation,
    gather_recovery,
    lifecycle_recovery,
    event_bridge,
    packets,
    count
};
/**
 * @brief Ports::stop() が上から順に実行する停止フェーズ。Ports::on(Stop, ...) で登録する。
 * @note Stop::transient_state の直前に、全ワーカー実行器が 2 秒の期限で join される（超過時はプロセス強制終了）。
 */
enum class Stop {
    admissions,
    replacement,
    fresh_auth,
    gather_recovery,
    lifecycle_recovery,
    event_acceptance,
    capabilities,
    sessions,
    sockets,
    legacy_save,
    friends,
    guild,
    event_bridge,
    lease_client,
    event_client,
    event_runtime,
    recovery,
    progress,
    zone_manager,
    stores,
    transient_state,
    count
};
/** @brief メインスレッドが所有するゲートウェイの実行時状態。 */
struct MainState {
    SessionTable sessions; ///< セッション表
    ZoneTable zones; ///< ゾーン接続表
    PendingRoutes routes; ///< 保留中のルート
    DeferredSends sends; ///< 制御チャネル(チャネル1)の遅延送信バッファ
    PeerManager peers; ///< ピア管理
    std::uint64_t generation{1}; ///< 現在のゲートウェイ世代。Ports::start() が起動ごとに採番して設定する
};
/**
 * @brief 各ランタイム（セッション/配置/Progress/トポロジ/ソーシャル/gameshared/復旧/管理/転送）を結ぶ共有ポート。
 * @details 起動・停止フェーズと tick ステージにコールバックを登録する仕組み、受信パケットのチャネル別ディスパッチ、時計・乱数・送信ポートへのアクセスを提供する。
 * @note 同一プロセスで同時に起動できるのは1つだけ（start() は二重起動で std::runtime_error）。コピー不可。
 */
class Ports {
    using Callback = std::function<void()>;
    std::array<std::vector<Callback>, static_cast<unsigned>(Stage::count)> hooks_; ///< Stage ごとのコールバック
    netpacket::NetPacketProcessor binding_ack_processor_; ///< バインディング ACK を先に一括処理するためのプロセッサ
    std::optional<std::uint64_t> binding_ack_hash_;
    std::array<std::array<netpacket::NetPacketProcessor, 4>, 2> processors_; ///< [側(client/zone)][チャネル] 別のパケットプロセッサ
    /** @brief 側とチャネルに対応するプロセッサを返す。ゾーン側のチャネル2はチャネル1と同じプロセッサに集約される。 */
    netpacket::NetPacketProcessor &processor_for(SocketSide side, unsigned channel) {
        // GatewayExecutableRun routes zone movement through ControlProcessor without a transaction.
        if (side == SocketSide::zone && channel == 2) channel = 1;
        return processors_.at(static_cast<unsigned>(side)).at(channel);
    }
    PacketSource source_{}; ///< 現在処理中のパケットの送信元
    SystemClock system_clock_;
    SystemEntropy system_entropy_;
    std::array<std::vector<Callback>, static_cast<unsigned>(Start::count)> startup_;
    std::array<std::vector<Callback>, static_cast<unsigned>(Stop::count)> shutdown_;
    bool started_{}; ///< start() 済みで stop() 前なら true
    std::vector<std::pair<std::string, ExecutorHooks>> executors_;
    bool stopping_{}; ///< stop() 実行中以降は true（executor 登録を拒否する）
    inline static std::atomic_uint64_t next_generation_{}; ///< 世代番号の採番カウンタ（プロセス全体）
    inline static std::atomic_uint64_t active_generation_{}; ///< 稼働中の世代。0 は非稼働

  public:
    /**
     * @brief 共有ポートを構築する。
     * @param sink 送信ポート（参照を保持、呼び出し側が寿命を保証）
     * @param settings 起動設定
     * @param time 時計。nullptr なら SystemClock
     * @param random 乱数源。nullptr なら SystemEntropy
     * @note "workers" 名の実行器を自動登録する。
     */
    explicit Ports(SendPort &sink, Options settings = {}, Clock *time = nullptr, Entropy *random = nullptr)
        : send(sink), config(std::move(settings)), clock(time ? *time : system_clock_),
          entropy(random ? *random : system_entropy_) {
        register_executor("workers", {[this] { workers.close_intake(); }, [this] { workers.request_stop(); },
                                      [this](JoinDeadline deadline) { return workers.join_until(deadline); }});
    }
    Ports(const Ports &) = delete;
    /** @brief stop() を呼んで停止する。 */
    ~Ports() { stop(); }
    /**
     * @brief 世代を採番して起動フェーズのコールバックを順に実行する。
     * @throws std::runtime_error すでに別の Ports が稼働中の場合
     * @note コールバックが例外を投げたら stop() してから再送出する。
     */
    void start();
    /**
     * @brief 停止時に join 対象となる実行器を登録する。
     * @param name 実行器名（空・重複は不可）
     * @param hooks 3つのフックすべてが必須
     * @throws std::logic_error 停止中の場合
     * @throws std::invalid_argument 名前が空・重複、またはフックが不足している場合
     */
    void register_executor(std::string name, ExecutorHooks hooks);
    /**
     * @brief 実行器の受付を止めて停止要求し、停止フェーズのコールバックを順に実行する。
     * @note start() されていなければ何もしない。コールバックの例外は握りつぶされる。
     */
    void stop() noexcept;
    /** @brief 起動フェーズのコールバックを登録する。 */
    void on(Start phase, Callback fn) { startup_.at(static_cast<unsigned>(phase)).push_back(std::move(fn)); }
    /** @brief 停止フェーズのコールバックを登録する。 */
    void on(Stop phase, Callback fn) { shutdown_.at(static_cast<unsigned>(phase)).push_back(std::move(fn)); }
    SendPort &send; ///< 送信ポート
    MainState state; ///< メインスレッド所有の実行時状態
    std::shared_ptr<Stores> stores; ///< 永続/共有ストア群
    std::shared_ptr<SessionRuntime> session; ///< セッションのランタイム
    std::shared_ptr<PlacementRuntime> placement; ///< 配置のランタイム
    std::shared_ptr<ProgressRuntime> progress; ///< Progress のランタイム
    std::shared_ptr<TopologyRuntime> topology; ///< トポロジのランタイム
    std::shared_ptr<SocialRuntime> social; ///< ソーシャルのランタイム
    std::shared_ptr<GameSharedRuntime> gameshared; ///< gameshared のランタイム
    std::shared_ptr<RecoveryRuntime> recovery; ///< 復旧のランタイム
    std::shared_ptr<AdminRuntime> admin; ///< 管理のランタイム
    std::shared_ptr<TransferRuntime> transfer; ///< 転送のランタイム
    WorkerExecutor workers; ///< ブロッキング処理用のワーカー実行器
    // Set by the host on SIGTERM/SIGINT: new logins are refused while connected players are logged out.
    bool draining{}; ///< シャットダウン中フラグ
    std::optional<std::chrono::steady_clock::time_point> shutdown_started; ///< 停止前のログアウト処理を始めた時刻（drain_sessions が設定）
    std::optional<std::uint64_t> stop_redis_outages; ///< 停止処理の開始時の store_redis_outages。停止中だけ値を持つ
    const Options config; ///< 起動設定
    Clock &clock; ///< 時計
    // Written by the host once per accepted start, before any startup callback.
    common::AuthTime boot_utc{minimum_utc};
    Entropy &entropy; ///< 乱数源
    GatewayMetrics *metrics{}; ///< メトリクス（未設定なら nullptr）
    /**
     * @brief パケットをシリアライズして制御チャネルへ送信キューに積む。
     * @tparam T 送信するパケット型
     * @param peer 宛先ピア
     * @param packet 送信するパケット
     * @return send.enqueue_control() の結果
     */
    template <class T> bool send_control(PeerKey peer, const T &packet) {
        netpacket::NetDataWriter writer;
        write_packet_or_throw(writer, packet);
        return send.enqueue_control(peer, writer.bytes());
    }
    std::function<std::optional<PeerKey>(const std::string &, std::uint16_t)> connect_zone; ///< ゾーン（ホスト名, ポート）へ接続を開始し、ピアキーを返す。失敗時は std::nullopt
    std::function<std::optional<Endpoint>(PeerKey)> peer_endpoint; ///< ピアのエンドポイントを返す
    // Live LNL state for this exact incarnation, including changes before disconnect polling.
    std::function<bool(PeerKey)> peer_is_connected; ///< ピアが接続中か
    std::function<PeerConnectionState(PeerKey)> peer_connection_state; ///< ピアの接続状態
    std::function<void(PeerKey)> invalidate_events; ///< ピアのイベントチャネルを無効化する
    std::function<bool(PeerKey)> zone_event_capability_current; ///< ゾーンのイベント機能が現行か
    std::function<bool(PeerKey)> disconnect, activate_events; ///< ピアを切断する / イベントチャネルを有効化する
    std::function<std::optional<std::size_t>(PeerKey, unsigned, bool)> reliable_queue; ///< ピア・チャネルの信頼性キュー長（取得できなければ std::nullopt）
    // Smoothed LiteNetLib round trip to a peer in milliseconds; empty when the peer is not current.
    std::function<std::optional<int>(PeerKey)> rtt_ms; ///< （上記コメント参照）
    std::function<void(GatewaySession &)> binding_permit; ///< バインディング ACK 後にセッションへ冒険許可を送る処理
    std::function<std::shared_ptr<const ActiveAdmissionSnapshot>(const GatewaySession &, const ZoneConnection &)>
        current_active_admission; ///< セッションとゾーン接続に対する現行のアクティブ・アドミッション
    std::function<bool(std::string_view session_id, std::string_view transfer_id)> has_pending_destination_transfer; ///< セッションに対し、指定転送IDの宛先側転送が保留中か
    std::function<void(PacketSource, lnl::View)> gameplay; ///< ゲームプレイ用チャネルの受信データを処理する
    std::vector<std::function<void(PeerKey, const lnl::Event &)>> peer_events; ///< ピアイベントのリスナー群
    /**
     * @brief ステージのコールバックを登録する。
     * @note Stage::housekeeping_lease は Stage::lease_renewal として登録される。
     */
    void on(Stage stage, Callback callback) {
        if (stage == Stage::housekeeping_lease)
            stage = Stage::lease_renewal;
        hooks_.at(static_cast<unsigned>(stage)).push_back(std::move(callback));
    }
    /**
     * @brief ステージに登録されたコールバックを登録順に実行する。
     * @note リース更新の時期はセッションごとに決まり、session.cpp のコールバックが判定する。
     */
    void run(Stage stage) {
        if (stage == Stage::housekeeping_lease)
            stage = Stage::lease_renewal;
        for (auto &fn : hooks_.at(static_cast<unsigned>(stage)))
            fn();
    }
    /**
     * @brief 側・チャネル別のプロセッサへパケット型 T のハンドラを登録する。
     * @tparam T パケット型（type_hash を持つ）
     * @param side client / zone
     * @param channel チャネル番号
     * @param handler (PacketSource, const T &) を受け取るハンドラ
     * @note チャネル1、またはゾーン側チャネル2では、制御パケットのメトリクスが加算される。
     */
    template <class T, class Handler> void subscribe(SocketSide side, unsigned channel, Handler handler) {
        processor_for(side, channel).subscribe<T>(
            [this, handler = std::move(handler)](const T &packet) {
                if (metrics &&
                    (source_.channel == 1 || (source_.channel == 2 && source_.peer.side == SocketSide::zone)))
                    metrics->dispatch_control(source_.peer.side == SocketSide::client, T::type_hash);
                handler(source_, packet);
            });
    }
    /** @brief バインディング ACK 用ハンドラを登録する。専用プロセッサと両側のチャネル1に登録する。 */
    template <class T, class Handler> void subscribe_binding_ack(Handler handler) {
        binding_ack_hash_ = T::type_hash;
        binding_ack_processor_.subscribe<T>([this, handler](const T &packet) { handler(source_, packet); });
        for (auto side : {SocketSide::client, SocketSide::zone})
            subscribe<T>(side, 1, handler);
    }
    /**
     * @brief 受信データを送信元・チャネルに応じたプロセッサで処理する。
     * @param source 送信元
     * @param data 受信バイト列
     * @return 読み取り結果
     * @note チャネル1では先頭がバインディング ACK なら、そのバッチを一括して先に処理する。チャネル1は deferred sends の begin/commit/abort で囲まれ、読み取りが ok のとき commit、失敗または例外のとき abort する。
     */
    netpacket::ReadResult receive(PacketSource source, lnl::View data) {
        auto previous = std::exchange(source_, source);
        struct Restore {
            PacketSource &target;
            PacketSource value;
            ~Restore() { target = value; }
        } restore{source_, previous};
        if (source.channel == 1 && binding_ack_hash_) {
            netpacket::NetDataReader prefix(data);
            std::uint64_t hash{};
            if (prefix.get(hash) && hash == *binding_ack_hash_) {
                // GatewayServer.cs:9249 takes the entire batch before reading the first ACK.
                netpacket::NetDataReader acknowledgements(data);
                data = {};
                try {
                    if (binding_ack_processor_.read_all_packets(acknowledgements) == netpacket::ReadResult::ok)
                        return netpacket::ReadResult::ok;
                } catch (...) {
                    // The ordinary control transaction receives the now-empty reader.
                }
            }
        }
        netpacket::NetDataReader reader(data);
        auto &processor = processor_for(source.peer.side, source.channel);
        if (source.channel != 1)
            return processor.read_all_packets(reader);
        state.sends.begin();
        netpacket::ReadResult result;
        try {
            result = processor.read_all_packets(reader);
        } catch (...) {
            state.sends.abort();
            throw;
        }
        if (result == netpacket::ReadResult::ok)
            state.sends.commit(send);
        else
            state.sends.abort();
        return result;
    }
};
/** @brief 各ユニット（セッション/配置/ストア/トポロジ/ソーシャル/gameshared/Progress/復旧/管理/転送）を Ports に登録する。 */
void register_units(Ports &);
/**
 * @brief メインループ1周分のステージ群を順に実行する。
 * @note 先頭で workers.rethrow_failure() を呼ぶ。
 */
void tick(Ports &);
/** @brief 周期処理（転送タイムアウト・パーティ招待・復旧・リース更新・管理タイムアウト・ゲージ）を実行する。 */
void housekeeping(Ports &);
} // namespace seamless::gateway
