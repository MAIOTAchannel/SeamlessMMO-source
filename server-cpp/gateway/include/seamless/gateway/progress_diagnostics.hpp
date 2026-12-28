#pragma once
#include <seamless/gateway/progress_text.hpp>
#include <chrono>
#include <cmath>
#include <iostream>
#include <syncstream>

namespace seamless::gateway {
inline std::string progress_log_token(std::string_view value) {
    if(value.empty()) return "none";
    std::string token;
    for(auto cursor=value.begin(); cursor!=value.end() && token.size()<64;) {
        auto c=boost::locale::utf::utf_traits<char>::decode(cursor,value.end());
        bool safe=(c>='a'&&c<='z')||(c>='A'&&c<='Z')||(c>='0'&&c<='9')||c=='/'||c=='-'||c=='_'||c=='.';
        token.push_back(safe ? static_cast<char>(c) : '?');
        if(c>=0x10000 && c<=0x10ffff && token.size()<64) token.push_back('?');
    }
    return token;
}
inline std::string progress_failure_line(std::string_view source,std::string_view cause,std::string_view op,
    std::chrono::steady_clock::duration elapsed,std::string_view detail={}) {
    auto ms=std::chrono::duration<double,std::milli>(elapsed).count();
    return "[DBG-PROGRESS-SEND-FAILED] source="+std::string(source)+" cause="+std::string(cause)+
        " operation="+progress_log_token(op)+" elapsedMs="+std::to_string(std::llround(ms))+
        (detail.empty()?"":" detail="+progress_log_token(detail));
}
inline void log_progress_failure(std::string_view source,std::string_view cause,std::string_view op,
    std::chrono::steady_clock::time_point start,std::string_view detail={}) noexcept {
    try {
        std::osyncstream(std::cout)<<progress_failure_line(source,cause,op,std::chrono::steady_clock::now()-start,detail)<<'\n';
    } catch (...) {}
}
}
