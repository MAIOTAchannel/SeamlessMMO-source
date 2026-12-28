#pragma once
#include <cstdint>
#include <string>
#include <string_view>

namespace seamless::zone {
enum class JournalKind : unsigned char { header, enqueue, ack, seal };
struct JournalFrame {
    JournalKind kind;
    std::int64_t sequence;
    std::string previous_hash, payload, hash;
};
enum class FrameRead { complete, partial, bad_prefix, bad_length, bad_hash };
std::string journal_sha256(std::string_view bytes);
std::string encode_journal_frame(JournalKind kind, std::int64_t sequence, std::string_view previous_hash,
                                 std::string_view payload);
FrameRead read_journal_frame(std::string_view &remaining, JournalFrame &frame);
} // namespace seamless::zone
