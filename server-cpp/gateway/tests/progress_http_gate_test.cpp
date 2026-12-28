#include <gtest/gtest.h>
#include <seamless/gateway/progress_http.hpp>
using namespace std::chrono_literals;
namespace seamless::gateway {
TEST(ProgressNormalClient, IndependentQueuesDoNotShareCapacity) {
    using Callback = std::function<void(common::HttpResult)>;
    std::vector<Callback> poll_sent, foreground_sent;
    auto transport = [](std::vector<Callback> &sent) {
        return [&sent](common::HttpCall, Callback callback) { sent.push_back(std::move(callback)); };
    };
    NormalProgressHttp poll("http://localhost", "secret", 1s, 3s, 1, 1, transport(poll_sent));
    NormalProgressHttp foreground("http://localhost", "secret", 1s, 3s, 1, 1, transport(foreground_sent));
    auto now = std::chrono::steady_clock::time_point{};
    int busy = 0;
    auto completed = [&](NormalHttpResult result) { if (result.outcome == NormalHttpOutcome::busy) ++busy; };
    poll.post("/poll", "{}", {}, now, completed);
    poll.post("/poll", "{}", {}, now, completed);
    poll.post("/poll", "{}", {}, now, completed);
    foreground.post("/foreground", "{}", {}, now, completed);
    EXPECT_EQ(busy, 1);
    ASSERT_EQ(foreground_sent.size(), 1u);
    foreground_sent.front()({common::response(common::http::status::ok, "{}"), {}});
}
// NormalProgressClientTests.QueueDeadlineAndCallerCancellationDoNotOccupyCapacityPermanently
TEST(ProgressNormalClient, QueueDeadlineAndCancellationReleaseCapacity) {
    using Callback = std::function<void(common::HttpResult)>;
    std::vector<std::pair<common::HttpCall, Callback>> sent;
    NormalProgressHttp client(
        "http://localhost", "secret", 1s, 3s, 1, 1,
        [&](common::HttpCall call, Callback cb) { sent.emplace_back(std::move(call), std::move(cb)); });
    std::vector<NormalHttpOutcome> results;
    auto save = [&](NormalHttpResult r) { results.push_back(r.outcome); };
    auto now = std::chrono::steady_clock::time_point{};
    std::stop_source active, waiting;
    client.post("/busy", "{}", active.get_token(), now, save);
    client.post("/timeout", "{}", {}, now, save);
    client.post("/full", "{}", {}, now, save);
    EXPECT_EQ(results, (std::vector{NormalHttpOutcome::busy}));
    client.pump(now + 1s);
    EXPECT_EQ(results.size(), 2U);
    client.post("/cancel", "{}", waiting.get_token(), now + 1s, save);
    waiting.request_stop();
    client.pump(now + 1s);
    EXPECT_EQ(results.back(), NormalHttpOutcome::cancelled);
    ASSERT_EQ(sent.size(), 1U);
    EXPECT_EQ(sent[0].first.timeout, 3s);
    active.request_stop();
    EXPECT_TRUE(sent[0].first.cancellation.stop_requested());
    sent[0].second({{}, boost::system::errc::make_error_code(boost::system::errc::operation_canceled)});
    EXPECT_EQ(results.back(), NormalHttpOutcome::cancelled);
    client.post("/next", "{}", {}, now + 2s, save);
    ASSERT_EQ(sent.size(), 2U);
    sent[1].second({common::response(common::http::status::ok, "{}"), {}});
    EXPECT_EQ(results.back(), NormalHttpOutcome::response);
}
} // namespace seamless::gateway

#include <boost/asio/ip/tcp.hpp>
#include <boost/asio/read_until.hpp>
#include <boost/asio/streambuf.hpp>
#include <future>
#include <thread>
namespace seamless::gateway {
TEST(ProgressNormalClient, RealPoolCancelsDuringResponseRead) {
    namespace asio = boost::asio;
    using tcp = asio::ip::tcp;
    asio::io_context io;
    tcp::acceptor listener(io, {asio::ip::address_v4::loopback(), 0});
    auto port = listener.local_endpoint().port();
    std::promise<void> received;
    std::jthread service([&] {
        tcp::socket socket(io);
        listener.accept(socket);
        asio::streambuf headers;
        asio::read_until(socket, headers, "\r\n\r\n");
        received.set_value();
        char remaining[256];
        boost::system::error_code ec;
        while (!ec)
            socket.read_some(asio::buffer(remaining), ec);
    });
    NormalProgressHttp client("http://127.0.0.1:" + std::to_string(port), "secret", 1s, 3s);
    std::stop_source cancel;
    std::promise<NormalHttpResult> completed;
    auto result = completed.get_future();
    client.post("/api/progress/normal/session", "{}", cancel.get_token(), std::chrono::steady_clock::now(),
                [&](NormalHttpResult r) { completed.set_value(std::move(r)); });
    auto header_seen = received.get_future().wait_for(2s);
    cancel.request_stop();
    EXPECT_EQ(header_seen, std::future_status::ready);
    EXPECT_EQ(result.wait_for(1s), std::future_status::ready);
    EXPECT_EQ(result.get().outcome, NormalHttpOutcome::cancelled);
}
} // namespace seamless::gateway
namespace seamless::gateway {
// NormalProgressClient.cs:400-408 decides status first, then declared length, then bytes read.
TEST(ProgressNormalClient, ClassifiesStatusAndResponseSizeFromHeaders) {
    common::HttpResult next;
    NormalProgressHttp client("http://localhost", "secret", 1s, 3s, 1, 0,
        [&](common::HttpCall call, auto complete) {
            EXPECT_TRUE(call.skip_non_success_body);
            complete(std::move(next));
        });
    auto check = [&](common::http::status status, std::optional<std::uint64_t> length,
                     boost::system::error_code ec, std::string_view cause) {
        next = {common::response(status, ""), ec, length};
        testing::internal::CaptureStdout();
        client.post("/read", "{}", {}, std::chrono::steady_clock::now(), [](NormalHttpResult result) {
            EXPECT_EQ(result.outcome, NormalHttpOutcome::unavailable);
        });
        EXPECT_NE(testing::internal::GetCapturedStdout().find(cause), std::string::npos);
    };
    check(common::http::status::service_unavailable, 1048577, {}, "cause=HttpStatus");
    check(common::http::status::ok, 1048577, common::http::error::body_limit, "cause=ContentLengthTooLarge");
    check(common::http::status::ok, {}, common::http::error::body_limit, "cause=BodyTooLarge");
}
}
namespace seamless::gateway {
// NormalProgressClient.cs:389 releases the next waiter from the completing request,
// without waiting for the gateway loop.
TEST(ProgressNormalClient, CompletionStartsNextWaiterWithoutPump) {
    using Callback=std::function<void(common::HttpResult)>;
    std::vector<Callback> calls;
    NormalProgressHttp client("http://localhost","secret",1s,3s,1,1,
        [&](common::HttpCall, Callback complete){calls.emplace_back(std::move(complete));});
    unsigned finished=0;
    const auto now=std::chrono::steady_clock::now();
    for(unsigned i=0;i<2;++i)
        client.post("/command","{}",{},now,[&](NormalHttpResult r){
            EXPECT_EQ(r.outcome,NormalHttpOutcome::response);
            ++finished;
        });
    ASSERT_EQ(calls.size(),1U);
    auto first=std::move(calls[0]);
    first({common::response(common::http::status::ok,"{}"),{}});
    ASSERT_EQ(calls.size(),2U);
    auto second=std::move(calls[1]);
    second({common::response(common::http::status::ok,"{}"),{}});
    EXPECT_EQ(finished,2U);
}
}
#include <seamless/gateway/progress_command.hpp>
namespace seamless::gateway {
TEST(ProgressNormalClient, LogsInvalidDtoButAcceptsValidUnavailableResponse) {
    std::string wire;
    NormalProgressHttp client("http://localhost","secret",1s,3s,1,0,[&](common::HttpCall,auto finish) {
        finish({common::response(common::http::status::ok,wire),{}});
    });
    gameshared::NormalProgressCommand command;
    command.command_epoch=3;
    command.sequence=9;
    command.operation="UseItem";
    RemoteProgressConsumer consumer;
    for(auto outcome:{"UnknownOutcome","Unavailable"}) {
        wire=std::string(R"({"CommandEpoch":3,"NextSequence":9,"ChangedDomains":[],"Outcome":")")+outcome+R"("})";
        testing::internal::CaptureStdout();
        client.post("/api/progress/normal/command","{}",{},std::chrono::steady_clock::now(),[&](NormalHttpResult result){
            ASSERT_TRUE(result.valid_response);
            auto decoded=decode_normal_command(result.body,command,consumer,1,"test",true,result.valid_response.get());
            EXPECT_EQ(decoded.outcome,"Unavailable");
        });
        auto output=testing::internal::GetCapturedStdout();
        EXPECT_EQ(output.find("cause=InvalidResponse")!=std::string::npos,std::string_view(outcome)=="UnknownOutcome");
    }
}
}
namespace seamless::gateway {
TEST(ProgressNormalClient, AllSixteenActiveAndThirtyTwoWaitersReleaseExactlyOnce) {
    using Callback=std::function<void(common::HttpResult)>;
    std::vector<Callback> calls;
    NormalProgressHttp client("http://localhost","secret",1s,3s,16,32,
        [&](common::HttpCall, Callback complete){calls.emplace_back(std::move(complete));});
    std::array<unsigned,49> finished{};
    const auto now=std::chrono::steady_clock::now();
    for(unsigned i=0;i<finished.size();++i) {
        client.post("/command","{}",{},now,[&,i](NormalHttpResult r){
            EXPECT_EQ(r.outcome,i<48?NormalHttpOutcome::response:NormalHttpOutcome::busy);
            ++finished[i];
        });
    }
    EXPECT_EQ(finished.back(),1U);
    for(std::size_t batch=0;batch<3;++batch) {
        auto active=std::move(calls);
        calls.clear();
        ASSERT_EQ(active.size(),16U);
        for(auto &complete:active) complete({common::response(common::http::status::ok,"{}"),{}});
        client.pump(now);
    }
    EXPECT_TRUE(calls.empty());
    for (auto count:finished) EXPECT_EQ(count,1U);
}
}
