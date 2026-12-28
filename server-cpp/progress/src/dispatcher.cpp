#include <seamless/progress/dispatcher.hpp>
#include <algorithm>
#include <seamless/common/http.hpp>
#include <stdexcept>
namespace seamless::progress {
using namespace std::chrono_literals;
UserCommandDispatcher::UserCommandDispatcher(Limits limits,Clock::duration timeout,Now now)
    :limits_(limits),timeout_(timeout),now_(std::move(now)) {
    if(!limits.users || !limits.pending || !limits.running || !limits.per_user || timeout<=0s)
        throw std::invalid_argument("Invalid user command limits");
}
void UserCommandDispatcher::scavenge(Clock::time_point now) {
    auto scans=std::min<std::size_t>(256,idle_.size());
    while(scans--) {
        auto user=std::move(idle_.front());idle_.pop_front();
        auto it=gates_.find(user);
        auto& gate=it->second;
        gate.queued=false;
        if(gate.leases) continue;
        if(now-gate.idle>10s) gates_.erase(it);
        else {idle_.push_back(std::move(user));gate.queued=true;}
    }
}
bool UserCommandDispatcher::run(const std::string& user,const std::function<void()>& action) {
    const auto* connection = common::current_http_connection();
    auto token = connection ? connection->cancellation : std::stop_token{};
    std::unique_lock lock(mutex_);
    if(token.stop_requested() || pending_>=limits_.pending) return false;
    auto start=now_();
    scavenge(start);
    if(!gates_.contains(user) && gates_.size()>=limits_.users) return false;
    auto& gate=gates_[user];
    if(gate.leases>=limits_.per_user) return false;
    ++gate.leases; ++pending_;
    auto release=[&] {
        --pending_;
        if(--gate.leases==0) {
            gate.idle=now_();
            if(!gate.queued) {idle_.push_back(user);gate.queued=true;}
        }
        changed_.notify_all();
    };
    if(!changed_.wait_for(lock,token,timeout_,[&]{return gate.owner==std::thread::id{};})) {
        release();return false;
    }
    gate.owner=std::this_thread::get_id();
    auto remaining=timeout_-(now_()-start);
    if(token.stop_requested() || remaining<=0s || !changed_.wait_for(lock,token,remaining,[&]{return running_<limits_.running;})) {
        gate.owner={};release();return false;
    }
    ++running_;lock.unlock();
    auto finish=[&] {lock.lock();--running_;gate.owner={};release();};
    try { action(); } catch(...) {finish();throw;}
    finish();return true;
}
bool UserCommandDispatcher::accept_mutation(const std::string& user,std::string_view operation) {
    std::lock_guard lock(mutex_);
    auto it=gates_.find(user);
    if(it==gates_.end() || it->second.owner!=std::this_thread::get_id()) return false;
    auto& gate=it->second;
    auto now=now_();
    if(gate.last_token && now>*gate.last_token)
        gate.tokens=std::min(4.,gate.tokens+2*std::chrono::duration<double>(now-*gate.last_token).count());
    gate.last_token=now;
    if(gate.tokens<1) return false;
    gate.tokens-=1;
    if(operation=="CreateTrade"){
        if(gate.last_create && now-*gate.last_create<10s) return false;
        gate.last_create=now;
    }
    return true;
}
}
