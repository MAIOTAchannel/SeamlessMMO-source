#include <bit>
#include <openssl/evp.h>
#include <seamless/zone/outbox_journal_frame.hpp>
#include <stdexcept>

namespace seamless::zone {
namespace {
constexpr std::size_t maximum_payload = 32768 + 512;
constexpr std::size_t core_bytes = 46, prefix_bytes = 78, overhead = 110;
void append_uint(std::string &out, std::uint64_t v, int bytes) {
    for (int i = bytes - 1; i >= 0; --i)
        out.push_back(static_cast<char>(v >> (8 * i)));
}
std::uint64_t read_uint(std::string_view data) {
    std::uint64_t v = 0;
    for (unsigned char b : data)
        v = (v << 8) | b;
    return v;
}
} // namespace
std::string journal_sha256(std::string_view bytes) {
    unsigned int size = 0;
    unsigned char hash[EVP_MAX_MD_SIZE];
    if (!EVP_Digest(bytes.data(), bytes.size(), hash, &size, EVP_sha256(), nullptr) || size != 32)
        throw std::runtime_error("SHA-256 failed");
    return {reinterpret_cast<const char *>(hash), size};
}
std::string encode_journal_frame(JournalKind kind, std::int64_t sequence, std::string_view previous_hash,
                                 std::string_view payload) {
    if (previous_hash.size() != 32 || payload.size() > maximum_payload || sequence < 0)
        throw std::invalid_argument("invalid journal frame");
    std::string data;
    data.reserve(overhead + payload.size());
    data.push_back(static_cast<char>(kind));
    data.push_back(1);
    append_uint(data, static_cast<std::uint64_t>(sequence), 8);
    append_uint(data, payload.size(), 4);
    data.append(previous_hash);
    data += journal_sha256(data);
    data.append(payload);
    data += journal_sha256(data);
    return data;
}
FrameRead read_journal_frame(std::string_view &remaining, JournalFrame &frame) {
    if (remaining.size() < prefix_bytes)
        return FrameRead::partial;
    if (remaining[1] != 1 || remaining.substr(core_bytes, 32) != journal_sha256(remaining.substr(0, core_bytes)))
        return FrameRead::bad_prefix;
    auto size = read_uint(remaining.substr(10, 4));
    if (size > maximum_payload)
        return FrameRead::bad_length;
    if (remaining.size() < overhead + size)
        return FrameRead::partial;
    auto hash = remaining.substr(prefix_bytes + size, 32);
    if (hash != journal_sha256(remaining.substr(0, prefix_bytes + size)))
        return FrameRead::bad_hash;
    frame = {static_cast<JournalKind>(remaining[0]),
             std::bit_cast<std::int64_t>(read_uint(remaining.substr(2, 8))), std::string(remaining.substr(14, 32)),
             std::string(remaining.substr(prefix_bytes, size)), std::string(hash)};
    remaining.remove_prefix(overhead + size);
    return FrameRead::complete;
}
} // namespace seamless::zone
