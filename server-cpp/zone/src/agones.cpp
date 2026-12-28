#include <seamless/common/http.hpp>
#include <boost/asio.hpp>
#include <thread>
#include <seamless/zone/agones.hpp>
namespace seamless::zone {
Agones::Agones(std::string port) {
    if (!port.empty())
        base_ = "http://localhost:" + port;
}
std::future<bool> Agones::post(const char *path) {
    std::packaged_task<bool()> request([url = base_ + path] {
        common::HttpCall call;
        call.url = url;
        call.method = common::http::verb::post;
        call.body = "{}";
        call.headers.set("Content-Type", "application/json");
        auto r = common::http_request(call);
        return r.response && r.response->result_int() / 100 == 2;
    });
    auto result = request.get_future();
    std::thread(std::move(request)).detach();
    return result;
}
void Agones::update(float now, bool registered) {
    using namespace std::chrono_literals;
    if (base_.empty())
        return;
    if (health_.valid() && health_.wait_for(0s) == std::future_status::ready) {
        health_.get();
        next_health_ = now + 2.f;
    }
    if (!health_.valid() && now >= next_health_)
        health_ = post("/health");
    if (ready_.valid() && ready_.wait_for(0s) == std::future_status::ready) {
        announced_ = ready_.get();
        next_ready_ = now + 2.f;
    }
    if (registered && !announced_ && !ready_.valid() && now >= next_ready_)
        ready_ = post("/ready");
}
void Agones::shutdown() {
    if (base_.empty() || shutdown_sent_) return;
    shutdown_sent_ = true;
    // OnApplicationQuit submits the request before teardown and never reads the SDK response.
    namespace asio = boost::asio;
    using tcp = asio::ip::tcp;
    asio::io_context io;
    tcp::resolver resolver(io);
    boost::system::error_code error;
    auto endpoints = resolver.resolve("localhost", base_.substr(base_.rfind(':') + 1),
                                      tcp::resolver::numeric_service, error);
    if (error) return;
    tcp::socket socket(io);
    asio::steady_timer deadline(io, std::chrono::milliseconds(100));
    deadline.async_wait([&](auto ec) { if (!ec) socket.close(error); });
    const std::string request = "POST /shutdown HTTP/1.1\r\nHost: " + base_.substr(7) +
        "\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}";
    asio::async_connect(socket, endpoints, [&](auto ec, const auto&) {
        if (ec) { deadline.cancel(); return; }
        asio::async_write(socket, asio::buffer(request), [&](auto, auto) { deadline.cancel(); });
    });
    io.run();
}
} // namespace seamless::zone
