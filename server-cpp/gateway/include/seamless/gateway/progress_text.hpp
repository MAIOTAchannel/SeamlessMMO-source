#pragma once
#include <boost/locale/utf.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <cstddef>
#include <limits>
#include <string_view>
namespace seamless::gateway {
inline bool progress_nonblank(std::string_view value,
    std::size_t max_bytes=std::numeric_limits<std::size_t>::max(),
    std::size_t max_units=std::numeric_limits<std::size_t>::max()) {
    if (value.size()>max_bytes) return false;
    // NormalProgressClient.StrictUtf8AtMost rejects isolated surrogates. The shared .NET
    // text API also supports those code units for in-process interop.
    for (auto cursor=value.begin(); cursor!=value.end();) {
        const auto scalar=boost::locale::utf::utf_traits<char>::decode(cursor,value.end());
        if (scalar==boost::locale::utf::illegal || scalar==boost::locale::utf::incomplete) return false;
    }
    return !gameshared::is_null_or_whitespace(value) &&
        (max_units>=value.size() || gameshared::utf16_length(value)<=max_units);
}
}
