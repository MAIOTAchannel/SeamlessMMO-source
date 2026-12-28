#pragma once
#include <functional>
#include <optional>
#include <span>
#include <string>
#include <string_view>

namespace seamless::common {
// Binary input and output are held in strings, including embedded NUL bytes.
std::optional<std::string> sha256(std::string_view data);
std::optional<std::string> hmac_sha256(std::string_view key, std::string_view data);
std::optional<std::string> pbkdf2_sha256(std::string_view password, std::string_view salt,
                                         int iterations, int size);
bool secure_random(std::span<unsigned char> bytes);
using RandomSource = std::function<bool(std::span<unsigned char>)>;
std::optional<std::string> make_guid(const RandomSource& random = secure_random);
bool is_guid_d(std::string_view guid);
bool fixed_time_equal(std::string_view left, std::string_view right);
std::string base64_encode(std::string_view bytes);
std::optional<std::string> base64_decode(std::string_view text);
std::string base64url_encode(std::string_view bytes);
std::optional<std::string> base64url_decode(std::string_view text, bool canonical = true);
}
