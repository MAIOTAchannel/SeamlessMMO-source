#include <seamless/zone/outbox_runtime_host.hpp>
namespace seamless::zone {
OutboxRuntimeHost::OutboxRuntimeHost(PlacementOutboxRuntime &r, OutboxLifecycleRegistry &l, Coordinators c)
    : runtime_(r), registry_(l), coordinators_(c) {
    if (c.admission)
        c.admission->attach_host([this] { return ordinary_admission_open(); },
                                 [this] { coordinators_.admission = nullptr; });
}
OutboxRuntimeHost::~OutboxRuntimeHost() { request_shutdown(); }
bool OutboxRuntimeHost::ordinary_admission_open() const {
    return !stopping_ && (!coordinators_.recovery || coordinators_.recovery->ordinary_admission_open());
}
void OutboxRuntimeHost::drain_completions() {
    auto c = coordinators_;
    if (!stopping_ && c.admission)
        c.admission->before_host_drain();
    runtime_.pump();
    if (!stopping_ && c.recovery)
        c.recovery->drain_main_loop();
    if (c.permits)
        c.permits->drain_main_loop();
    if (c.close)
        c.close->drain_main_loop();
    if (c.retirement)
        c.retirement->drain_main_loop();
    if (c.transfer)
        c.transfer->drain_main_loop();
    if (!stopping_ && coordinators_.admission)
        coordinators_.admission->after_host_drain();
    if (c.sender)
        c.sender->pump();
    if (stopping_ && !stopped_ && runtime_.stopped()) {
        runtime_.pump();
        retained_.clear();
        stopped_ = true;
    }
}
std::optional<PlacementTuple> OutboxRuntimeHost::active_lifecycle_by_session(std::string_view id) const {
    if (stopping_ || runtime_.stopped())
        return {};
    return registry_.session(id);
}
void OutboxRuntimeHost::notify_event_submitted(std::string_view id) {
    if (!stopping_ && coordinators_.sender)
        coordinators_.sender->submitted(id);
}
std::optional<PlacementTuple> OutboxRuntimeHost::retained_during_shutdown(std::string_view id) const {
    auto it = retained_.find(id);
    if (it == retained_.end())
        return {};
    return it->second;
}
void OutboxRuntimeHost::request_shutdown() {
    if (stopping_)
        return;
    if (coordinators_.admission)
        coordinators_.admission->dispose();
    for (const auto &a : registry_.snapshot()) {
        auto tuple = registry_.session(a.join.session_id);
        if (tuple)
            retained_.emplace(tuple->session_id, *tuple);
    }
    stopping_ = true;
    auto c = coordinators_;
    if (c.sender)
        c.sender->stop();
    if (c.recovery)
        c.recovery->dispose();
    if (c.close)
        c.close->dispose();
    if (c.transfer)
        c.transfer->dispose();
    if (c.retirement)
        c.retirement->dispose();
    if (c.permits)
        c.permits->dispose();
    registry_.dispose();
    runtime_.request_stop();
}
} // namespace seamless::zone
