#include <seamless/progress/routes.hpp>

namespace seamless::progress {
void register_normal_invalidations(common::HttpServer&,Services&);
void register_normal_kill(common::HttpServer&,Services&);
void register_normal_session(common::HttpServer&,Services&);
void register_normal_replays(common::HttpServer&,Services&);
void register_normal_events(common::HttpServer&,Services&);
void register_normal_mutation(common::HttpServer&,Services&);
void register_normal_api(common::HttpServer& server, Services& services) {
    register_normal_kill(server,services);
    register_normal_session(server,services);
    register_normal_events(server,services);
    register_normal_mutation(server,services);
    register_normal_replays(server,services);
    register_normal_invalidations(server,services);
}
}

