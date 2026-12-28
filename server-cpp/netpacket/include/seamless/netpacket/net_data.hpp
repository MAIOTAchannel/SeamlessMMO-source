#pragma once

#include <array>
#include <bit>
#include <cstdint>
#include <limits>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <type_traits>
#include <utility>
#include <vector>

namespace seamless::netpacket {

using Bytes = std::vector<std::uint8_t>;
// .NET Guid.ToByteArray order (mixed endian relative to its printed form).
using Guid = std::array<std::uint8_t, 16>;

template<class T>
concept WireScalar = std::is_enum_v<T> || std::is_same_v<T, bool> ||
    std::is_same_v<T, std::int8_t> || std::is_same_v<T, std::uint8_t> ||
    std::is_same_v<T, std::int16_t> || std::is_same_v<T, std::uint16_t> ||
    std::is_same_v<T, std::int32_t> || std::is_same_v<T, std::uint32_t> ||
    std::is_same_v<T, std::int64_t> || std::is_same_v<T, std::uint64_t> ||
    std::is_same_v<T, char16_t> || std::is_same_v<T, float> || std::is_same_v<T, double>;

namespace detail {
template<class T>
struct WireBits { using type = std::make_unsigned_t<T>; };
template<> struct WireBits<float> { using type = std::uint32_t; };
template<> struct WireBits<double> { using type = std::uint64_t; };
}

class NetDataWriter {
public:
    [[nodiscard]] std::span<const std::uint8_t> bytes() const { return data_; }
    void clear() { data_.clear(); }
    void reserve(std::size_t size) { data_.reserve(size); }
    void put_raw(std::span<const std::uint8_t> value);
    bool put(const Guid& value);
    bool put(std::string_view value, std::size_t max_utf16_units = 0);
    bool put_large_string(std::string_view value);
    bool put_bytes_with_length(std::span<const std::uint8_t> value);

    template<WireScalar T>
    bool put(T value) {
        if constexpr (std::is_enum_v<T>) {
            return put(static_cast<std::underlying_type_t<T>>(value));
        } else if constexpr (std::is_same_v<T, bool>) {
            return put(static_cast<std::uint8_t>(value));
        } else {
            using U = typename detail::WireBits<T>::type;
            const auto bits = std::bit_cast<U>(value);
            for (std::size_t i = 0; i < sizeof(U); ++i) {
                data_.push_back(static_cast<std::uint8_t>(bits >> (8 * i)));
            }
            return true;
        }
    }

    template<class T>
    bool put(const std::vector<T>& values) {
        if (values.size() > std::numeric_limits<std::uint16_t>::max()) {
            return false;
        }
        const auto start = data_.size();
        put(static_cast<std::uint16_t>(values.size()));
        for (const auto& value : values) {
            if constexpr (std::is_same_v<T, bool>) {
                put(static_cast<bool>(value));
            } else if (!put(value)) {
                data_.resize(start);
                return false;
            }
        }
        return true;
    }

private:
    Bytes data_;
};

class NetDataReader {
public:
    explicit NetDataReader(std::span<const std::uint8_t> bytes) : remaining_(bytes) {}

    [[nodiscard]] std::size_t remaining() const { return remaining_.size(); }
    [[nodiscard]] std::optional<std::span<const std::uint8_t>> get_raw(std::size_t size);
    bool get(Guid& value);
    bool get(std::string& value, std::size_t max_utf16_units = 0);
    bool get_large_string(std::string& value);
    bool get_bytes_with_length(Bytes& value) { return get(value); }

    template<WireScalar T>
    bool get(T& value) {
        if constexpr (std::is_enum_v<T>) {
            std::underlying_type_t<T> bits{};
            if (!get(bits)) {
                return false;
            }
            value = static_cast<T>(bits);
        } else if constexpr (std::is_same_v<T, bool>) {
            std::uint8_t byte{};
            if (!get(byte)) {
                return false;
            }
            value = byte == 1;
        } else {
            using U = typename detail::WireBits<T>::type;
            const auto bytes = get_raw(sizeof(U));
            if (!bytes) {
                return false;
            }
            std::uint64_t bits{};
            for (std::size_t i = 0; i < sizeof(U); ++i) {
                bits |= static_cast<std::uint64_t>((*bytes)[i]) << (8 * i);
            }
            value = std::bit_cast<T>(static_cast<U>(bits));
        }
        return true;
    }

    template<class T>
    bool get(std::vector<T>& values) {
        auto reader = *this;
        std::uint16_t size{};
        if (!reader.get(size) || size > reader.remaining() / minimum_wire_size<T>()) {
            return false;
        }
        std::vector<T> decoded;
        decoded.reserve(size);
        for (std::uint16_t i = 0; i < size; ++i) {
            T value{};
            if (!reader.get(value)) {
                return false;
            }
            decoded.push_back(std::move(value));
        }
        values = std::move(decoded);
        *this = reader;
        return true;
    }

private:
    template<class T>
    static constexpr std::size_t minimum_wire_size() {
        if constexpr (std::is_same_v<T, bool>) {
            return 1;
        } else if constexpr (WireScalar<T> || std::is_same_v<T, Guid>) {
            return sizeof(T);
        } else {
            return sizeof(std::uint16_t);
        }
    }

    std::span<const std::uint8_t> remaining_;
};

} // namespace seamless::netpacket
