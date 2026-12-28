TEST(GamesharedReference, TransferSkillHandoffImportLedger) {
    const auto& fixture = vectors().at("TransferLedger").as_object();
    std::vector<ZoneTransferHandoff> payloads;
    for (const auto& encoded : fixture.at("Payloads").as_array()) {
        auto payload = decode_handoff_base64(text(encoded));
        ASSERT_TRUE(payload);
        payloads.push_back(std::move(*payload));
    }
    const std::array catalog_entries{TransferSkillCatalogEntry{"skill", 500}};
    const auto catalog = TransferSkillCatalogSnapshot::create(catalog_entries);
    ASSERT_TRUE(catalog);
    try {
        ZoneTransferSkillHandoffImportLedger invalid(0, *catalog);
        FAIL() << "accepted max entries of zero";
    } catch (const std::invalid_argument& error) {
        EXPECT_EQ(error.what(), text(fixture, "ConstructorError"));
    }
    for (const auto& sequence : fixture.at("Sequences").as_array()) {
        const auto& steps = sequence.as_object();
        ZoneTransferSkillHandoffImportLedger ledger(i32(steps.at("Capacity")), *catalog);
        for (const auto& step : steps.at("Rows").as_array()) {
            const auto& row = step.as_object();
            const auto operation = text(row, "Operation");
            const auto index = static_cast<std::size_t>(row.at("Index").as_int64());
            const auto variant = text(row, "Variant");
            const auto now = row.at("Now").as_int64();
            SCOPED_TRACE(operation + " / " + variant + " / " + std::to_string(index) + " / " + std::to_string(now));

            auto payload = payloads.at(index);
            auto hash = handoff_hash(payload).value();
            if (variant == "hash") {
                for (char& ch : hash)
                    if (ch >= 'a' && ch <= 'f') ch = static_cast<char>(ch - 'a' + 'A');
            }
            const auto& destination = variant == "destination" ? payloads[index == 2 ? 0 : 2].destination : payload.destination;
            const auto& handoff = variant == "handoff" ? payloads[3].handoff_id : payload.handoff_id;
            const auto gateway = variant == "gateway" ? "Gateway" : "gateway";
            const bool expected = row.at("Ok").as_bool();
            if (operation == "import") {
                const auto ack = ledger.try_import(payload, hash, gateway, destination, now);
                EXPECT_EQ(ack.has_value(), expected);
                EXPECT_EQ(ack.value_or(""), text(row, "Ack"));
                payload.cooldowns.clear();
            } else if (operation == "activate") {
                const auto result = ledger.try_get_for_activation(handoff, hash, destination, now);
                ASSERT_EQ(result.has_value(), expected);
                if (result) {
                    EXPECT_EQ(result->imported_monotonic_milliseconds, row.at("Imported").as_int64());
                    const auto& cooldowns = row.at("Cooldowns").as_array();
                    ASSERT_EQ(result->cooldowns.size(), cooldowns.size());
                    for (std::size_t i = 0; i < cooldowns.size(); ++i) {
                        const auto& cooldown = cooldowns[i].as_object();
                        EXPECT_EQ(result->cooldowns[i].skill_id, text(cooldown, "SkillId"));
                        EXPECT_EQ(result->cooldowns[i].remaining_milliseconds, cooldown.at("RemainingMilliseconds").as_int64());
                    }
                }
            } else if (operation == "abort") {
                EXPECT_EQ(ledger.try_abort(handoff, hash, destination), expected);
            } else if (operation == "retire") {
                EXPECT_EQ(ledger.try_release_retired_destination(destination), expected);
            } else {
                FAIL() << operation;
            }
            EXPECT_EQ(ledger.count(), row.at("Count").as_int64());
        }
    }
}

TEST(GamesharedReference, LifecycleAuthorityCodec) {
    using Codec = ZoneLifecycleAuthorityCodec;
    using Error = ZoneLifecycleAuthorityError;
    const auto& fixture = vectors().at("Authority").as_object();
    EXPECT_EQ(Codec::maximum_encoded_authority_record_bytes, fixture.at("Maximum").as_int64());
    for (const auto& value : fixture.at("Valid").as_array()) {
        const auto& row = value.as_object();
        SCOPED_TRACE(text(row, "Name"));
        auto bytes = unhex(text(row, "Hex"));
        Error error = Error::version;
        const auto record = Codec::decode(bytes, &error);
        ASSERT_TRUE(record);
        EXPECT_EQ(error, Error::none);
        EXPECT_EQ(Codec::validate_record(*record), Error::none);
        EXPECT_EQ(Codec::encode(*record, &error), bytes);
        EXPECT_EQ(error, Error::none);
        EXPECT_EQ(record->generation, row.at("Generation").as_int64());
        EXPECT_EQ(static_cast<std::int64_t>(record->phase), row.at("Phase").as_int64());
        EXPECT_EQ(record->original_c2.zone_id, text(row, "ZoneId"));
        EXPECT_EQ(record->original_c2.user_id, text(row, "UserId"));
        EXPECT_EQ(record->original_c2.session_id, text(row, "SessionId"));
        EXPECT_EQ(record->original_c2.zone_name, text(row, "ZoneName"));
        EXPECT_EQ(record->outbox.last_issued_sequence, row.at("LastIssuedSequence").as_int64());
        EXPECT_EQ(record->outbox.last_acknowledged_sequence, row.at("LastAcknowledgedSequence").as_int64());
        EXPECT_EQ(record->outbox.final_sequence, row.at("FinalSequence").as_int64());
        EXPECT_EQ(record->receipt.has_value(), !row.at("Receipt").is_null());
        if (record->receipt) {
            static constexpr std::string_view reasons[]{"Close", "Switch", "CancelPrepared"};
            EXPECT_EQ(reasons[static_cast<int>(record->receipt->reason) - 1], text(row, "Receipt"));
        }
        EXPECT_EQ(record->latest_permit.has_value(), !row.at("Permit").is_null());
        if (record->latest_permit) {
            EXPECT_EQ(record->latest_permit->frozen_request_byte_count, i32(row.at("Permit")));
        }
        EXPECT_EQ(record->handoff.has_value(), !row.at("Handoff").is_null());
        if (record->handoff) {
            EXPECT_EQ(record->handoff->payload_hash(), optional_text(row.at("Handoff")));
        }
        const auto identity = lifecycle_placement_identity(record->original_c2);
        EXPECT_EQ(Codec::encode_identity(identity), unhex(text(row, "Identity")));
        EXPECT_EQ(Codec::encode_storage_identity(identity), unhex(text(row, "StorageIdentity")));

        auto mismatched = *record;
        ++mismatched.original_lease.identity.session_epoch;
        EXPECT_EQ(Codec::validate_record(mismatched), Error::argument);
        EXPECT_FALSE(Codec::encode(mismatched));
    }
}

TEST(GamesharedReference, LifecycleAuthorityRejectsMalformedAndTruncated) {
    using Codec = ZoneLifecycleAuthorityCodec;
    using Error = ZoneLifecycleAuthorityError;
    const auto& fixture = vectors().at("Authority").as_object();
    const std::map<std::string, Error> errors{{"InvalidDataException", Error::invalid_data},
        {"ArgumentException", Error::argument}, {"ArgumentOutOfRangeException", Error::argument_out_of_range},
        {"DecoderFallbackException", Error::decoder_fallback}, {"Size", Error::size},
        {"TrailingBytes", Error::trailing_bytes}, {"Version", Error::version}};
    for (const auto& value : fixture.at("Invalid").as_array()) {
        const auto& row = value.as_object();
        SCOPED_TRACE(text(row, "Name"));
        Error error{};
        EXPECT_FALSE(Codec::decode(unhex(text(row, "Hex")), &error));
        EXPECT_EQ(error, errors.at(text(row, "Kind")));
    }
    for (const auto& value : fixture.at("Truncations").as_array()) {
        const auto& row = value.as_object();
        const auto name = text(row, "Name");
        const auto& valid = fixture.at("Valid").as_array();
        const auto original = std::ranges::find_if(valid, [&](const auto& record) {
            return text(record.as_object(), "Name") == name;
        });
        ASSERT_NE(original, valid.end());
        auto bytes = unhex(text(original->as_object(), "Hex"));
        const auto& kinds = row.at("Kinds").as_array();
        ASSERT_EQ(kinds.size(), bytes.size());
        for (std::size_t length = 0; length < bytes.size(); ++length) {
            SCOPED_TRACE(name + "/" + std::to_string(length));
            Error error{};
            EXPECT_FALSE(Codec::decode(std::string_view(bytes).substr(0, length), &error));
            EXPECT_EQ(error, errors.at(text(kinds[length])));
        }
    }
}

TEST(GamesharedReference, LifecycleAuthorityLegalDescendants) {
    using Validator = ZoneLifecycleAuthorityValidator;
    const auto& fixture = vectors().at("Authority").as_object();
    std::map<std::string, ZoneLifecycleAuthorityRecord> records;
    for (const auto& value : fixture.at("Valid").as_array()) {
        const auto& row = value.as_object();
        auto record = ZoneLifecycleAuthorityCodec::decode(unhex(text(row, "Hex")));
        ASSERT_TRUE(record);
        records.emplace(text(row, "Name"), std::move(*record));
    }
    for (const auto& value : fixture.at("Transitions").as_array()) {
        const auto& row = value.as_object();
        const auto from = text(row, "From"), to = text(row, "To");
        auto previous = records.at(from);
        auto next = records.at(to);
        previous.generation = row.at("FromGeneration").as_int64();
        next.generation = row.at("ToGeneration").as_int64();
        SCOPED_TRACE(from + "/" + std::to_string(previous.generation) + " -> " + to + "/" + std::to_string(next.generation));
        EXPECT_EQ(Validator::validate_record(previous), ZoneLifecycleAuthorityError::none);
        EXPECT_EQ(Validator::validate_record(next), ZoneLifecycleAuthorityError::none);
        EXPECT_EQ(Validator::is_legal_descendant(previous, next), row.at("Ok").as_bool());
    }
    const auto exact = [](const ZoneLifecycleAuthorityRecord& record, const json::value& encoded, const json::value& hash) {
        const auto bytes = optional_bytes(encoded);
        const auto expected_hash = optional_bytes(hash);
        return bytes && expected_hash && ZoneLifecycleAuthorityCodec::encode(record) == bytes &&
            common::sha256(*bytes) == expected_hash;
    };
    for (const auto& value : fixture.at("Proofs").as_array()) {
        const auto& row = value.as_object();
        SCOPED_TRACE(text(row, "Name"));
        auto current = records.at(text(row, "To"));
        current.generation = row.at("ToGeneration").as_int64();
        bool valid = exact(current, row.at("Current"), row.at("CurrentHash"));
        if (const auto from = optional_text(row.at("From"))) {
            auto previous = records.at(*from);
            previous.generation = row.at("FromGeneration").as_int64();
            valid = valid && Validator::is_legal_descendant(previous, current) &&
                exact(previous, row.at("Previous"), row.at("PreviousHash"));
        } else {
            valid = valid && row.at("Previous").is_null() && row.at("PreviousHash").is_null();
        }
        EXPECT_EQ(valid, row.at("Ok").as_bool());
    }
}

TEST(GamesharedReference, LifecycleWireNamesAndCorrelation) {
    std::ifstream in(std::filesystem::path(GAMESHARED_REFERENCE_JSON).parent_path() / "lifecycle_wire_names.json");
    ASSERT_TRUE(in.good());
    const auto fixture = json::parse(std::string(std::istreambuf_iterator<char>(in), {})).as_object();
    auto check = [&]<class Enum>(Enum, const char* key) {
        for (auto& item : fixture.at(key).as_array()) {
            auto& row = item.as_object();
            EXPECT_EQ(lifecycle_wire_name(static_cast<Enum>(i32(row.at("Value")))), text(row, "Name"));
        }
        EXPECT_TRUE(lifecycle_wire_name(static_cast<Enum>(0)).empty());
        EXPECT_TRUE(lifecycle_wire_name(static_cast<Enum>(255)).empty());
    };
    check(ZoneLifecycleAuthorityPhase{}, "AuthorityPhase");
    check(ZoneLifecyclePermitPhase{}, "PermitPhase");
    check(ZoneLifecycleAuthorityRole{}, "AuthorityRole");
    check(ZoneLifecycleOperationIntent{}, "OperationIntent");
    check(ZoneLifecycleRecoveryAction{}, "RecoveryAction");
    for (auto& item : fixture.at("Correlations").as_array()) {
        auto& row = item.as_object();
        ZoneLifecycleAuthorityRecord record{};
        record.correlations.transfer_id = text(row, "TransferId");
        record.correlations.retirement_id = text(row, "RetirementId");
        EXPECT_EQ(lifecycle_correlation_id(record), text(row, "Expected"));
    }
}
