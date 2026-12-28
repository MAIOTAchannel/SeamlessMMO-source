#include <seamless/netpacket/net_data.hpp>

#include <algorithm>

namespace seamless::netpacket {
namespace {

// LiteNetLib uses strict UTF-8 with a UTF-16 code-unit limit (NetDataWriter.cs:588).
struct Utf8Prefix {
    std::size_t bytes{};
    std::size_t units{};
};

std::optional<Utf8Prefix> utf8_prefix(std::string_view value, std::size_t max_units = 0) {
    Utf8Prefix prefix;
    while (prefix.bytes < value.size() && (max_units == 0 || prefix.units < max_units)) {
        const auto lead = static_cast<std::uint8_t>(value[prefix.bytes]);
        std::size_t size = 1;
        std::uint32_t scalar = lead;
        std::uint32_t minimum = 0;
        if (lead >= 0xc2 && lead <= 0xdf) {
            size = 2;
            scalar = lead & 0x1fU;
            minimum = 0x80;
        } else if (lead >= 0xe0 && lead <= 0xef) {
            size = 3;
            scalar = lead & 0x0fU;
            minimum = 0x800;
        } else if (lead >= 0xf0 && lead <= 0xf4) {
            size = 4;
            scalar = lead & 0x07U;
            minimum = 0x10000;
        } else if (lead >= 0x80) {
            return std::nullopt;
        }
        if (size > value.size() - prefix.bytes) {
            return std::nullopt;
        }
        for (std::size_t i = 1; i < size; ++i) {
            const auto next = static_cast<std::uint8_t>(value[prefix.bytes + i]);
            if ((next & 0xc0U) != 0x80U) {
                return std::nullopt;
            }
            scalar = (scalar << 6) | (next & 0x3fU);
        }
        if (scalar < minimum || scalar > 0x10ffff || (scalar >= 0xd800 && scalar <= 0xdfff)) {
            return std::nullopt;
        }
        prefix.units += size == 4 ? 2U : 1U;
        if (max_units != 0 && prefix.units > max_units) {
            return std::nullopt; // .NET's truncated span ends in an unpaired surrogate.
        }
        prefix.bytes += size;
    }
    return prefix;
}

bool read_string(NetDataReader& reader, std::string& value, std::size_t bytes, std::size_t max_units) {
    if (bytes == 0) {
        value.clear();
        return true;
    }
    const auto raw = reader.get_raw(bytes);
    if (!raw) {
        return false;
    }
    const std::string_view utf8(reinterpret_cast<const char*>(raw->data()), raw->size());
    const auto scan = utf8_prefix(utf8);
    if (!scan) {
        return false;
    }
    // GetString(maxLength) consumes over-limit strings and returns the empty string.
    value = max_units != 0 && scan->units > max_units ? std::string{} : std::string(utf8);
    return true;
}

} // namespace

void NetDataWriter::put_raw(std::span<const std::uint8_t> value) {
    data_.insert(data_.end(), value.begin(), value.end());
}

bool NetDataWriter::put(const Guid& value) {
    put_raw(value);
    return true;
}

bool NetDataWriter::put(std::string_view value, std::size_t max_utf16_units) {
    const auto prefix = utf8_prefix(value, max_utf16_units);
    if (!prefix || prefix->bytes >= std::numeric_limits<std::uint16_t>::max()) {
        return false;
    }
    put(static_cast<std::uint16_t>(prefix->bytes == 0 ? 0 : prefix->bytes + 1));
    if (prefix->bytes != 0) {
        put_raw({reinterpret_cast<const std::uint8_t*>(value.data()), prefix->bytes});
    }
    return true;
}

bool NetDataWriter::put_large_string(std::string_view value) {
    if (value.size() > std::numeric_limits<std::int32_t>::max() || !utf8_prefix(value)) {
        return false;
    }
    put(static_cast<std::int32_t>(value.size()));
    if (!value.empty()) {
        put_raw({reinterpret_cast<const std::uint8_t*>(value.data()), value.size()});
    }
    return true;
}

bool NetDataWriter::put_bytes_with_length(std::span<const std::uint8_t> value) {
    if (value.size() > std::numeric_limits<std::uint16_t>::max()) {
        return false;
    }
    put(static_cast<std::uint16_t>(value.size()));
    put_raw(value);
    return true;
}

std::optional<std::span<const std::uint8_t>> NetDataReader::get_raw(std::size_t size) {
    if (size > remaining_.size()) {
        return std::nullopt;
    }
    auto prefix = remaining_.first(size);
    remaining_ = remaining_.subspan(size);
    return prefix;
}

bool NetDataReader::get(Guid& value) {
    auto raw = get_raw(value.size());
    if (!raw) {
        return false;
    }
    std::ranges::copy(*raw, value.begin());
    return true;
}

bool NetDataReader::get(std::string& value, std::size_t max_utf16_units) {
    auto reader = *this;
    std::uint16_t size{};
    if (!reader.get(size) || !read_string(reader, value, size == 0 ? 0 : size - 1U, max_utf16_units)) {
        return false;
    }
    *this = reader;
    return true;
}

bool NetDataReader::get_large_string(std::string& value) {
    auto reader = *this;
    std::int32_t size{};
    if (!reader.get(size) || !read_string(reader, value, size <= 0 ? 0 : static_cast<std::size_t>(size), 0)) {
        return false;
    }
    *this = reader;
    return true;
}

} // namespace seamless::netpacket

