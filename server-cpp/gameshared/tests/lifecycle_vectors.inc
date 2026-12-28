template<class T>
T read_lifecycle_packet(const json::object& row) {
    T packet;
    T::visit_fields(packet, [&](std::string_view key, auto& field) {
        const auto& value = row.at("Fields").as_object().at(key);
        using Field = std::remove_cvref_t<decltype(field)>;
        if constexpr (std::is_same_v<Field, std::string>) field = text(value);
        else if constexpr (std::is_same_v<Field, netpacket::Bytes>) {
            auto decoded = common::base64_decode(text(value));
            if (!decoded) return false;
            field.assign(decoded->begin(), decoded->end());
        } else if constexpr (std::is_same_v<Field, bool>) field = value.as_bool();
        else field = static_cast<Field>(value.as_int64());
        return true;
    });
    return packet;
}

template<class T>
void check_lifecycle_packet(const json::object& row) {
    auto packet = read_lifecycle_packet<T>(row);
    const auto maximum = i32(row.at("Maximum"));
    const auto wire_bytes = static_cast<std::size_t>(row.at("WireBytes").as_int64());
    EXPECT_EQ(validate_lifecycle_recovery(packet, maximum), row.at("Valid").as_bool());
    EXPECT_EQ(validate_lifecycle_recovery(packet, maximum, wire_bytes), row.at("Serialized").as_bool());
    EXPECT_FALSE(validate_lifecycle_recovery(packet, maximum, wire_bytes + 1));
    if constexpr (requires { lifecycle_recovery_request_digest(packet, maximum); }) {
        auto digest = lifecycle_recovery_request_digest(packet, maximum);
        EXPECT_EQ(digest.has_value(), row.at("Computes").as_bool());
        EXPECT_EQ(digest.value_or(""), text(row, "Digest"));
    } else {
        EXPECT_FALSE(row.at("Computes").as_bool());
    }
}

TEST(GamesharedReference, LifecycleEveryKind) {
    using namespace netpacket::packets;
    for (const auto& item : vectors().at("LifecycleKinds").as_array()) {
        const auto& row = item.as_object();
        SCOPED_TRACE(text(row, "Label") + " " + std::to_string(i32(row.at("Kind"))));
        switch (static_cast<LifecycleRecoveryKind>(i32(row.at("Kind")))) {
            case LifecycleRecoveryKind::bootstrap_hello: check_lifecycle_packet<ZoneLifecycleRecoveryBootstrapHello2Packet>(row); break;
            case LifecycleRecoveryKind::owner_binding_reply: check_lifecycle_packet<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(row); break;
            case LifecycleRecoveryKind::recovery_offer: check_lifecycle_packet<ZoneLifecycleRecoveryOffer2Packet>(row); break;
            case LifecycleRecoveryKind::claim_recovery_offer: check_lifecycle_packet<ZoneLifecycleClaimRecoveryOffer2Packet>(row); break;
            case LifecycleRecoveryKind::create_claim_ack: check_lifecycle_packet<ZoneLifecycleRecoveryCreateClaimAck2Packet>(row); break;
            case LifecycleRecoveryKind::takeover_claim_ack: check_lifecycle_packet<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(row); break;
            case LifecycleRecoveryKind::checkpoint_request: check_lifecycle_packet<ZoneLifecycleRecoveryCheckpointRequest2Packet>(row); break;
            case LifecycleRecoveryKind::checkpoint_ack: check_lifecycle_packet<ZoneLifecycleRecoveryCheckpointAck2Packet>(row); break;
            case LifecycleRecoveryKind::located_claim_ack: check_lifecycle_packet<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(row); break;
            case LifecycleRecoveryKind::located_known_claim_ack: check_lifecycle_packet<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(row); break;
            case LifecycleRecoveryKind::recovery_close_begin: check_lifecycle_packet<ZoneLifecycleRecoveryCloseBegin2Packet>(row); break;
            case LifecycleRecoveryKind::lifecycle_result_ack: check_lifecycle_packet<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(row); break;
            case LifecycleRecoveryKind::recovered_event_offer: check_lifecycle_packet<ZoneLifecycleRecoveredEventOffer2Packet>(row); break;
            case LifecycleRecoveryKind::recovered_event_ack: check_lifecycle_packet<ZoneLifecycleRecoveredEventAck2Packet>(row); break;
            case LifecycleRecoveryKind::recovered_gather_result: check_lifecycle_packet<ZoneLifecycleRecoveredGatherResult2Packet>(row); break;
        }
    }
    for (const auto& item : vectors().at("OriginalKeys").as_array()) {
        const auto& row = item.as_object();
        auto tuple = identity().source;
        tuple.zone_name = text(row, "Zone");
        EXPECT_EQ(lifecycle_original_authority_key(tuple), text(row, "Key"));
    }
}

TEST(GamesharedReference, LifecycleRequestSurrogates) {
    using Packet = netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet;
    const auto& bootstrap = vectors().at("LifecycleKinds").as_array().front().as_object();
    for (const auto& item : vectors().at("Surrogates").as_array()) {
        const auto& row = item.as_object();
        const auto& expected = row.at("Lifecycle").as_object();
        auto packet = read_lifecycle_packet<Packet>(bootstrap);
        packet.zone_name = unhex(text(row, "Input"));
        EXPECT_EQ(validate_lifecycle_recovery(packet, 32), expected.at("Valid").as_bool());
        auto digest = lifecycle_recovery_request_digest(packet, 32);
        EXPECT_EQ(digest.has_value(), expected.at("Computes").as_bool());
        EXPECT_EQ(digest.value_or(""), text(expected, "Digest"));
    }
}