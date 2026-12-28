#include <packets.hpp>

#include <boost/json.hpp>
#include <gtest/gtest.h>

#include <algorithm>
#include <charconv>
#include <fstream>
#include <iterator>

namespace seamless::netpacket {
namespace {

template<class T>
void read_json(const boost::json::value& source, T& result) {
    if constexpr (std::is_same_v<T, std::string>) {
        result = source.as_string();
    } else if constexpr (std::is_same_v<T, bool>) {
        result = source.as_bool();
    } else if constexpr (WireScalar<T>) {
        using JsonNumber = std::conditional_t<std::is_same_v<T, char16_t>, std::uint16_t, T>;
        result = static_cast<T>(source.to_number<JsonNumber>());
    } else if constexpr (std::is_same_v<T, Guid>) {
        ASSERT_EQ(source.as_array().size(), result.size());
        for (std::size_t i = 0; i < result.size(); ++i) {
            read_json(source.as_array()[i], result[i]);
        }
    } else {
        result.clear();
        for (const auto& item : source.as_array()) {
            typename T::value_type decoded{};
            read_json(item, decoded);
            result.push_back(std::move(decoded));
        }
    }
}

template<class T>
void check_vectors(const boost::json::array& samples) {
    ASSERT_EQ(samples.size(), 2U);
    for (const auto& sample : samples) {
        const auto& input = sample.as_object().at("input").as_object();
        const auto hex = std::string_view(sample.as_object().at("hex").as_string());
        ASSERT_EQ(hex.size() % 2, 0U);
        Bytes expected;
        for (std::size_t i = 0; i < hex.size(); i += 2) {
            unsigned int byte{};
            const auto* end = hex.data() + i + 2;
            const auto result = std::from_chars(end - 2, end, byte, 16);
            ASSERT_EQ(result.ec, std::errc{});
            ASSERT_EQ(result.ptr, end);
            expected.push_back(static_cast<std::uint8_t>(byte));
        }

        T packet{};
        std::size_t fields = 0;
        ASSERT_TRUE(T::visit_fields(packet, [&](const char* name, auto& value) {
            ++fields;
            read_json(input.at(name), value);
            return !testing::Test::HasFatalFailure();
        }));
        ASSERT_EQ(fields, input.size());

        NetDataWriter writer;
        ASSERT_TRUE(NetPacketProcessor::write(writer, packet));
        EXPECT_TRUE(std::ranges::equal(writer.bytes(), expected));

        writer.clear();
        bool dispatched = false;
        NetPacketProcessor processor;
        processor.subscribe<T>([&](const T& received) {
            dispatched = true;
            EXPECT_TRUE(NetPacketProcessor::write(writer, received));
        });
        NetDataReader reader(expected);
        EXPECT_EQ(processor.read_packet(reader), ReadResult::ok);
        EXPECT_TRUE(dispatched);
        EXPECT_EQ(reader.remaining(), 0U);
        EXPECT_TRUE(std::ranges::equal(writer.bytes(), expected));
    }
}

TEST(NetPacketVectors, MatchesCSharpForEveryGeneratedType) {
    std::ifstream file(NETPACKET_VECTORS);
    ASSERT_TRUE(file);
    std::string text((std::istreambuf_iterator<char>(file)), {});
    auto vectors = boost::json::parse(text).as_object();
    std::size_t count = 0;
#define NETPACKET_TEST_TYPE(Type) \
    { \
        SCOPED_TRACE(Type::type_name); \
        ASSERT_NO_FATAL_FAILURE(check_vectors<Type>(vectors.at(Type::type_name).as_array())); \
        ++count; \
    }
#include <packet_catalog.inc>
#undef NETPACKET_TEST_TYPE
    EXPECT_EQ(count, vectors.size());
    EXPECT_GT(count, 0U);
    RecordProperty("wire_types", static_cast<int>(count));
}

}
}
