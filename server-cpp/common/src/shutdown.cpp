#include <seamless/common/shutdown.hpp>
#include <boost/asio.hpp>
#include <csignal>
#include <stop_token>
#include <thread>
#include <mutex>
#include <vector>

namespace seamless::common {
struct ShutdownSignal::Impl {
    using Callback = std::stop_callback<std::function<void()>>;
    Impl() : signals(io, SIGINT, SIGTERM) {
        signals.async_wait([this](boost::system::error_code ec, int) {
            if (!ec) source.request_stop();
        });
        thread = std::thread([this] { io.run(); });
    }
    ~Impl() {
        io.stop();
        thread.join();
    }
    boost::asio::io_context io;
    boost::asio::signal_set signals;
    std::stop_source source;
    std::thread thread;
    std::mutex mutex;
    std::vector<std::unique_ptr<Callback>> callbacks;
};
ShutdownSignal::ShutdownSignal() : impl_(std::make_unique<Impl>()) {}
ShutdownSignal::~ShutdownSignal() = default;
void ShutdownSignal::request_stop() { impl_->source.request_stop(); }
bool ShutdownSignal::stop_requested() const { return impl_->source.stop_requested(); }
void ShutdownSignal::wait() const {
    auto source = impl_->source.get_token();
    std::atomic<bool> requested{false};
    std::stop_callback callback(source, [&] {
        requested.store(true);
        requested.notify_all();
    });
    requested.wait(false);
}
void ShutdownSignal::on_stop(std::function<void()> callback) {
    auto guard = std::make_unique<Impl::Callback>(impl_->source.get_token(), [cb = std::move(callback)] {
        try { cb(); } catch (...) {}
    });
    std::lock_guard lock(impl_->mutex);
    impl_->callbacks.push_back(std::move(guard));
}
}
