#pragma once
#include <seamless/common/http.hpp>
#include <seamless/zonemanager/redis.hpp>

namespace seamless::zonemanager {
struct LeaseCredentials {
    std::string active, recovery, validator;
    static LeaseCredentials from_environment();
};

struct LeaseIdentity {
    std::string zone, user, placement;
    Number generation, epoch;
};

std::string identity_field(const LeaseIdentity& identity);
void register_lease_routes(common::HttpServer& server, Redis& redis, LeaseCredentials credentials);
}
