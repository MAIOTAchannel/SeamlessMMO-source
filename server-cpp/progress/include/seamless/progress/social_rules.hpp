#pragma once

#include <cstdint>
#include <string>

namespace seamless::progress::social {

enum class Path { guild_command, guild_replay, guild_read, friend_command, friend_read };

struct Request {
    std::string user, auth, claim, gateway, id, operation, target, name, guild, from;
    std::int64_t protocol{}, session{}, epoch{}, token{}, revision{};
    bool null_name{}, null_id{}, null_gateway{}, null_user{}, null_target{}, null_from{};
};

std::string guild_hash(const Request& request);
std::string friend_hash(const Request& request);
bool valid_request(const Request& request, Path path);

}