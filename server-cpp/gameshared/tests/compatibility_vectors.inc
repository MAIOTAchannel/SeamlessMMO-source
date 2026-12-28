TEST(GamesharedReference, MalformedCatalogDiagnosticsAndStartup) {
    for (const auto& value : vectors().at("CatalogErrors").as_array()) {
        const auto& row = value.as_object();
        const std::string kind = text(row, "Kind");
        const std::string input = unhex(text(row, "Hex"));
        const std::string type = text(row, "Type");
        const auto check = [&](const auto& result) {
            EXPECT_EQ(static_cast<bool>(result), row.at("Valid").as_bool());
            EXPECT_EQ(result.exception_type, type);
            EXPECT_EQ(result.message, text(row, "Message"));
            const auto gateway = result ? CatalogStartupAction::loaded :
                type.empty() ? CatalogStartupAction::disable_feature : CatalogStartupAction::reject_startup;
            EXPECT_EQ(catalog_startup_action(result.error, result.exception_type, false), gateway);
            EXPECT_EQ(catalog_startup_action(result.error, result.exception_type, true),
                result ? CatalogStartupAction::loaded : CatalogStartupAction::reject_startup);
        };
        SCOPED_TRACE(kind + " " + text(row, "Hex"));
        if (kind == "Item") check(parse_items(input));
        else if (kind == "Quest") check(parse_quests(input));
        else if (kind == "Skill") check(parse_skills(input));
        else if (kind == "ProgressItem") check(parse_items(input, true));
        else if (kind == "Reward") check(parse_rewards(input));
        else FAIL() << kind;
    }
}

TEST(GamesharedReference, IsolatedUtf16CodeUnits) {
    EXPECT_EQ(normal_progress_command_hash(NormalProgressCommand{}), text(vectors(), "NullNormal"));
    for (const auto& value : vectors().at("Surrogates").as_array()) {
        const auto& row = value.as_object();
        SCOPED_TRACE(text(row, "Input"));
        const auto input = unhex(text(row, "Input"));
        const auto replacement = unhex(text(row, "Replacement"));
        NormalProgressCommand command;
        command.operation = input;
        EXPECT_EQ(normal_progress_command_hash(command), text(row, "Normal"));
        command.operation = replacement;
        EXPECT_EQ(normal_progress_command_hash(command), text(row, "Normal"));

        ZonePlacementSwitchRequest placement;
        placement.source.zone_name = input;
        EXPECT_EQ(zone_placement_switch_hash(placement), optional_text(row.at("Placement")));

        ZoneTransferHandoff handoff;
        static_cast<ZoneTransferIdentity&>(handoff) = identity();
        handoff.cooldowns.push_back({input, 123});
        EXPECT_EQ(validate_handoff(handoff), text(row, "HandoffReason"));
        EXPECT_EQ(handoff_bytes(handoff).has_value(), row.at("Handoff").as_bool());

        auto transfer = identity();
        transfer.source.zone_name = input;
        EXPECT_EQ(valid_admission_tuple(transfer.source), row.at("Admission").as_bool());
        OrchestrationRequest orchestration;
        orchestration.identity = transfer;
        orchestration.kind = OrchestrationKind::commit;
        orchestration.final_event_sequence = 1;
        orchestration.handoff_payload_hash = std::string(64, 'a');
        orchestration.switch_input_hash = std::string(64, 'b');
        std::string key;
        for (char i = 0; i < 32; ++i) key.push_back(i);
        EXPECT_EQ(sign_orchestration(orchestration, key), optional_text(row.at("OrchestrationMac")));

        const auto& lifecycle = row.at("Lifecycle").as_object();
        EXPECT_EQ(lifecycle_original_authority_key(transfer.source), optional_text(lifecycle.at("Key")));

        ZoneProgressEvent event{ZoneProgressEventKind::enemy_killed, id, input, 1, other, 1, "zone", "", "enemy"};
        EXPECT_EQ(encode_zone_progress_event(event), optional_bytes(row.at("EventHex")));
        EXPECT_EQ(is_admin_catalog_key(input), row.at("CatalogKey").as_bool());
        EXPECT_EQ(is_admin_request_id(input), row.at("AdminRequest").as_bool());
        EXPECT_EQ(is_admin_payload_json(input), row.at("AdminPayload").as_bool());
    }
}

TEST(GamesharedReference, BoundedEventPolicyStateTransitions) {
    using Policy = BoundedEventChannelPolicy;
    using enum Policy::Rejection;
    const auto& fixture = vectors().at("Policy").as_object();
    const auto hash = fixture.at("Hash").to_number<std::uint64_t>();
    std::string header(8, '\0');
    for (unsigned i = 0; i < header.size(); ++i) header[i] = static_cast<char>(hash >> (8 * i));
    std::int64_t now = 0;
    Policy policy(*event_channel_capacity(2, 1).capacity, hash, std::chrono::seconds(5), [&] { return now; });
    std::array<std::shared_ptr<Policy::Assembly>, 3> assemblies{};
    std::array<std::shared_ptr<Policy::Window>, 3> windows{};
    const std::unordered_map<std::string, Policy::Rejection> reasons{
        {"", none}, {"window_missing", window_missing}, {"window_already_reserved", window_already_reserved},
        {"current_peer", current_peer}, {"peer_limit", peer_limit}, {"invalid_fragment", invalid_fragment},
        {"assembly_budget", assembly_budget}, {"invalid_length", invalid_length}, {"already_completed", already_completed},
        {"not_current", not_current}, {"window_budget", window_budget},
    };
    for (const auto& value : fixture.at("Rows").as_array()) {
        const auto& row = value.as_object();
        const auto op = text(row, "Operation");
        const auto peer = static_cast<Policy::Peer>(row.at("Peer").as_int64());
        const auto slot = static_cast<std::size_t>(row.at("Slot").as_int64());
        const auto part = static_cast<std::uint16_t>(row.at("Part").as_int64());
        const auto total = static_cast<std::uint16_t>(row.at("Total").as_int64());
        const auto length = i32(row.at("Length"));
        SCOPED_TRACE(op + " peer=" + std::to_string(peer) + " slot=" + std::to_string(slot));
        bool accepted = true;
        auto rejection = none;
        if (op == "prepare") rejection = policy.prepare(peer);
        else if (op == "publish") rejection = policy.publish_prepared_current(peer);
        else if (op == "receive") accepted = policy.can_receive(peer);
        else if (op == "unreliable") accepted = policy.can_receive(peer, Policy::Delivery::other);
        else if (op == "window") {
            auto result = policy.try_reserve_reorder_window(peer);
            rejection = result.rejection;
            if (result) windows.at(peer) = std::move(result.token);
        } else if (op == "begin" || op == "wrongHash") {
            auto result = policy.try_begin(peer, static_cast<std::uint16_t>(slot), total,
                op == "wrongHash" ? std::string(8, '\0') : header);
            rejection = result.rejection;
            if (result) assemblies.at(slot) = std::move(result.token);
        } else if (op == "retain") rejection = policy.try_retain(assemblies.at(slot).get(), part, length);
        else if (op == "complete") rejection = policy.try_allocate_completed(assemblies.at(slot).get(), length);
        else if (op == "expired") {
            now = row.at("ElapsedNs").as_int64();
            accepted = policy.is_expired(assemblies.at(slot).get());
        } else if (op == "expireRelease") policy.release(assemblies.at(slot).get(), Policy::ReleaseReason::expired);
        else if (op == "release") policy.release(assemblies.at(slot).get(), Policy::ReleaseReason::peer_invalidated);
        else if (op == "invalidate") policy.invalidate(peer);
        else if (op == "purge") policy.release_reorder_window(windows.at(peer).get(), Policy::ReleaseReason::peer_invalidated);
        else FAIL() << op;
        EXPECT_EQ(accepted && rejection == none, row.at("Accepted").as_bool());
        EXPECT_EQ(rejection, reasons.at(text(row, "Reason")));

        const auto stats = policy.statistics();
        EXPECT_EQ(stats.current_assemblies, i32(row.at("CurrentAssemblies")));
        EXPECT_EQ(stats.current_assembly_bytes, row.at("CurrentAssemblyBytes").as_int64());
        EXPECT_EQ(stats.current_reorder_bytes, row.at("CurrentReorderBytes").as_int64());
        EXPECT_EQ(stats.peak_assemblies, i32(row.at("PeakAssemblies")));
        EXPECT_EQ(stats.peak_assembly_bytes, row.at("PeakAssemblyBytes").as_int64());
        EXPECT_EQ(stats.peak_reorder_bytes, row.at("PeakReorderBytes").as_int64());
        EXPECT_EQ(stats.rejects, row.at("RejectCount").to_number<std::uint64_t>());
        EXPECT_EQ(stats.expiries, row.at("ExpiryCount").to_number<std::uint64_t>());
        EXPECT_EQ(stats.current_peers, row.at("CurrentPeerCount").to_number<std::size_t>());
        EXPECT_EQ(stats.prepared_peers, row.at("PreparedPeerCount").to_number<std::size_t>());
    }
}


TEST(GamesharedReference, BoundedEventPolicyMatchesNetManagerActivation) {
    using Policy = BoundedEventChannelPolicy;
    const auto& row = vectors().at("PolicyActivation").as_object();
    auto capacity = event_channel_capacity(2, 1);
    ASSERT_TRUE(capacity.capacity);
    Policy policy(*capacity.capacity, row.at("Hash").to_number<std::uint64_t>());
    EXPECT_EQ(policy.prepare(0) == Policy::Rejection::none, row.at("Prepared").as_bool());
    auto window = policy.try_reserve_reorder_window(0);
    EXPECT_EQ(static_cast<bool>(window), row.at("Activated").as_bool());
    EXPECT_EQ(policy.statistics().current_reorder_bytes, row.at("Reserved").as_int64());
    EXPECT_EQ(policy.publish_prepared_current(0) == Policy::Rejection::none, row.at("Published").as_bool());
    policy.invalidate(0);
    policy.release_reorder_window(window.token.get(), Policy::ReleaseReason::peer_invalidated);
    EXPECT_EQ(policy.statistics().current_reorder_bytes, row.at("After").as_int64());
    EXPECT_EQ(policy.statistics().current_peers, row.at("Current").to_number<std::size_t>());
}

TEST(GamesharedReference, CatalogFileEncodingAndWireDefaults) {
    const auto suffix = std::to_string(std::chrono::steady_clock::now().time_since_epoch().count());
    const auto path = std::filesystem::current_path() / ("catalog-encoding-vector-" + suffix + ".json");
    struct TemporaryFile {
        std::filesystem::path path;
        ~TemporaryFile() { std::error_code error; std::filesystem::remove(path, error); }
    } temporary{path};
    for (const auto& value : vectors().at("CatalogFiles").as_array()) {
        const auto& row = value.as_object();
        SCOPED_TRACE(text(row, "Label"));
        {
            std::ofstream fixture(path, std::ios::binary);
            ASSERT_TRUE(fixture);
            fixture << unhex(text(row, "Bytes"));
            ASSERT_TRUE(fixture);
        }
        const auto result = load_items(path);
        EXPECT_EQ(static_cast<bool>(result), row.at("Valid").as_bool());
        EXPECT_EQ(result.message, text(row, "Message"));
        if (result) {
            ASSERT_EQ(result.value.items.size(), 1U);
            EXPECT_EQ(result.value.items.front().id, text(row, "Item"));
            EXPECT_EQ(result.value.fingerprint(), optional_text(row.at("Fingerprint")));
        }
    }

    for (const auto& value : vectors().at("RewardFiles").as_array()) {
        const auto& row = value.as_object();
        SCOPED_TRACE(text(row, "Label"));
        {
            std::ofstream fixture(path, std::ios::binary);
            ASSERT_TRUE(fixture);
            fixture << unhex(text(row, "Bytes"));
            ASSERT_TRUE(fixture);
        }
        const auto result = load_rewards(path);
        EXPECT_EQ(static_cast<bool>(result), row.at("Valid").as_bool());
        EXPECT_EQ(result.exception_type, text(row, "Type"));
        EXPECT_EQ(result.message, text(row, "Message"));
        if (result) {
            ASSERT_EQ(result.value.definitions.size(), 1U);
            EXPECT_EQ(result.value.definitions.front().enemy_id, text(row, "EnemyId"));
        }
    }

    for (const auto& value : vectors().at("Fingerprints").as_array()) {
        const auto& row = value.as_object();
        const auto items = parse_items(text(row, "Items"));
        const auto quests = parse_quests(text(row, "Quests"));
        const auto skills = parse_skills(text(row, "Skills"));
        ASSERT_TRUE(items);
        ASSERT_TRUE(quests);
        ASSERT_TRUE(skills);
        EXPECT_EQ(items.value.fingerprint(), text(row, "Item"));
        EXPECT_EQ(progress_catalog_bundle_fingerprint(items.value, quests.value, skills.value), text(row, "Bundle"));
    }

    const auto& wire_row = vectors().at("WireSurrogates").as_object();
    auto saved = unhex(text(wire_row, "Saved"));
    EXPECT_EQ(decode_zone_progress_event(saved).has_value(), wire_row.at("Gateway").as_bool());
    ASSERT_EQ(text(wire_row, "Zone"), "InvalidDataException");
    EXPECT_EQ(decode_zone_progress_event_for_zone(saved).error, ZoneProgressEventError::invalid_data);

    const auto raw_packet = unhex(text(wire_row, "Packet"));
    netpacket::NetDataReader reader(std::span(reinterpret_cast<const std::uint8_t*>(raw_packet.data()), raw_packet.size()));
    std::string field;
    ASSERT_EQ(text(wire_row, "PacketError"), "DecoderFallbackException");
    EXPECT_FALSE(reader.get(field));
}

