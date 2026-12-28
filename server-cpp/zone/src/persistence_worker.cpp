/**
 * @file persistence_worker.cpp
 * @brief 永続化(書き込み)ジョブを専用スレッドプールで実行するワーカーの実装。
 *
 * - ジョブは Key(所有者, 対象キー)ごとのFIFOキューに積まれる。同一キー内は直列、異なるキーは並行に実行する。
 * - 書き込み(@c write)はワーカースレッド上でロック外で実行し、完了コールバック(@c completion)は
 *   完了キューに積まれ、ゲームスレッドが deliver() / deliver_for() で取り出して呼ぶ。
 * - キューの容量は「待機中ジョブ数 + 予約(reserve)済みスロット数」で数える。満杯なら投入は false を返す。
 * - 書き込みや後始末が例外を投げると fatal() に保持し、以後の受付を止めて待機中ジョブを破棄する。
 *
 * @note 共有状態はすべて mutex_ で保護される。デストラクタは停止要求後に全スレッドを join する。
 */
#include <seamless/zone/persistence_worker.hpp>
#include <algorithm>
#include <stdexcept>

namespace seamless::zone {
/**
 * @brief 容量とスレッド数を指定してワーカースレッドを開始する。
 * @param capacity 待機中ジョブ数と予約数の合計の上限。0 は不可。
 * @param threads 異なるキーを並行に処理するスレッド数。0 は不可。
 * @throws std::invalid_argument capacity または threads が 0 の場合。
 */
PersistenceWorker::PersistenceWorker(std::size_t capacity, std::size_t threads) : capacity_(capacity) {
    if (!capacity_ || !threads)
        throw std::invalid_argument("worker capacity and thread count must be positive");
    threads_.reserve(threads);
    try {
        for (std::size_t i = 0; i < threads; ++i)
            threads_.emplace_back(&PersistenceWorker::run, this);
    } catch (...) {
        request_stop();
        for (auto &thread : threads_)
            thread.join();
        throw;
    }
}
/** @brief 受付を止め(request_stop)、キュー内の残りジョブと終了処理を完了させて全スレッドを join する。 */
PersistenceWorker::~PersistenceWorker() {
    request_stop();
    for (auto &thread : threads_)
        thread.join();
}
/**
 * @brief ジョブを投入する。
 * @return 受付停止中、または容量超過(待機数+予約数 >= capacity)なら false(投入されない)。
 * @throws std::invalid_argument write が空の場合。
 */
bool PersistenceWorker::submit(Key key, Generation generation, Job write, Job completion,
                               bool complete_if_discarded) {
    if (!write)
        throw std::invalid_argument("empty persistence job");
    std::lock_guard lock(mutex_);
    if (!accepting_ || queued_ + reserved_.size() >= capacity_)
        return false;
    enqueue_locked(std::move(key), generation, std::move(write), std::move(completion),
                   complete_if_discarded);
    return true;
}
/**
 * @brief 後で submit_reserved() するための容量を先取りする。
 * @return 確保したスロット。受付停止中・容量超過・トークン枯渇時は空。
 */
std::optional<PersistenceWorker::Slot> PersistenceWorker::reserve(Key key) {
    std::lock_guard lock(mutex_);
    if (!accepting_ || queued_ + reserved_.size() >= capacity_ || token_ == UINT64_MAX)
        return {};
    reserved_.emplace(++token_, std::move(key));
    return Slot{this, token_};
}
/** @brief 予約済みスロットを投入せずに解放する(他ワーカー由来のスロットは無視する)。 */
void PersistenceWorker::invalidate(Slot slot) {
    std::lock_guard lock(mutex_);
    if (slot.owner == this)
        reserved_.erase(slot.token);
}
/**
 * @brief 予約済みスロットを使ってジョブを投入する(容量は予約時に確保済みなので再チェックしない)。
 * @return スロットが無効・他ワーカー由来・使用済み、または受付停止中なら false。
 * @throws std::invalid_argument write が空の場合。
 */
bool PersistenceWorker::submit_reserved(Slot slot, Generation generation, Job write, Job completion,
                                        bool complete_if_discarded) {
    if (!write)
        throw std::invalid_argument("empty persistence job");
    std::lock_guard lock(mutex_);
    if (slot.owner != this)
        return false;
    auto node = reserved_.extract(slot.token);
    if (node.empty() || !accepting_)
        return false;
    enqueue_locked(std::move(node.mapped()), generation, std::move(write), std::move(completion),
                   complete_if_discarded);
    return true;
}
/**
 * @brief mutex_ 保持中に呼ぶ。キーのキューへ追加し、新規キーなら実行待ち(ready_)の末尾へ加える。
 * @details ready_ には待機中ジョブを持つキーが1つずつ入る。実行中のキーも到着順のまま並び、
 *          run() がその実行の終了まで読み飛ばす。
 */
void PersistenceWorker::enqueue_locked(Key key, Generation generation, Job write, Job completion,
                                       bool complete_if_discarded) {
    auto [it, inserted] = queues_.try_emplace(key);
    if (inserted)
        ready_.push_back(key);
    it->second.push_back({generation, std::move(write), std::move(completion), complete_if_discarded});
    ++queued_;
    changed_.notify_one();
}
/**
 * @brief 完了済みジョブの完了コールバックを、ゲームスレッドで全て呼び出す。
 * @details 完了キューをロック内で取り出してからロック外で呼ぶ。@p current が false を返したもの
 *          (削除・置換されたランタイムの完了)はコールバックを呼ばず捨てる。
 */
void PersistenceWorker::deliver(const std::function<bool(const Key &, Generation)> &current) {
    std::deque<Done> done;
    {
        std::lock_guard lock(mutex_);
        done.swap(done_);
    }
    for (auto &d : done)
        if (current(d.key, d.generation))
            d.completion();
}
/** @brief deliver() の所有者限定版。指定 owner の完了だけを取り出し、他の所有者の完了は残す。 */
void PersistenceWorker::deliver_for(std::string_view owner,
                                    const std::function<bool(const Key &, Generation)> &current) {
    std::deque<Done> local;
    {
        std::lock_guard lock(mutex_);
        std::erase_if(done_, [&](Done &item) {
            if (item.key.first != owner)
                return false;
            local.push_back(std::move(item));
            return true;
        });
    }
    for (auto &item : local)
        if (current(item.key, item.generation))
            item.completion();
}
/**
 * @brief 所有者の書き込みが全て終わった後に @p cleanup をワーカースレッドで1回実行するよう予約する。
 * @return ワーカーが停止済みなら false。
 * @throws std::invalid_argument cleanup が空、または同一ownerの後始末が既に登録済みの場合。
 */
bool PersistenceWorker::finish_owner(std::string owner, Job cleanup) {
    std::lock_guard lock(mutex_);
    if (stopped_)
        return false;
    if (!cleanup || !owner_finalizers_.try_emplace(std::move(owner), std::move(cleanup)).second)
        throw std::invalid_argument("duplicate or empty owner cleanup");
    changed_.notify_all();
    return true;
}
/**
 * @brief 新規受付を止める。キューに残るジョブは実行され、空になった後にスレッドが終了する。
 * @param after_queue 全ジョブと所有者後始末のあとに1回呼ぶプロセス全体の終了処理(最初に登録されたものだけ有効)。
 */
void PersistenceWorker::request_stop(Job after_queue) {
    std::lock_guard lock(mutex_);
    if (after_queue && !finalizer_ && !stopped_)
        finalizer_ = std::move(after_queue);
    accepting_ = false;
    changed_.notify_all();
}
/** @brief 指定ownerの未配送の完了が残っているか。 */
bool PersistenceWorker::has_completions(std::string_view owner) const {
    std::lock_guard lock(mutex_);
    return std::any_of(done_.begin(), done_.end(),
                       [owner](const Done &item) { return item.key.first == owner; });
}
bool PersistenceWorker::accepting() const {
    std::lock_guard lock(mutex_);
    return accepting_;
}
bool PersistenceWorker::stopped() const {
    std::lock_guard lock(mutex_);
    return stopped_;
}
std::exception_ptr PersistenceWorker::fatal() const {
    std::lock_guard lock(mutex_);
    return fatal_;
}
/**
 * @brief mutex_ 保持中に呼ぶ。待機中ジョブを全て破棄する。
 * @details complete_if_discarded が真で完了コールバックを持つジョブは、書き込まずに完了キューへ移す。
 */
void PersistenceWorker::discard_queued_locked() {
    ready_.clear();
    for (auto i = queues_.begin(); i != queues_.end();) {
        // 実行中の完了を先に配送するため、同じキーの破棄通知はその終了まで保留する。
        if (in_flight_keys_.contains(i->first)) {
            ++i;
            continue;
        }
        for (auto &work : i->second)
            if (work.complete_if_discarded && work.completion)
                done_.push_back({i->first, work.generation, std::move(work.completion)});
        queued_ -= i->second.size();
        i = queues_.erase(i);
    }
}
/**
 * @brief 各ワーカースレッドの本体。
 * @details 次のループを、受付停止かつ待機中・実行中のジョブが空になるまで回す。
 *          1. 待機中・実行中のジョブが残っていない所有者の後始末(finish_owner)があれば、ロックを外して実行する。
 *             後始末の間、他のスレッドは新しいジョブを始めない。
 *          2. なければ ready_ のうち実行中でない最初のキーから1ジョブを取り出し(残りがあればキーを末尾へ戻す)、
 *             ロック外で write を実行し、完了コールバックがあれば完了キューへ積む。
 *          3. どちらもなければ、状態が変わるまで待つ。
 *          write や後始末が例外を投げた場合は、最初のものを fatal_ に保持し、受付停止と待機ジョブの破棄を行う。
 *          最後に残った1スレッドだけが、プロセス全体の終了処理(finalizer_)、残りの所有者後始末の順に実行し、
 *          stopped_ を立てる。
 */
void PersistenceWorker::run() {
    std::unique_lock lock(mutex_);
    auto execute = [&](Job &job) {
        std::exception_ptr error;
        lock.unlock();
        try {
            job();
        } catch (...) {
            error = std::current_exception();
        }
        job = nullptr; // キャプチャの破棄で他のスレッドを待たせないよう、ロックの外で解放する。
        lock.lock();
        if (error) {
            if (!fatal_)
                fatal_ = error;
            accepting_ = false;
        }
        return !error;
    };
    for (;;) {
        if (finalizing_)
            return;
        if (!cleaning_owner_) {
            auto finalize = owner_finalizers_.begin();
            while (finalize != owner_finalizers_.end()) {
                const Key first_key{finalize->first, {}};
                const auto queued = queues_.lower_bound(first_key);
                const auto running = in_flight_keys_.lower_bound(first_key);
                if ((queued == queues_.end() || queued->first.first != finalize->first) &&
                    (running == in_flight_keys_.end() || running->first != finalize->first))
                    break;
                ++finalize;
            }
            if (finalize != owner_finalizers_.end()) {
                auto cleanup = std::move(finalize->second);
                owner_finalizers_.erase(finalize);
                cleaning_owner_ = true;
                if (!execute(cleanup))
                    discard_queued_locked();
                cleaning_owner_ = false;
                changed_.notify_all();
                continue;
            }
            // 読み飛ばすのは実行中のキーだけなので、走査はスレッド数で抑えられる。
            const auto next = std::find_if(ready_.begin(), ready_.end(), [&](const Key &key) {
                return !in_flight_keys_.contains(key);
            });
            if (next != ready_.end()) {
                auto key = std::move(*next);
                ready_.erase(next);
                auto it = queues_.find(key);
                Work work = std::move(it->second.front());
                it->second.pop_front();
                --queued_;
                if (it->second.empty())
                    queues_.erase(it);
                else
                    ready_.push_back(key);
                in_flight_keys_.insert(key);
                if (execute(work.write) && work.completion)
                    done_.push_back({key, work.generation, std::move(work.completion)});
                in_flight_keys_.erase(key);
                if (fatal_)
                    discard_queued_locked();
                if (!accepting_ || !owner_finalizers_.empty())
                    changed_.notify_all();
                else if (!ready_.empty())
                    changed_.notify_one();
                continue;
            }
            if (!accepting_ && in_flight_keys_.empty()) {
                finalizing_ = true;
                changed_.notify_all();
                break;
            }
        }
        changed_.wait(lock);
    }
    // A racing finish_owner can still arrive while the process-wide finalizer runs.
    if (auto cleanup = std::move(finalizer_)) {
        lock.unlock();
        try {
            cleanup();
        } catch (...) {
            lock.lock();
            if (!fatal_)
                fatal_ = std::current_exception();
            lock.unlock();
        }
        lock.lock();
    }
    while (!owner_finalizers_.empty()) {
        auto node = owner_finalizers_.extract(owner_finalizers_.begin());
        lock.unlock();
        try {
            node.mapped()();
        } catch (...) {
            lock.lock();
            if (!fatal_)
                fatal_ = std::current_exception();
            lock.unlock();
        }
        lock.lock();
    }
    stopped_ = true;
}
} // namespace seamless::zone
