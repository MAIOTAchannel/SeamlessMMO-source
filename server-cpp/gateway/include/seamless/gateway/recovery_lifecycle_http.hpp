#pragma once
#include <seamless/gateway/ports.hpp>
#include <boost/json.hpp>
#include <future>
namespace seamless::gameshared { struct ZoneLifecycleAuthorityRecord; }
namespace seamless::gateway {
enum class LifecycleRoute {
    lookup, create, checkpoint, takeover, terminal_takeover, complete, completion_query, inspect,
    advance_close, advance_switch, prepared_cancel, event_lease, event_submit, gather_lease, gather_query
};
struct LifecycleHttpReply {
    std::string outcome{"Unavailable"};
    boost::json::object data;
};
class RecoveryHttpSlots;
class LifecycleHttp {
public:
    explicit LifecycleHttp(Ports &,unsigned concurrency=16,unsigned queue_capacity=32,
        std::chrono::milliseconds queue_timeout=std::chrono::seconds(1),
        std::chrono::milliseconds request_timeout=std::chrono::seconds(3));
    std::future<LifecycleHttpReply> submit(LifecycleRoute,boost::json::object);
private:
    std::string origin_,secret_;
    unsigned capacity_;
    std::chrono::milliseconds queue_timeout_,request_timeout_;
    std::shared_ptr<RecoveryHttpSlots> gate_;
    std::shared_ptr<std::atomic_uint> retained_;
};
bool lifecycle_claim_matches_record(const boost::json::object &,const gameshared::ZoneLifecycleAuthorityRecord &,std::string_view bytes);
bool valid_lifecycle_lookup_response(const boost::json::object &request,const boost::json::object &response);
std::optional<boost::json::object> lifecycle_response_json(LifecycleRoute,std::string_view);
}
