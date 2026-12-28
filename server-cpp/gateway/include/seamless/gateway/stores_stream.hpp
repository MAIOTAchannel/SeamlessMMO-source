#pragma once
#include "stores_connection.hpp"
#include <format>
namespace seamless::gateway::store_detail {
inline std::string iso(StoreTime t) {
    auto text = std::format("{:%FT%T}", t);
    while (text.back() == '0' && text.size() > 20)
        text.pop_back();
    if (text.back() == '.')
        text.pop_back();
    return text + "Z";
}
inline StoreTime parse_utc(std::string_view text) {
    if (text.size() < 20 || text.back() != 'Z')
        throw std::invalid_argument("Expected UTC timestamp");
    std::istringstream input{std::string(text)};
    StoreTime t;
    input >> std::chrono::parse("%FT%TZ", t);
    if (input.fail())
        throw std::invalid_argument("Invalid UTC timestamp");
    return t;
}
inline std::string binary64(const std::vector<std::uint8_t> &v) {
    if (v.empty())
        return {};
    return common::base64_encode({reinterpret_cast<const char *>(v.data()), v.size()});
}
inline std::vector<StoreStreamEntry> stream_rows(const redisReply &rows) {
    std::vector<StoreStreamEntry> result;
    if (rows.type == REDIS_REPLY_NIL)
        return result;
    if (rows.type != REDIS_REPLY_ARRAY)
        throw std::runtime_error("Invalid Redis stream response");
    for (size_t i = 0; i < rows.elements; ++i) {
        const auto &row = *rows.element[i];
        if (row.type != REDIS_REPLY_ARRAY || row.elements != 2)
            throw std::runtime_error("Invalid Redis stream entry");
        StoreStreamEntry entry{scalar(*row.element[0]), {}};
        const auto &fields = *row.element[1];
        for (size_t n = 0; n + 1 < fields.elements; n += 2)
            entry.values.emplace_back(scalar(*fields.element[n]), scalar(*fields.element[n + 1]));
        result.push_back(std::move(entry));
    }
    return result;
}
inline std::vector<StoreStreamEntry> read_streams(const redisReply &r) {
    if (r.type == REDIS_REPLY_NIL || !r.elements)
        return {};
    if (r.type != REDIS_REPLY_ARRAY || r.element[0]->elements != 2)
        throw std::runtime_error("Invalid Redis stream list");
    return stream_rows(*r.element[0]->element[1]);
}
void compose_streams(Stores &, const std::string &connection, const std::string &prefix, const std::string &gateway);
void compose_ghost(Stores &, const std::string &connection, const std::string &prefix);
} // namespace seamless::gateway::store_detail
