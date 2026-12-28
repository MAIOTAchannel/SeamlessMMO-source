#include <seamless/gateway/stores_realtime.hpp>
#include <seamless/gateway/social_chat.hpp>
#include <gtest/gtest.h>
using namespace seamless::gateway;

TEST(SocialChatTest, SanitizeReplacesLineBreaksAndStripsControls) {
    EXPECT_EQ("hello world", sanitize_chat("  hello\nworld  "));
    EXPECT_EQ("a b", sanitize_chat("a\tb"));
    EXPECT_EQ("ab", sanitize_chat("a\x01" "b"));
    EXPECT_EQ("ab", sanitize_chat("a\x1f" "b"));
    EXPECT_EQ("ab", sanitize_chat("a\x7f" "b"));
    EXPECT_EQ("ab", sanitize_chat("a\xc2\x85" "b"));
}
TEST(SocialChatTest, TruncatesAtTwoHundredUtf16CodeUnits) {
    const std::string prefix(199, 'a');
    EXPECT_EQ(prefix + "\xed\xa0\xbd", sanitize_chat(prefix + "\xf0\x9f\x98\x80"));
    EXPECT_EQ(std::string(200, 'a'), sanitize_chat(std::string(210, 'a')));
}
TEST(SocialChatTest, RateLimitCountsOnlyAcceptedMessagesAndExpiresAtWindowBoundary) {
    auto stores=make_in_memory_stores();
    auto &limit=*stores->chat_rate_limits;
    StoreTime time{};
    std::string text;
    for (int i=0;i<6;++i) {
        EXPECT_EQ(ChatSendResult::empty,try_send_chat(limit,"a",ChatChannel::say," \t",false,false,time,text));
        EXPECT_EQ(ChatSendResult::no_party,try_send_chat(limit,"a",ChatChannel::party,"x",false,false,time,text));
        EXPECT_EQ(ChatSendResult::no_guild,try_send_chat(limit,"a",ChatChannel::guild,"x",false,false,time,text));
    }
    for (int i=0;i<3;++i)
        EXPECT_EQ(ChatSendResult::accepted,try_send_chat(limit,"a",ChatChannel::guild,"x",false,true,time,text));
    EXPECT_EQ(ChatSendResult::rate_limited,try_send_chat(limit,"a",ChatChannel::say,"x",false,false,time,text));
    EXPECT_EQ(ChatSendResult::accepted,try_send_chat(limit,"b",ChatChannel::say,"x",false,false,time,text));
    EXPECT_EQ(ChatSendResult::rate_limited,try_send_chat(limit,"a",ChatChannel::say,"x",false,false,time+std::chrono::milliseconds(999),text));
    EXPECT_EQ(ChatSendResult::accepted,try_send_chat(limit,"a",ChatChannel::say,"x",false,false,time+std::chrono::seconds(1),text));
    auto *cleanup=dynamic_cast<IChatRateLimitCleanup*>(&limit);
    ASSERT_NE(nullptr,cleanup);
    cleanup->forget("a");
    EXPECT_EQ(ChatSendResult::accepted,try_send_chat(limit,"a",ChatChannel::say,std::string(220,'a'),false,false,time,text));
    EXPECT_EQ(200u,text.size());
}

TEST(SocialChatTest, RedisJsonReplacesTheSurrogateLeftByUtf16Truncation) {
    const std::string prefix(199,'a');
    const auto sliced=sanitize_chat(prefix+"\xf0\x9f\x98\x80");
    const auto json=store_detail::serialize_envelope({{"Text",chat_json_text(sliced)}});
    EXPECT_EQ("{\"Text\":\""+prefix+"\\uFFFD\"}",json);
}

TEST(SocialChatTest, InjectedRateLimitStoreReceivesTheUserTimeWindowAndBurst) {
    struct Recording final : IChatRateLimitStore {
        int calls{};
        StoreTime expected_time{};
        bool try_consume(std::string_view user, StoreTime now, StoreDuration window, int maximum) override {
            ++calls;
            EXPECT_EQ("user",user);
            EXPECT_EQ(expected_time,now);
            EXPECT_EQ(std::chrono::seconds(1),window);
            EXPECT_EQ(3,maximum);
            return false;
        }
    } store;
    store.expected_time=std::chrono::sys_days{std::chrono::year{2026}/8/2};
    std::string text;
    EXPECT_EQ(ChatSendResult::rate_limited,try_send_chat(store,"user",ChatChannel::global,"hello",false,false,store.expected_time,text));
    EXPECT_EQ(1,store.calls);
}
