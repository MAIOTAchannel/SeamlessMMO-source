#pragma once
#include <arpa/inet.h>
#include <boost/json.hpp>
#include <charconv>
#include <cmath>
#include <climits>
#include <deque>
#include <random>
#include <hiredis/hiredis.h>
#include <hiredis/hiredis_ssl.h>
#include <mutex>
#include <openssl/ssl.h>
#include <poll.h>
#include <seamless/common/crypto.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/stores_realtime.hpp>
#include <seamless/gateway/stores_scripts.hpp>
#include <sstream>
#include <thread>

namespace seamless::gateway {
namespace store_detail {
using Reply = std::unique_ptr<redisReply, decltype(&freeReplyObject)>;
using Words = std::vector<std::string>;
inline std::string scalar(const redisReply &r) {
    if (r.type == REDIS_REPLY_INTEGER)
        return std::to_string(r.integer);
    if (r.type != REDIS_REPLY_STRING && r.type != REDIS_REPLY_STATUS)
        throw std::runtime_error("Invalid Redis scalar");
    return {r.str, r.len};
}
inline int number(std::string_view text, int minimum) {
    int result{};
    auto [end, ec] = std::from_chars(text.data(), text.data() + text.size(), result);
    if (ec != std::errc{} || end != text.data() + text.size() || result < minimum)
        throw std::invalid_argument("Invalid Redis numeric option");
    return result;
}
class RedisSocket {
  public:
    enum class Mode { dedicated, pooled, lazy_pooled };
  private:
    std::string host_, user_, password_;
    bool tls_{};
    std::string tls_host_;
    int port_{0}, db_{}, timeout_{5000}, connect_timeout_{};
    std::unique_ptr<redisContext, decltype(&redisFree)> ctx_{nullptr, redisFree};
    std::map<std::string, std::string, std::less<>> hashes_;
    using Clock = std::chrono::steady_clock;
    using Millis = std::chrono::milliseconds;
    Clock::time_point retry_at_{};
    unsigned failed_connects_{};
    int io_timeout_{}, async_timeout_{};
    const bool wait_for_reconnect_;
    const Clock::time_point heartbeat_origin_;
    static constexpr Millis heartbeat_{1000};

    Clock::time_point sync_deadline() const { return Clock::now() + Millis(timeout_); }
    Clock::time_point async_deadline() const {
        // StackExchange.Redis expires asynchronous messages on a multiplexer heartbeat.
        const auto age = Clock::now() + Millis(async_timeout_) - heartbeat_origin_;
        return heartbeat_origin_ + heartbeat_ * (age / heartbeat_ + 1);
    }
    void use_remaining(Clock::time_point deadline) {
        const auto left = std::chrono::ceil<Millis>(deadline - Clock::now());
        if (left <= Millis::zero()) {
            ctx_.reset(); // Any unread pipeline replies belong to this connection only.
            throw StoreRedisTimeout("Redis command timed out");
        }
        set_io_timeout(static_cast<int>(std::min(left, Millis(INT_MAX)).count()));
    }
    [[noreturn]] void io_failed() {
        const bool timeout = ctx_->err == REDIS_ERR_TIMEOUT ||
            (ctx_->err == REDIS_ERR_IO && (errno == EAGAIN || errno == EWOULDBLOCK || errno == ETIMEDOUT));
        ctx_.reset();
        if (timeout) throw StoreRedisTimeout("Redis command timed out");
        throw StoreRedisConnectionError("Redis response unavailable");
    }

    void set_io_timeout(int milliseconds) {
        if (io_timeout_ != milliseconds) {
            timeval io{milliseconds / 1000, (milliseconds % 1000) * 1000};
            if (redisSetTimeout(ctx_.get(), io) != REDIS_OK) {
                ctx_.reset();
                throw StoreRedisConnectionError("Redis timeout setup failed");
            }
            io_timeout_ = milliseconds;
        }
    }
    void append(const Words &words) {
        std::vector<const char *> data;
        std::vector<size_t> lengths;
        for (const auto &word : words) {
            data.push_back(word.data());
            lengths.push_back(word.size());
        }
        if (redisAppendCommandArgv(ctx_.get(), static_cast<int>(words.size()), data.data(), lengths.data()) != REDIS_OK)
            io_failed();
    }
    void flush(Clock::time_point deadline) {
        int done = 0;
        while (!done) {
            use_remaining(deadline);
            if (redisBufferWrite(ctx_.get(), &done) != REDIS_OK) io_failed();
        }
    }
    Reply read_reply(Clock::time_point deadline) {
        for (;;) {
            use_remaining(deadline);
            void *reply{};
            if (redisGetReplyFromReader(ctx_.get(), &reply) != REDIS_OK) io_failed();
            if (reply) return {static_cast<redisReply *>(reply), freeReplyObject};
            if (redisBufferRead(ctx_.get()) != REDIS_OK) io_failed();
        }
    }
    Reply raw(const Words &words, Clock::time_point deadline) {
        append(words);
        flush(deadline);
        return read_reply(deadline);
    }
    static void check(const redisReply &r) {
        if (r.type == REDIS_REPLY_ERROR) {
            const std::string_view message(r.str, r.len);
            throw StoreRedisServerError(std::string(message.substr(0, message.find(' '))));
        }
    }
    static void check_handshake(const redisReply &reply) {
        if (reply.type == REDIS_REPLY_ERROR)
            throw StoreRedisConnectionError("Redis connection setup failed");
    }
    void start_tls() {
        std::unique_ptr<SSL_CTX, decltype(&SSL_CTX_free)> cfg(SSL_CTX_new(TLS_client_method()), SSL_CTX_free);
        if (!cfg || SSL_CTX_set_default_verify_paths(cfg.get()) != 1)
            throw std::runtime_error("Redis TLS trust unavailable");
        SSL_CTX_set_verify(cfg.get(), SSL_VERIFY_PEER, nullptr);
        std::unique_ptr<SSL, decltype(&SSL_free)> ssl(SSL_new(cfg.get()), SSL_free);
        if (!ssl)
            throw std::runtime_error("Redis TLS allocation failed");
        auto &server = tls_host_.empty() ? host_ : tls_host_;
        std::array<unsigned char, 16> ip{};
        if (inet_pton(AF_INET, server.c_str(), ip.data()) == 1 || inet_pton(AF_INET6, server.c_str(), ip.data()) == 1) {
            if (X509_VERIFY_PARAM_set1_ip_asc(SSL_get0_param(ssl.get()), server.c_str()) != 1)
                throw std::runtime_error("Redis TLS endpoint identity invalid");
        } else if (SSL_set1_host(ssl.get(), server.c_str()) != 1 ||
                   SSL_set_tlsext_host_name(ssl.get(), server.c_str()) != 1)
            throw std::runtime_error("Redis TLS endpoint identity invalid");
        if (redisInitiateSSL(ctx_.get(), ssl.get()) != REDIS_OK)
            throw std::runtime_error("Redis TLS handshake failed");
        ssl.release(); // The connected hiredis context owns the SSL object.
    }
    void connect(Clock::time_point deadline) {
        const auto budget = std::min(Millis(connect_timeout_), std::chrono::ceil<Millis>(deadline - Clock::now()));
        if (budget <= Millis::zero())
            throw StoreRedisConnectionError("Redis connection setup timed out");
        const auto connection_ms = budget.count();
        timeval limit{connection_ms / 1000, (connection_ms % 1000) * 1000};
        ctx_.reset(redisConnectWithTimeout(host_.c_str(), port_, limit));
        try {
            if (!ctx_ || ctx_->err)
                throw StoreRedisConnectionError("Redis connection unavailable");
            io_timeout_ = 0;
            auto set_remaining = [&] {
                const auto remaining = std::chrono::ceil<Millis>(deadline - Clock::now());
                if (remaining <= Millis::zero())
                    throw StoreRedisConnectionError("Redis connection setup timed out");
                set_io_timeout(static_cast<int>(std::min(Millis(timeout_), remaining).count()));
            };
            auto handshake = [&](const Words &words) {
                check_handshake(*raw(words, std::min(deadline, Clock::now() + Millis(timeout_))));
            };
            if (tls_) {
                set_remaining();
                start_tls();
            }
            if (!user_.empty())
                handshake({"AUTH", user_, password_});
            else if (!password_.empty())
                handshake({"AUTH", password_});
            handshake({"PING"});
            if (db_)
                handshake({"SELECT", std::to_string(db_)});
            hashes_.clear();
            set_io_timeout(timeout_);
        } catch (...) {
            ctx_.reset();
            throw;
        }
    }

  public:
    explicit RedisSocket(const std::string &config, Mode mode = Mode::dedicated,
                         Clock::time_point heartbeat_origin = Clock::now())
        : wait_for_reconnect_(mode != Mode::dedicated), heartbeat_origin_(heartbeat_origin) {
        std::istringstream parts(config);
        std::string part;
        while (std::getline(parts, part, ',')) {
            auto eq = part.find('=');
            if (eq != std::string::npos) {
                auto key = part.substr(0, eq), value = part.substr(eq + 1);
                std::ranges::transform(key, key.begin(),
                                       [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
                if (key == "password")
                    password_ = value;
                else if (key == "user")
                    user_ = value;
                else if (key == "defaultdatabase")
                    db_ = number(value, 0);
                else if (key == "synctimeout")
                    timeout_ = number(value, 1);
                else if (key == "asynctimeout")
                    async_timeout_ = number(value, 1);
                else if (key == "connecttimeout")
                    connect_timeout_ = number(value, 1);
                else if (key == "sslhost")
                    tls_host_ = value;
                else if (key == "ssl") {
                    std::ranges::transform(value, value.begin(),
                                           [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
                    if (value != "true" && value != "false")
                        throw std::invalid_argument("Invalid Redis TLS option");
                    tls_ = value == "true";
                }
            } else {
                if (!host_.empty())
                    throw std::invalid_argument("Multiple Redis endpoints unavailable");
                if (part.starts_with('[')) {
                    auto close = part.find(']');
                    if (close == part.npos)
                        throw std::invalid_argument("Invalid IPv6 Redis endpoint");
                    host_ = part.substr(1, close - 1);
                    if (close + 1 < part.size()) {
                        if (part[close + 1] != ':')
                            throw std::invalid_argument("Invalid Redis port");
                        port_ = number(part.substr(close + 2), 1);
                    }
                } else {
                    auto colon = part.find(':');
                    if (colon != part.npos && colon == part.rfind(':')) {
                        host_ = part.substr(0, colon);
                        port_ = number(part.substr(colon + 1), 1);
                    } else
                        host_ = part;
                }
                if (host_.empty() || port_ > 65535)
                    throw std::invalid_argument("Invalid Redis endpoint");
            }
        }
        if (host_.empty())
            throw std::invalid_argument("Missing Redis endpoint");
        if (!port_)
            port_ = tls_ ? 6380 : 6379;
        if (!async_timeout_) async_timeout_ = timeout_;
        if (!connect_timeout_)
            connect_timeout_ = std::max(5000, timeout_);
        if (mode != Mode::lazy_pooled)
            connect(Clock::now() + Millis(connect_timeout_));
    }

    // ConnectionMultiplexer queues synchronous commands while disconnected. Wait only before
    // sending: a lost reply cannot prove that a mutating command was never applied.
    void await_connection(Clock::time_point deadline) {
        if (!wait_for_reconnect_) {
            if (!ctx_) connect(deadline);
            return;
        }
        if (ctx_) {
            pollfd fd{ctx_->fd, POLLRDHUP, 0};
            if (poll(&fd, 1, 0) > 0 && (fd.revents & (POLLRDHUP | POLLHUP | POLLERR | POLLNVAL)))
                ctx_.reset();
        }
        if (ctx_) return;
        for (;;) {
            std::this_thread::sleep_until(std::min(deadline, retry_at_));
            if (Clock::now() >= deadline)
                throw StoreRedisConnectionError("Redis connection unavailable within syncTimeout");
            try {
                connect(deadline);
            } catch (const StoreRedisConnectionError &) {
                schedule_reconnect();
                continue;
            } catch (const StoreRedisTimeout &) {
                schedule_reconnect();
                continue;
            }
            failed_connects_ = 0;
            retry_at_ = {};
            if (Clock::now() >= deadline)
                throw StoreRedisConnectionError("Redis connection unavailable within syncTimeout");
            return;
        }
    }

  private:
    void schedule_reconnect() {
        // StackExchange.Redis 2.10.1, ExponentialRetry and ConfigurationOptions.ReconnectRetryPolicy.
        const int minimum = std::max(1, connect_timeout_ / 2);
        const double maximum = std::max(minimum, 10000);
        const int upper = static_cast<int>(std::min(maximum, minimum * std::pow(1.1, failed_connects_)));
        if (upper < maximum)
            ++failed_connects_;
        thread_local std::mt19937 random(std::random_device{}());
        retry_at_ = Clock::now() + Millis(std::uniform_int_distribution<int>(
            minimum, std::max(minimum, upper - 1))(random));
    }

  public:
    void ensure_group(const std::string &key, const std::string &group) {
        auto deadline = sync_deadline();
        await_connection(deadline);
        auto r = raw({"XGROUP", "CREATE", key, group, "0-0", "MKSTREAM"}, deadline);
        if (r->type == REDIS_REPLY_ERROR && std::string_view(r->str, r->len).find("BUSYGROUP") != std::string_view::npos)
            return;
        check(*r);
    }
    Reply next_message() {
        void *value{};
        if (!ctx_ || redisGetReplyFromReader(ctx_.get(), &value) != REDIS_OK)
            throw std::runtime_error("Redis subscription unavailable");
        if (value)
            return {static_cast<redisReply *>(value), freeReplyObject};
        pollfd fd{ctx_->fd, POLLIN, 0};
        int ready = poll(&fd, 1, 50);
        if (ready < 0 && errno != EINTR)
            throw std::runtime_error("Redis subscription poll failed");
        if (ready <= 0)
            return {nullptr, freeReplyObject};
        if ((fd.revents & (POLLERR | POLLHUP | POLLNVAL)) || redisBufferRead(ctx_.get()) != REDIS_OK ||
            redisGetReplyFromReader(ctx_.get(), &value) != REDIS_OK)
            throw std::runtime_error("Redis subscription disconnected");
        return {static_cast<redisReply *>(value), freeReplyObject};
    }
    Reply command(const Words &words) {
        auto deadline = sync_deadline();
        await_connection(deadline);
        auto result = raw(words, deadline);
        check(*result);
        return result;
    }
  private:
    bool append_script(const char *script, const Words &keys, const Words &args) {
        const auto found = hashes_.find(script);
        const bool load = found == hashes_.end();
        // StackExchange.Redis ScriptEvalMessage.GetMessages sends SCRIPT LOAD followed by
        // EVAL with the script body, in one pipeline; a lost reply is never grounds to replay.
        if (load) append({"SCRIPT", "LOAD", script});
        Words command{load ? "EVAL" : "EVALSHA", load ? script : found->second, std::to_string(keys.size())};
        command.insert(command.end(), keys.begin(), keys.end());
        command.insert(command.end(), args.begin(), args.end());
        append(command);
        return load;
    }
    void remember_load(const char *script, const redisReply &r) {
        if (r.type == REDIS_REPLY_STRING) hashes_[script] = std::string(r.str, r.len);
    }
    static bool no_script(const redisReply &r) {
        return r.type == REDIS_REPLY_ERROR && std::string_view(r.str, r.len).starts_with("NOSCRIPT ");
    }
  public:
    Reply eval(const char *script, const Words &keys, const Words &args) {
        auto deadline = sync_deadline();
        await_connection(deadline);
        for (;;) {
            const bool load = append_script(script, keys, args);
            flush(deadline);
            if (load) remember_load(script, *read_reply(deadline));
            auto result = read_reply(deadline);
            if (!load && no_script(*result)) {
                // EVALSHA explicitly did not execute. The C# synchronous retry gets
                // a fresh SyncTimeout; SCRIPT LOAD and EVAL within it share that deadline.
                hashes_.erase(script);
                deadline = sync_deadline();
                continue;
            }
            check(*result);
            return result;
        }
    }
    std::vector<bool> eval_batch(const char *script, const Words &keys, const std::vector<Words> &batch) {
        std::vector<bool> result(batch.size());
        if (batch.empty()) return result;
        struct Pending {
            std::size_t index;
            bool load;
            Clock::time_point deadline;
        };
        std::deque<Pending> pending;
        auto enqueue = [&](std::size_t index, Clock::time_point deadline) {
            pending.push_back({index, append_script(script, keys, batch[index]), deadline});
        };
        try {
            auto first_deadline = async_deadline();
            await_connection(first_deadline);
            for (std::size_t i = 0; i < batch.size(); ++i)
                enqueue(i, i == 0 ? first_deadline : async_deadline());
            flush(pending.back().deadline);
            while (!pending.empty()) {
                const auto item = pending.front();
                const auto last_deadline = pending.back().deadline;
                pending.pop_front();
                // Later requests may still need this stream. Consume expired replies
                // to keep RESP aligned, but never accept or replay an expired item.
                if (item.load) remember_load(script, *read_reply(last_deadline));
                auto reply = read_reply(last_deadline);
                if (Clock::now() >= item.deadline) continue;
                if (!item.load && no_script(*reply)) {
                    hashes_.erase(script);
                    enqueue(item.index, async_deadline());
                    flush(pending.back().deadline);
                } else {
                    result[item.index] = reply->type != REDIS_REPLY_NIL && reply->type != REDIS_REPLY_ERROR;
                }
            }
        } catch (const StoreRedisTimeout &) {
            // PublishBatch catches individual task failures; retain completed results.
        } catch (const StoreRedisConnectionError &) {
        }
        return result;
    }
};
class Connection {
    const std::string config_;
    const std::chrono::steady_clock::time_point heartbeat_origin_{std::chrono::steady_clock::now()};
    std::mutex slots_mutex_;
    std::map<std::thread::id, std::unique_ptr<RedisSocket>> slots_;
    RedisSocket &current() {
        auto id = std::this_thread::get_id();
        RedisSocket *socket;
        {
            std::lock_guard lock(slots_mutex_);
            auto &slot = slots_[id];
            if (!slot)
                slot = std::make_unique<RedisSocket>(config_, RedisSocket::Mode::lazy_pooled, heartbeat_origin_);
            socket = slot.get();
        }
        return *socket;
    }

  public:
    std::vector<bool> eval_batch(const char *script, const Words &keys, const std::vector<Words> &batch) {
        return current().eval_batch(script, keys, batch);
    }
    explicit Connection(std::string config) : config_(std::move(config)) {
        slots_.emplace(std::this_thread::get_id(), std::make_unique<RedisSocket>(config_, RedisSocket::Mode::pooled, heartbeat_origin_));
    }
    Reply command(const Words &words) { return current().command(words); }
    Reply eval(const char *script, const Words &keys, const Words &args) { return current().eval(script, keys, args); }
    void ensure_group(const std::string &key, const std::string &group) { current().ensure_group(key, group); }
};
inline std::string millis(StoreTime t) {
    return std::to_string(std::chrono::floor<std::chrono::milliseconds>(t).time_since_epoch().count());
}
inline std::string millis(StoreDuration d) {
    return std::to_string(std::chrono::duration_cast<std::chrono::milliseconds>(d).count());
}
inline StoreTime from_ms(const std::string &s) {
    auto ms = std::stoll(s);
    if (ms < -62135596800000LL || ms > 253402300799999LL)
        throw std::out_of_range("Invalid Redis expiry");
    return StoreTime{std::chrono::milliseconds(ms)};
}
} // namespace store_detail
} // namespace seamless::gateway
