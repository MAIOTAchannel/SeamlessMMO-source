#include <seamless/netpacket/packet_processor.hpp>

#include <gtest/gtest.h>
#include <packets.hpp>

namespace seamless::netpacket {
namespace {

TEST(NetDataReader, RejectsTruncatedScalarAndString) {
    const Bytes input{4, 0, 'a'};
    NetDataReader reader(input);
    std::uint32_t number = 42;
    EXPECT_FALSE(reader.get(number));
    EXPECT_EQ(number, 42U);
    std::string value = "previous";
    EXPECT_FALSE(reader.get(value));
    EXPECT_EQ(value, "previous");
    EXPECT_EQ(reader.remaining(), input.size());
}

TEST(NetDataReader, RejectsOverlargeLengthBeforeAllocating) {
    const Bytes input{0xff, 0xff, 0x00, 0x00};
    NetDataReader reader(input);
    Bytes bytes{1};
    EXPECT_FALSE(reader.get_bytes_with_length(bytes));
    EXPECT_EQ(bytes, (Bytes{1}));
    std::vector<std::uint64_t> numbers;
    EXPECT_FALSE(reader.get(numbers));
    EXPECT_EQ(reader.remaining(), input.size());
}

TEST(NetDataReader, RejectsInvalidUtf8) {
    for (const Bytes& input : {Bytes{3, 0, 0xc0, 0xaf}, Bytes{4, 0, 0xed, 0xa0, 0x80},
                              Bytes{3, 0, 0xe2, 0x82}, Bytes{5, 0, 0xf4, 0x90, 0x80, 0x80}}) {
        NetDataReader reader(input);
        std::string decoded;
        EXPECT_FALSE(reader.get(decoded));
        EXPECT_EQ(reader.remaining(), input.size());
    }
}

TEST(NetData, LimitsStringsInUtf16Units) {
    NetDataWriter writer;
    EXPECT_FALSE(writer.put("A🙂B", 2));
    EXPECT_TRUE(writer.bytes().empty());
    ASSERT_TRUE(writer.put("A🙂B", 3));
    ASSERT_TRUE(writer.put("next"));
    auto reader = NetDataReader(writer.bytes());
    std::string value;
    ASSERT_TRUE(reader.get(value, 3));
    EXPECT_EQ(value, "A🙂");
    ASSERT_TRUE(reader.get(value, 3));
    EXPECT_TRUE(value.empty());
    EXPECT_EQ(reader.remaining(), 0U);
}

TEST(NetData, EnforcesLengthPrefixLimits) {
    NetDataWriter writer;
    EXPECT_FALSE(writer.put(std::string(65535, 'x')));
    EXPECT_TRUE(writer.bytes().empty());
    ASSERT_TRUE(writer.put(std::string(65534, 'x')));
    NetDataReader reader(writer.bytes());
    std::string value;
    ASSERT_TRUE(reader.get(value));
    EXPECT_EQ(value.size(), 65534U);
}

TEST(NetData, ByteArrayAccepts65535AndRejects65536) {
    Bytes payload(65535, 42);
    NetDataWriter writer;
    NetDataWriter array_writer;
    ASSERT_TRUE(writer.put_bytes_with_length(payload));
    ASSERT_TRUE(array_writer.put(payload));
    payload.push_back(43);
    EXPECT_FALSE(writer.put_bytes_with_length(payload));
    EXPECT_FALSE(array_writer.put(payload));
    payload.pop_back();

    for (const auto* output : {&writer, &array_writer}) {
        ASSERT_EQ(output->bytes().size(), 65537U);
        EXPECT_EQ(output->bytes()[0], 0xff);
        EXPECT_EQ(output->bytes()[1], 0xff);
        NetDataReader reader(output->bytes());
        Bytes decoded;
        ASSERT_TRUE(reader.get_bytes_with_length(decoded));
        EXPECT_EQ(decoded, payload);
        EXPECT_EQ(reader.remaining(), 0U);
    }
}

TEST(NetPacketProcessor, DispatchesConsecutivePacketsAndStopsAtUnknownHash) {
    using Packet = packets::ZoneRegisterPacket;
    static_assert(packet_hash(u"ZoneRegisterPacket") == Packet::type_hash);
    NetDataWriter writer;
    Packet packet;
    ASSERT_TRUE(NetPacketProcessor::write(writer, packet));
    ASSERT_TRUE(NetPacketProcessor::write(writer, packet));
    writer.put(std::uint64_t{0});
    writer.put(std::uint8_t{42});
    NetDataReader reader(writer.bytes());
    int received = 0;
    NetPacketProcessor processor;
    processor.subscribe<Packet>([&](const Packet&) { ++received; });
    EXPECT_EQ(processor.read_all_packets(reader), ReadResult::unknown_hash);
    EXPECT_EQ(received, 2);
    ASSERT_EQ(reader.remaining(), 1U);
    std::uint8_t tail{};
    ASSERT_TRUE(reader.get(tail));
    EXPECT_EQ(tail, 42);
}

TEST(NetPacketProcessor, RejectsIncompletePacketWithoutCallingHandler) {
    using Packet = packets::ZoneRegisterPacket;
    NetDataWriter writer;
    writer.put(Packet::type_hash);
    NetPacketProcessor processor;
    processor.subscribe<Packet>([](const Packet&) { ADD_FAILURE(); });
    NetDataReader truncated_hash(writer.bytes().first(7));
    EXPECT_EQ(processor.read_packet(truncated_hash), ReadResult::truncated_hash);
    NetDataReader truncated_payload(writer.bytes());
    EXPECT_EQ(processor.read_packet(truncated_payload), ReadResult::invalid_payload);
    EXPECT_EQ(truncated_payload.remaining(), sizeof(std::uint64_t));
}

}
}

