#include <seamless/progress/social_rules.hpp>
#include <gtest/gtest.h>

namespace seamless::progress::social {
namespace {

Request fixture() {
    Request request;
    request.user = "alice";
    request.id = "00000000-0000-0000-0000-000000000200";
    request.auth = "00000000-0000-0000-0000-000000000010";
    request.claim = "00000000-0000-0000-0000-000000000009";
    request.gateway = "gateway";
    request.session = 1;
    request.epoch = 2;
    request.token = 3;
    return request;
}

TEST(ProgressSocial, GuildHashAndValidationMatchManagedService) {
    auto request = fixture();
    request.protocol = 2;
    request.operation = "Create";
    request.name = "  月 Guild  ";
    EXPECT_TRUE(valid_request(request, Path::guild_command));
    EXPECT_EQ(guild_hash(request), "40c83083d5c30dbe043a20eb5fc62ce4914cb927e1027f1f070f61df80d32876");
    request.gateway = "\u3000gateway";
    EXPECT_FALSE(valid_request(request, Path::guild_command));
    request.gateway = "gateway";
    request.id = "00000000-0000-0000-0000-00000000020A";
    EXPECT_FALSE(valid_request(request, Path::guild_command));
    request.id = "00000000-0000-0000-0000-00000000020a";
    request.guild = "unexpected";
    EXPECT_FALSE(valid_request(request, Path::guild_command));
}

TEST(ProgressSocial, FriendHashAndValidationMatchManagedService) {
    auto request = fixture();
    request.protocol = 1;
    request.operation = "Accept";
    request.target = "bob";
    request.revision = 7;
    EXPECT_TRUE(valid_request(request, Path::friend_command));
    EXPECT_EQ(friend_hash(request), "46b6c58fb322d2c921b3a7f84977fc20be7f38864068647d9eb763d4f7eec5c3");
    request.gateway = "\u3000gateway";
    EXPECT_FALSE(valid_request(request, Path::friend_command));
    request.gateway = "gateway";
    request.id = "00000000-0000-0000-0000-00000000020A";
    EXPECT_FALSE(valid_request(request, Path::friend_command));
    request.id = "00000000-0000-0000-0000-00000000020a";
    request.revision = 0;
    EXPECT_FALSE(valid_request(request, Path::friend_command));
}

}
}