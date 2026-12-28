template<class Packet>
void check_gateway_control_vectors(const json::object& groups, std::int64_t now) {
    const auto& group = groups.at(Packet::type_name).as_object();
    for (const auto& entry : group.at("Rows").as_array()) {
        const auto& row = entry.as_object();
        SCOPED_TRACE(std::string(Packet::type_name) + "/" + text(row, "Name"));
        Packet packet;
        const auto& defaults = group.at("Defaults").as_object();
        const auto& changes = row.at("Change").as_object();
        ASSERT_TRUE(Packet::visit_fields(packet, [&](const auto key, auto& field) {
            const auto* value = changes.if_contains(key);
            if (!value) value = defaults.if_contains(key);
            if (!value) return true;
            using T = std::remove_cvref_t<decltype(field)>;
            if constexpr (std::is_same_v<T, std::vector<std::uint8_t>>) {
                field.resize(static_cast<std::size_t>(value->as_int64()));
            } else if constexpr (std::is_same_v<T, std::string>) {
                field = text(*value);
            } else if constexpr (std::is_same_v<T, bool>) {
                field = value->as_bool();
            } else if constexpr (std::is_integral_v<T>) {
                field = static_cast<T>(value->as_int64());
            }
            return true;
        }));
        if constexpr (requires { valid_gateway_control_packet(packet, now); }) {
            EXPECT_EQ(valid_gateway_control_packet(packet, now), row.at("Valid").as_bool());
            if (row.at("Valid").as_bool()) {
                EXPECT_TRUE(valid_gateway_control_packet(packet, packet.lease_expires_unix_milliseconds - 1));
                EXPECT_FALSE(valid_gateway_control_packet(packet, packet.lease_expires_unix_milliseconds));
            }
        } else {
            EXPECT_EQ(valid_gateway_control_packet(packet), row.at("Valid").as_bool());
        }
        if constexpr (std::is_same_v<Packet, netpacket::packets::ZoneProgressEventTerminal2Packet>) {
            EXPECT_EQ(acknowledgable_zone_progress_event(packet), row.at("Ack").as_bool());
        }
        if constexpr (std::is_same_v<Packet, netpacket::packets::ZoneProgressEventRequest2Packet>) {
            if (!row.at("Serialized").is_null()) {
                netpacket::NetDataWriter writer;
                ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, packet));
                EXPECT_EQ(writer.bytes().size(), row.at("Serialized").as_int64());
            }
        }
    }
}

TEST(GamesharedReference, GatewayControlPacketValidation) {
    using namespace netpacket::packets;
    const auto& fixture = vectors().at("GatewayControl").as_object();
    const auto& bounds = fixture.at("Bounds").as_object();
    EXPECT_EQ(zone_control_protocol_version, i32(bounds.at("ProtocolVersion")));
    EXPECT_EQ(minimum_zone_event_saved_bytes, bounds.at("MinSavedBytes").as_int64());
    EXPECT_EQ(maximum_zone_event_saved_bytes, bounds.at("MaxSavedBytes").as_int64());
    EXPECT_EQ(maximum_serialized_zone_event_request_bytes, bounds.at("MaxSerializedRequestBytes").as_int64());
    EXPECT_EQ(minimum_gather_permit_frozen_request_bytes, i32(bounds.at("MinFrozenRequestByteCount")));
    EXPECT_EQ(maximum_gather_permit_frozen_request_bytes, i32(bounds.at("MaxFrozenRequestByteCount")));
    json::object groups;
    for (const auto& value : fixture.at("Groups").as_array())
        groups.emplace(text(value.as_object(), "Type"), value);
    const auto now = fixture.at("Now").as_int64();
    check_gateway_control_vectors<ZoneAdmissionCommitted2Packet>(groups, now);
    check_gateway_control_vectors<ZoneAdmissionCommittedReceipt2Packet>(groups, now);
    check_gateway_control_vectors<ZoneProgressEventRequest2Packet>(groups, now);
    check_gateway_control_vectors<ZoneProgressEventTerminal2Packet>(groups, now);
    check_gateway_control_vectors<ZoneNormalCloseBegin2Packet>(groups, now);
    check_gateway_control_vectors<ZoneNormalCloseReady2Packet>(groups, now);
    check_gateway_control_vectors<ZoneSourceRetire2Packet>(groups, now);
    check_gateway_control_vectors<ZoneSourceRetireReceipt2Packet>(groups, now);
    check_gateway_control_vectors<ZoneSourceRetireConfirm2Packet>(groups, now);
    check_gateway_control_vectors<ZoneNormalRetirementApplied2Packet>(groups, now);
    check_gateway_control_vectors<ZoneNormalRetirementAppliedReceipt2Packet>(groups, now);
    check_gateway_control_vectors<ZoneTransferSkillHandoff2Packet>(groups, now);
    check_gateway_control_vectors<ZoneTransferSkillHandoffAck2Packet>(groups, now);
    check_gateway_control_vectors<ZoneGatherPermitRequest2Packet>(groups, now);
    check_gateway_control_vectors<ZoneGatherPermitGrant2Packet>(groups, now);
    check_gateway_control_vectors<ZoneGatherPermitRelease2Packet>(groups, now);
    check_gateway_control_vectors<ZoneGatherPermitReleaseReceipt2Packet>(groups, now);
    check_gateway_control_vectors<ZoneGatherPermitRecoveryOffer2>(groups, now);
    check_gateway_control_vectors<ZoneGatherPermitRecoveryClaim2>(groups, now);
}
