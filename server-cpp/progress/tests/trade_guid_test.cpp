#include <seamless/progress/input_rules.hpp>
#include <seamless/gameshared/contracts.hpp>
#include <gtest/gtest.h>

namespace seamless::progress {
TEST(ProgressTradeGuid, ReferenceFormatsNormalizeToLowercaseDashed) {
    constexpr auto expected = "abcdef01-2345-6789-abcd-ef0123456789";
    for (std::string input : {"ABCDEF0123456789ABCDEF0123456789",
            "ABCDEF01-2345-6789-ABCD-EF0123456789", "{ABCDEF01-2345-6789-ABCD-EF0123456789}",
            "(ABCDEF01-2345-6789-ABCD-EF0123456789)",
            "{0XABCDEF01,0X2345,0X6789,{0XAB,0XCD,0XEF,0X01,0X23,0X45,0X67,0X89}}"})
        EXPECT_EQ(parse_guid("\u3000" + input + "\u00a0"), expected);
    EXPECT_EQ(parse_guid("{0x1,0x10000,0x1,{0x1,0x2,0x3,0x4,0x5,0x6,0x7,0x8}}"),
              "00000001-0000-0001-0102-030405060708");
    EXPECT_FALSE(parse_guid("{0x1,0x1,0x1,{0x100,0x2,0x3,0x4,0x5,0x6,0x7,0x8}}"));
}
}

#include <seamless/progress/trade_hash.hpp>

TEST(ProgressTradeHash, MatchesProgressServerAssembly) {
    using namespace seamless::progress::trade;
    seamless::gameshared::TradeRequest request;
    request.operation="CreateTrade";request.peer_user_id="trade-b";
    EXPECT_EQ(input_hash(request),
        "FE2E3168825981E1ED16019AB29BAE80EFB471845A2491F13B86F1B530FA7854");
    EXPECT_EQ(offer_hash(0,0,{},{}),"8003495564402A2DED8D13B3BD8A8C359B442961EA757A0493E595277C37325B");
    EXPECT_EQ(offer_hash(7,0,{{"11111111-1111-1111-1111-111111111111","potion_small",1,2}},{}),
        "5F16DF33CF1F24C297FA1A31A7D2CDC4D43BAF2386F63D61673F5F5F35F8B962");
}

#include <seamless/progress/json.hpp>

TEST(ProgressTradeBody, MatchesManagedRequestBinding) {
    using namespace seamless;
    common::HttpRequest request;
    std::string text;
    request.body() = "{}";
    EXPECT_EQ(progress::read_json_body(request, text), common::http::status::unsupported_media_type);
    request.set(common::http::field::content_type, "text/example+json");
    EXPECT_EQ(progress::read_json_body(request, text), common::http::status::unsupported_media_type);
    request.set(common::http::field::content_type, "APPLICATION/vnd.x+JSON; v=1; ChArSeT=UTF-16");
    request.body() = std::string("\xff\xfe{\0}\0", 6);
    EXPECT_FALSE(progress::read_json_body(request, text));
    EXPECT_EQ(text, "{}");
    request.set(common::http::field::content_type, "application/json;charset=bad");
    EXPECT_EQ(progress::read_json_body(request, text), common::http::status::internal_server_error);
    request.body().clear();
    EXPECT_EQ(progress::read_json_body(request, text), common::http::status::bad_request);
}
