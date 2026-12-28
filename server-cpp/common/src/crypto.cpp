#include <seamless/common/crypto.hpp>
#include <openssl/crypto.h>
#include <openssl/evp.h>
#include <openssl/hmac.h>
#include <openssl/rand.h>
#include <algorithm>
#include <array>
#include <climits>

namespace seamless::common {
namespace {
constexpr std::string_view alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const unsigned char* bytes(std::string_view view) {
    return reinterpret_cast<const unsigned char*>(view.data());
}
}
std::optional<std::string> sha256(std::string_view data) {
    std::array<unsigned char, 32> digest{};
    if (EVP_Digest(data.data(), data.size(), digest.data(), nullptr, EVP_sha256(), nullptr) != 1)
        return std::nullopt;
    return std::string(reinterpret_cast<const char*>(digest.data()), digest.size());
}
std::optional<std::string> hmac_sha256(std::string_view key, std::string_view data) {
    std::array<unsigned char, 32> digest{};
    if (key.size() > INT_MAX || !HMAC(EVP_sha256(), key.empty() ? "" : key.data(),
        static_cast<int>(key.size()), bytes(data), data.size(), digest.data(), nullptr)) return std::nullopt;
    return std::string(reinterpret_cast<const char*>(digest.data()), digest.size());
}
std::optional<std::string> pbkdf2_sha256(std::string_view password, std::string_view salt,
                                         int iterations, int size) {
    if (password.size() > INT_MAX || salt.size() > INT_MAX || iterations <= 0 || size < 0)
        return std::nullopt;
    std::string result(static_cast<std::size_t>(size), '\0');
    if (PKCS5_PBKDF2_HMAC(password.data(), static_cast<int>(password.size()), bytes(salt),
        static_cast<int>(salt.size()), iterations, EVP_sha256(), size,
        reinterpret_cast<unsigned char*>(result.data())) != 1) return std::nullopt;
    return result;
}
bool secure_random(std::span<unsigned char> output) {
    return output.empty() || (output.size() <= INT_MAX &&
        RAND_bytes(output.data(), static_cast<int>(output.size())) == 1);
}
std::optional<std::string> make_guid(const RandomSource& random) {
    std::array<unsigned char, 16> raw{};
    if (!random(raw)) return std::nullopt;
    raw[6] = static_cast<unsigned char>((raw[6] & 15) | 64);
    raw[8] = static_cast<unsigned char>((raw[8] & 63) | 128);
    std::string result;
    for (std::size_t i = 0; i < raw.size(); ++i) {
        if (i == 4 || i == 6 || i == 8 || i == 10) result += '-';
        constexpr std::string_view hex = "0123456789abcdef";
        result += hex[raw[i] >> 4];
        result += hex[raw[i] & 15];
    }
    return result;
}
bool is_guid_d(std::string_view guid) {
    if (guid.size() != 36) return false;
    for (std::size_t i = 0; i < guid.size(); ++i) {
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (guid[i] != '-') return false;
        } else if (std::string_view("0123456789abcdef").find(guid[i]) == std::string_view::npos) {
            return false;
        }
    }
    return true;
}
bool fixed_time_equal(std::string_view left, std::string_view right) {
    return left.size() == right.size() && (left.empty() ||
        CRYPTO_memcmp(left.data(), right.data(), left.size()) == 0);
}
std::string base64_encode(std::string_view data) {
    std::string result;
    unsigned accumulator = 0;
    int bits = 0;
    for (const unsigned char byte : data) {
        accumulator = (accumulator << 8) | byte;
        bits += 8;
        while (bits >= 6) {
            bits -= 6;
            result += alphabet[(accumulator >> bits) & 63];
        }
    }
    if (bits) result += alphabet[(accumulator << (6 - bits)) & 63];
    while (result.size() % 4) result += '=';
    return result;
}
std::optional<std::string> base64_decode(std::string_view text) {
    std::string output;
    unsigned accumulator = 0;
    std::size_t symbols = 0, padding = 0;
    int bits = 0;
    for (const char ch : text) {
        if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\n') continue;
        if (ch == '=') {
            if (++padding > 2) return std::nullopt;
            continue;
        }
        const auto digit = alphabet.find(ch);
        if (padding || digit == alphabet.npos) return std::nullopt;
        ++symbols;
        accumulator = (accumulator << 6) | static_cast<unsigned>(digit);
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            output += static_cast<char>((accumulator >> bits) & 255);
        }
    }
    if ((symbols + padding) % 4) return std::nullopt;
    return output;
}
std::string base64url_encode(std::string_view data) {
    auto result = base64_encode(data);
    while (result.ends_with('=')) result.pop_back();
    std::replace(result.begin(), result.end(), '+', '-');
    std::replace(result.begin(), result.end(), '/', '_');
    return result;
}
std::optional<std::string> base64url_decode(std::string_view text, bool canonical) {
    if (canonical && text.empty()) return std::nullopt;
    std::string normalized(text);
    std::replace(normalized.begin(), normalized.end(), '-', '+');
    std::replace(normalized.begin(), normalized.end(), '_', '/');
    if (normalized.size() % 4 >= 2) normalized.append(4 - normalized.size() % 4, '=');
    auto result = base64_decode(normalized);
    if (result && canonical && base64url_encode(*result) != text) return std::nullopt;
    return result;
}
}
