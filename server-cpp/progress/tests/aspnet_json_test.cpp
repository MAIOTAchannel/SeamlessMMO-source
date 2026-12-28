#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/json.hpp>

#include <gtest/gtest.h>
#include <limits>

namespace seamless::progress {
TEST(ProgressAspNetJson, MatchesMeasuredHttpResponseBytes) {
    using common::http::status;
    std::string text = "月é€🙂\U00020000\x7F\u0085\u00A0\u2028\u2029\u200D\uFEFF\uE000\u0378\uFFFD<&>+'\"\\";
    text.push_back('\0');
    text += "\b\f\n\r\t\x1F";
    boost::json::object payload{
        {"Z", text},
        {"Null", nullptr},
        {"Numbers", boost::json::array{
            std::numeric_limits<std::int64_t>::min(), std::numeric_limits<std::int64_t>::max(),
            std::numeric_limits<std::uint64_t>::max(), 0.0, -0.0, 1.0, 1.25, 1e-4, 1e-5,
            1e16, 1e17, 1e20, 1e21, 1e-10, 2.0, 1.23e18, 5e-324, 1.23e-4, 1.23e-5}},
        {"A", boost::json::object{{"月<&>", false}, {"\x01\"", nullptr}}}
    };
    // Captured from Results.Ok, Results.Json and Results.BadRequest on .NET 10.
    constexpr auto expected = R"json({"Z":"月é€\uD83D\uDE42\uD840\uDC00\u007F\u0085\u00A0\u2028\u2029‍\uFEFF\uE000\u0378�<&>+'\"\\\u0000\b\f\n\r\t\u001F","Null":null,"Numbers":[-9223372036854775808,9223372036854775807,18446744073709551615,0,-0,1,1.25,0.0001,1E-05,10000000000000000,1E+17,1E+20,1E+21,1E-10,2,1.23E+18,5E-324,0.000123,1.23E-05],"A":{"月<&>":false,"\u0001\"":null}})json";
    for (auto code : {status::ok, status::service_unavailable, status::bad_request}) {
        auto reply = aspnet_json_reply(code, payload);
        EXPECT_EQ(reply.result(), code);
        EXPECT_EQ(reply[common::http::field::content_type], "application/json; charset=utf-8");
        EXPECT_TRUE(reply.chunked());
        EXPECT_EQ(reply.body(), expected);
    }
}

TEST(ProgressAspNetJson, DefaultJsonReplyKeepsItsEscaping) {
    const auto reply = json_reply(common::http::status::ok, boost::json::object{{"Value", "月<\""}});
    EXPECT_EQ(reply.body(), R"json({"Value":"\u6708\u003C\u0022"})json");
}
}