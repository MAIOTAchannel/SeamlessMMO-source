#include <seamless/gameshared/bounded_event_channel_policy.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/gameshared/canonical.hpp>
#include <seamless/gameshared/catalogs.hpp>
#include <seamless/gameshared/contracts.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include <seamless/gameshared/lifecycle_authority.hpp>
#include <seamless/gameshared/starter_town.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <seamless/gameshared/zone_progress_event.hpp>
#include <seamless/gameshared/zone_transfer.hpp>
#include <seamless/progress/normal_command.hpp>
#include <boost/json.hpp>
#include <seamless/common/crypto.hpp>
#include <gtest/gtest.h>
#include <bit>
#include <algorithm>
#include <fstream>
#include <filesystem>
#include <limits>

namespace seamless::gameshared {
namespace {
namespace json = boost::json;
using namespace std::string_view_literals;
constexpr auto id = "11111111-2222-3333-4444-555555555555";
constexpr auto other = "abcdef01-0102-0304-0506-1234567890ab";

const json::object& vectors() {
    static const auto contents = [] {
        std::ifstream file(GAMESHARED_REFERENCE_JSON, std::ios::binary);
        return json::parse(std::string(std::istreambuf_iterator<char>(file), {})).as_object();
    }();
    return contents;
}

std::string text(const json::value& field) { return std::string(field.as_string()); }
std::string text(const json::object& row, std::string_view key) { return text(row.at(key)); }
std::optional<std::string> optional_text(const json::value& field) {
    return field.is_null() ? std::nullopt : std::optional{text(field)};
}
std::int32_t i32(const json::value& value) { return static_cast<std::int32_t>(value.as_int64()); }

std::string unhex(std::string_view hex) {
    constexpr std::string_view alphabet = "0123456789ABCDEF";
    std::string result;
    for (std::size_t i = 0; i + 1 < hex.size(); i += 2)
        result.push_back(static_cast<char>(alphabet.find(hex[i]) * 16 + alphabet.find(hex[i + 1])));
    return result;
}
std::optional<std::string> optional_bytes(const json::value& value) {
    if (value.is_null()) return std::nullopt;
    return unhex(text(value));
}

ZoneTransferIdentity identity() {
    return {id, other, {2, "session", "user", id, 1, 2, id, "gateway", 3, id, id, "zone", 1, id, "Initial", ""},
        {2, "session", "user", id, 1, 2, id, "gateway", 3, other, id, "zone", 2, other, "Transfer", other}};
}

TEST(GamesharedReference, NormalCommandAndProgressImplementation) {
    const auto& rows = vectors().at("Normal").as_array();
    ASSERT_EQ(rows.size(), 7U);
    for (std::size_t index = 0; index < rows.size(); ++index) {
        const auto i = static_cast<std::int32_t>(index);
        const auto& row = rows[index].as_object();
        const auto field = text(row, "Text");
        NormalProgressCommand command{field, i == 3 ? INT64_MIN : i, i == 4 ? INT64_MAX : i, -i,
            INT32_MIN, INT64_MAX, field, field, -i, field, field, i, -i, field};
        const auto expected = text(row, "Hash");
        EXPECT_EQ(normal_progress_command_bytes(command), optional_bytes(row.at("Hex"))) << index;
        EXPECT_EQ(normal_progress_command_hash(command), expected) << index;
        EXPECT_EQ(progress::normal_command_hash({command.operation, command.command_epoch, command.sequence,
            command.expected_progress_revision, command.slot_index, command.count, command.item_id,
            command.recipe_id, command.equipment_slot, command.quest_id, command.skill_id, command.loadout_slot,
            command.character_class, command.gather_node_id}), expected) << index;
    }
}

TEST(GamesharedReference, Placement) {
    const auto& rows = vectors().at("Placement").as_array();
    ASSERT_EQ(rows.size(), 7U);
    for (std::size_t index = 0; index < rows.size(); ++index) {
        const auto i = static_cast<std::int32_t>(index);
        const auto& row = rows[index].as_object();
        auto value = text(row, "Text");
        ZonePlacementSwitchRequest request;
        request.source.protocol_version = i;
        request.source.user_id = value;
        request.source.session_epoch = INT64_MIN;
        request.destination.zone_name = value;
        request.destination.routing_owner_fencing_token = INT64_MAX;
        request.source_final_sequence = -i;
        request.transfer_id = request.handoff_id = request.handoff_payload_hash = value;
        EXPECT_EQ(zone_placement_switch_bytes(request), optional_bytes(row.at("Hex"))) << index;
        EXPECT_EQ(zone_placement_switch_hash(request), text(row, "Hash")) << index;
    }
}

TEST(GamesharedReference, ZoneFrames) {
    for (const auto& value : vectors().at("Frames").as_array()) {
        const auto& row = value.as_object();
        auto origin = row.at("Origin").to_number<double>();
        auto target = row.at("Target").to_number<double>();
        auto input = std::bit_cast<float>(i32(row.at("InputBits")));
        auto frame = ZoneCoordinateFrame::create(i32(row.at("Version")), {origin, origin, origin});
        EXPECT_EQ(frame.has_value(), row.at("Created").as_bool());
        if (!frame) continue;
        auto transformed = frame->translate_to({{target, target, target}}, {input, input, input});
        ASSERT_EQ(transformed.has_value(), row.at("Translated").as_bool());
        if (transformed) {
            for (float output : *transformed) EXPECT_EQ(std::bit_cast<std::int32_t>(output), i32(row.at("ResultBits")));
        }
    }
}

TEST(GamesharedReference, EventChannelCapacity) {
    for (const auto& value : vectors().at("Capacity").as_array()) {
        const auto& row = value.as_object();
        const auto result = event_channel_capacity(i32(row.at("Placements")), i32(row.at("Peers")));
        EXPECT_EQ(result.invalid_parameter, text(row, "Error"));
        ASSERT_EQ(result.capacity.has_value(), result.invalid_parameter.empty());
        if (!result.capacity) continue;
        EXPECT_EQ(result.capacity->maximum_assemblies, row.at("Assemblies").as_int64());
        EXPECT_EQ(result.capacity->maximum_assembly_bytes, row.at("AssemblyBytes").as_int64());
        EXPECT_EQ(result.capacity->maximum_reorder_bytes, row.at("ReorderBytes").as_int64());
    }
}

TEST(GamesharedReference, SkillHandoff) {
    for (const auto& value : vectors().at("Handoff").as_array()) {
        const auto& row = value.as_object();
        ZoneTransferHandoff payload{identity(), {{text(row, "Text"), 123}}};
        EXPECT_EQ(validate_handoff(payload), text(row, "Reason"));
        const auto encoded = encode_handoff_base64(payload);
        EXPECT_EQ(encoded, optional_text(row.at("Encoded")));
        EXPECT_EQ(handoff_hash(payload), optional_text(row.at("Hash")));
        if (encoded) {
            const auto decoded = decode_handoff_base64(*encoded);
            EXPECT_EQ(decoded.has_value(), row.at("Decodes").as_bool());
            if (decoded) { EXPECT_EQ(encode_handoff_base64(*decoded), encoded); }
        }
    }
}

TEST(GamesharedReference, Orchestration) {
    std::string key;
    for (int i = 0; i < 32; ++i) key.push_back(static_cast<char>(i));
    for (const auto& value : vectors().at("Orchestration").as_array()) {
        const auto& row = value.as_object();
        OrchestrationRequest request;
        request.kind = OrchestrationKind::commit;
        request.identity = identity();
        request.handoff_payload_hash = std::string(64, 'a');
        request.switch_input_hash = request.handoff_payload_hash;
        request.final_event_sequence = row.at("Sequence").as_int64();
        auto bytes = orchestration_bytes(request);
        auto mac = sign_orchestration(request, key);
        EXPECT_EQ(bytes, optional_bytes(row.at("Hex")));
        EXPECT_EQ(mac, optional_text(row.at("Mac")));
        EXPECT_EQ(verify_orchestration(request, mac.value_or(""), key), row.at("Verify").as_bool());
    }
}


TEST(GamesharedReference, HandoffRejectionsAndCatalog) {
    for (const auto& value : vectors().at("HandoffDecode").as_array()) {
        const auto& row = value.as_object();
        auto encoded = optional_text(row.at("Encoded")).value_or(
            std::string(static_cast<std::size_t>(row.at("Length").as_int64()), 'A'));
        EXPECT_EQ(decode_handoff_base64(encoded).has_value(), row.at("Valid").as_bool());
    }
    const std::array entries{TransferSkillCatalogEntry{"a", 500}, TransferSkillCatalogEntry{"🌿", 3'600'000},
        TransferSkillCatalogEntry{"\uE000", 42}};
    const auto catalog = TransferSkillCatalogSnapshot::create(entries);
    ASSERT_TRUE(catalog);
    for (const auto& value : vectors().at("HandoffCatalog").as_array()) {
        const auto& row = value.as_object();
        ZoneTransferHandoff payload{identity(), {}};
        for (const auto& cooldown : row.at("Cooldowns").as_array()) {
            const auto& fields = cooldown.as_object();
            payload.cooldowns.push_back({text(fields, "SkillId"), fields.at("RemainingMilliseconds").as_int64()});
        }
        EXPECT_EQ(validate_handoff(payload), text(row, "Reason"));
        EXPECT_EQ(validate_handoff(payload, &*catalog), text(row, "CatalogReason"));
    }
}

TEST(GamesharedReference, OrchestrationEveryKind) {
    constexpr std::array kinds{"DrainBegin"sv, "DrainReady"sv, "DrainAbort"sv, "DrainAbortAck"sv, "Commit"sv,
        "Activated"sv, "RetirementApplied"sv, "RetirementAppliedReceipt"sv};
    std::string key;
    for (int i = 0; i < 32; ++i) key.push_back(static_cast<char>(i));
    for (const auto& value : vectors().at("OrchestrationKinds").as_array()) {
        const auto& row = value.as_object();
        const auto name = text(row, "Kind");
        auto kind = std::ranges::find(kinds, name);
        ASSERT_NE(kind, kinds.end());
        SCOPED_TRACE(name);
        OrchestrationRequest request;
        request.kind = static_cast<OrchestrationKind>(kind - kinds.begin());
        request.identity = identity();
        request.handoff_payload_hash = text(row, "Hash");
        if (!row.at("Final").is_null()) request.final_event_sequence = row.at("Final").as_int64();
        request.switch_input_hash = optional_text(row.at("SwitchHash"));
        request.receipt_id = optional_text(row.at("Receipt"));
        request.outcome = optional_text(row.at("Outcome"));
        request.retirement_id = optional_text(row.at("Retirement"));
        request.source_retire_receipt_id = optional_text(row.at("Retired"));
        request.applied_id = optional_text(row.at("Applied"));
        request.handoff_payload_base64 = optional_text(row.at("Payload"));
        request.handoff_mac = optional_text(row.at("PayloadMac"));
        EXPECT_EQ(orchestration_bytes(request), optional_bytes(row.at("Hex")));
        EXPECT_EQ(sign_orchestration(request, key), text(row, "Mac"));
        EXPECT_EQ(verify_orchestration(request, text(row, "Mac"), key), row.at("Valid").as_bool());
        EXPECT_EQ(verify_orchestration(request, std::string(64, '0'), key), row.at("Tampered").as_bool());
    }
}

TEST(GamesharedReference, Lifecycle) {
    const auto& limits = vectors().at("LifecycleHttpLimits").as_object();
    EXPECT_EQ(lifecycle_http_max_request_bytes, i32(limits.at("MaxRequestBytes")));
    EXPECT_EQ(lifecycle_http_max_response_bytes, i32(limits.at("MaxResponseBytes")));
    for (const auto& value : vectors().at("Life").as_array()) {
        const auto& row = value.as_object();
        EXPECT_EQ(maximum_lifecycle_serialized_bytes(static_cast<LifecycleRecoveryKind>(i32(row.at("Kind"))),
            i32(row.at("Maximum"))), i32(row.at("Bytes")));
    }
    for (const auto& value : vectors().at("Bootstrap").as_array()) {
        const auto& row = value.as_object();
        netpacket::packets::ZoneLifecycleRecoveryBootstrapHello2Packet packet;
        const std::string hash(64, 'a');
        const std::string compact = "11111111222233334444555555555555";
        packet.protocol_version = 2;
        packet.bootstrap_attempt_id = id;
        packet.proof_revision = 1;
        packet.original_authority_key = std::string(lifecycle_original_key_prefix) + hash;
        packet.original_authority_sha256 = hash;
        packet.zone_id = compact;
        packet.zone_name = text(row, "ZoneName");
        packet.zone_generation = 1;
        packet.recovery_lease_holder_id = packet.recovery_lease_request_id = packet.recovery_lease_zone_id = compact;
        packet.recovery_lease_runtime_generation = 1;
        packet.recovery_lease_user_id = "user";
        packet.recovery_lease_session_epoch = 2;
        packet.recovery_lease_placement_id = other;
        packet.recovery_lease_mode = "Recovery";
        packet.recovery_lease_fencing_token = 3;
        packet.recovery_lease_expires_unix_milliseconds = INT64_MAX;
        packet.current_authority_generation = 1;
        packet.current_authority_sha256 = hash;
        packet.current_authority_base64 = text(row, "Encoded");
        packet.outbox_zone_id = compact;
        packet.outbox_runtime_generation = 1;
        packet.outbox_user_id = "user";
        packet.outbox_session_epoch = 2;
        packet.outbox_placement_id = other;
        packet.outbox_seal_state = 1;
        packet.outbox_final_sequence = -1;
        EXPECT_EQ(validate_lifecycle_recovery(packet, 2), row.at("Valid").as_bool());
        auto digest = lifecycle_recovery_request_digest(packet, 2);
        EXPECT_EQ(digest.has_value(), row.at("Computes").as_bool());
        EXPECT_EQ(digest.value_or(""), text(row, "Digest"));
    }
}

#include "compatibility_vectors.inc"
#include "authority_ledger_vectors.inc"
#include "gateway_control_vectors.inc"
#include "lifecycle_vectors.inc"

TEST(GamesharedReference, ZoneProgressEvents) {
    const auto& events = vectors().at("Events").as_object();
    for (const auto& value : events.at("Encode").as_array()) {
        const auto& row = value.as_object();
        const auto kind = static_cast<ZoneProgressEventKind>(i32(row.at("Kind")));
        const bool visit = kind == ZoneProgressEventKind::zone_visited;
        ZoneProgressEvent event{kind, id, text(row, "User"), 1, other, INT64_MAX, "zone",
            visit ? id : "", visit ? "" : "enemy"};
        const auto encoded = encode_zone_progress_event(event);
        EXPECT_EQ(encoded, optional_bytes(row.at("Hex")));
        if (encoded) { EXPECT_EQ(decode_zone_progress_event(*encoded), event); }
    }
    for (const auto& value : events.at("Decode").as_array()) {
        const auto& row = value.as_object();
        auto bytes = optional_bytes(row.at("Hex")).value_or(
            std::string(static_cast<std::size_t>(row.at("Length").as_int64()), '\0'));
        EXPECT_EQ(decode_zone_progress_event(bytes).has_value(), row.at("Valid").as_bool());
        const auto error = text(row, "Error");
        auto expected = ZoneProgressEventError::none;
        if (error == "InvalidDataException") expected = ZoneProgressEventError::invalid_data;
        else if (error == "EndOfStreamException") expected = ZoneProgressEventError::end_of_stream;
        else if (error == "ArgumentException") expected = ZoneProgressEventError::invalid_argument;
        else EXPECT_TRUE(error.empty());
        EXPECT_EQ(decode_zone_progress_event_for_zone(bytes).error, expected);
    }
}

TEST(GamesharedReference, AdminContract) {
    for (const auto& value : vectors().at("Admin").as_array()) {
        const auto& row = value.as_object();
        const auto input = text(row, "Text");
        EXPECT_EQ(is_admin_identifier(input), row.at("Identifier").as_bool());
        EXPECT_EQ(is_admin_catalog_key(input), row.at("CatalogKey").as_bool());
        EXPECT_EQ(is_admin_request_id(input), row.at("Request").as_bool());
        EXPECT_EQ(is_admin_payload_json(input), row.at("Payload").as_bool());
    }
}


TEST(GamesharedReference, EventChannelFragments) {
    const auto& cases = vectors().at("ChannelFragments").as_object();
    const auto hash = cases.at("Hash").to_number<std::uint64_t>();
    EXPECT_EQ(hash, netpacket::packets::ZoneProgressEventRequest2Packet::type_hash);
    for (const auto& value : cases.at("Begin").as_array()) {
        const auto& row = value.as_object();
        EXPECT_EQ(valid_event_fragment_begin(static_cast<std::uint16_t>(i32(row.at("Total"))),
            unhex(text(row, "Hex")), hash), row.at("Valid").as_bool());
    }
    for (const auto& value : cases.at("Retain").as_array()) {
        const auto& row = value.as_object();
        EXPECT_EQ(valid_event_fragment_retain(static_cast<std::uint16_t>(i32(row.at("Part"))),
            i32(row.at("Retained")), i32(row.at("Length"))), row.at("Valid").as_bool());
    }
    for (const auto& value : cases.at("Completion").as_array()) {
        const auto& row = value.as_object();
        EXPECT_EQ(valid_event_fragment_completion(i32(row.at("Length"))), row.at("Valid").as_bool());
    }
}

TEST(GamesharedReference, ContractDefaultsAndWorldValidation) {
    const auto& defaults = vectors().at("Contracts").as_object();
    EXPECT_EQ(NormalProgressCommandEnvelope{}.protocol_version, i32(defaults.at("NormalProtocol")));
    EXPECT_EQ(ZonePlacementRequest{}.protocol_version, i32(defaults.at("PlacementProtocol")));
    EXPECT_EQ(FriendCommandRequest{}.protocol_version, i32(defaults.at("FriendCommandProtocol")));
    EXPECT_EQ(FriendReadRequest{}.protocol_version, i32(defaults.at("FriendReadProtocol")));
    EXPECT_EQ(TradeRequest{}.protocol_version, i32(defaults.at("TradeProtocol")));
    EXPECT_EQ(LifecycleRecoveryCheckpointRequest{}.protocol_version, i32(defaults.at("RecoveryProtocol")));
    const auto& factions = defaults.at("Combat").as_array();
    ASSERT_EQ(factions.size(), 3U);
    EXPECT_EQ(static_cast<std::int32_t>(CombatFaction::neutral), i32(factions[0]));
    EXPECT_EQ(static_cast<std::int32_t>(CombatFaction::player), i32(factions[1]));
    EXPECT_EQ(static_cast<std::int32_t>(CombatFaction::enemy), i32(factions[2]));
    constexpr std::array operations{AdminOperation::list_zones, AdminOperation::get_capabilities,
        AdminOperation::get_catalog, AdminOperation::get_snapshot, AdminOperation::observe,
        AdminOperation::transfer_player, AdminOperation::spawn_npc, AdminOperation::update_world_object,
        AdminOperation::delete_world_object, AdminOperation::update_enemy_tuning, AdminOperation::save_world,
        AdminOperation::load_world, AdminOperation::build_world, AdminOperation::build_status,
        AdminOperation::list_worlds, AdminOperation::get_world_metadata};
    const auto& admin = defaults.at("AdminOperations").as_array();
    ASSERT_EQ(admin.size(), operations.size());
    for (std::size_t i = 0; i < operations.size(); ++i)
        EXPECT_EQ(static_cast<std::int32_t>(operations[i]), i32(admin[i]));

    for (const auto& value : vectors().at("AdminWorld").as_array()) {
        const auto& row = value.as_object();
        const auto variant = text(row, "Variant");
        SCOPED_TRACE(variant);
        AdminWorldDocumentDto world;
        world.world_id = "world";
        world.zone_specifications.push_back({"zone", "光🌿", "server"});
        auto& placement = world.placements.emplace_back();
        placement.zone_name = "zone";
        placement.object_id = "o1";
        placement.prefab_id = "path/prefab";
        auto& tuning = world.enemy_tuning_overrides.emplace_back();
        tuning.zone_name = "zone";
        tuning.enemy_definition_id = "enemy";
        tuning.scope = "Spawner";
        tuning.target_id = "spawner";
        tuning.max_health = 1;
        if (variant == "world") world.world_id = "🌿";
        else if (variant == "zones") world.zone_specifications.clear();
        else if (variant == "zoneScene") world.zone_specifications[0].client_scene = "　";
        else if (variant == "duplicateZone") world.zone_specifications.push_back(world.zone_specifications.front());
        else if (variant == "npc") placement.kind = AdminWorldPlacementKind::npc;
        else if (variant == "objectKey") placement.prefab_id = "../prefab";
        else if (variant == "rotation") placement.rotation_w = 0.99F;
        else if (variant == "scale") placement.scale_y = 0;
        else if (variant == "zoneMismatch") placement.zone_name = "other";
        else if (variant == "tuningTarget") tuning.target_id.clear();
        else if (variant == "tuningBoundary") {
            tuning.respawn_delay_sec = 86400;
            tuning.experience_reward = 1000000;
        }
        auto error = validate_admin_world_document(&world);
        EXPECT_EQ(error.empty(), row.at("Valid").as_bool());
        EXPECT_EQ(error, text(row, "Error"));
    }
}

TEST(GamesharedReference, Catalogs) {
    const auto directory = std::filesystem::path(GAMESHARED_CANONICAL_CATALOG_DIR);
    const auto& expected = vectors().at("Catalogs").as_object();
    auto items = load_items(directory / ItemCatalog::default_file_name);
    auto progress_items = load_items(directory / ItemCatalog::default_file_name, true);
    auto quests = load_quests(directory / QuestCatalog::default_file_name);
    auto skills = load_skills(directory / SkillCatalog::default_file_name);
    ASSERT_TRUE(items);
    ASSERT_TRUE(progress_items);
    ASSERT_TRUE(quests);
    ASSERT_TRUE(skills);
    EXPECT_EQ(items.value.fingerprint(), text(expected, "Fingerprint"));
    EXPECT_EQ(progress_items.value.fingerprint(), items.value.fingerprint());
    EXPECT_EQ(progress_catalog_bundle_fingerprint(items.value, quests.value, skills.value), text(expected, "Bundle"));
    EXPECT_EQ(items.value.items.size(), expected.at("Items").as_array().size());
    EXPECT_EQ(items.value.recipes.size(), expected.at("Recipes").as_array().size());
    EXPECT_EQ(items.value.starting_items.size(), expected.at("StartingItems").as_array().size());
    EXPECT_EQ(skills.value.skills.size(), expected.at("Skills").as_array().size());
    EXPECT_EQ(quests.value.quests.size(), expected.at("Quests").as_array().size());
    for (const auto& value : expected.at("Items").as_array()) {
        const auto& row = value.as_object();
        auto* item = items.value.find(text(row, "Id"));
        ASSERT_TRUE(item);
        EXPECT_EQ(item->can_purchase, row.at("CanPurchase").as_bool());
        EXPECT_EQ(item->flat_defense, i32(row.at("FlatDefense")));
    }
    for (const auto& value : expected.at("Quests").as_array()) {
        const auto& row = value.as_object();
        auto* quest = quests.value.find(text(row, "Id"));
        ASSERT_TRUE(quest);
        EXPECT_EQ(quest->can_abandon, row.at("CanAbandon").as_bool());
        EXPECT_EQ(quest->prerequisite_quest_id, optional_text(row.at("PrerequisiteQuestId")));
        EXPECT_EQ(quest->requester_node_id, optional_text(row.at("RequesterNodeId")));
        EXPECT_EQ(quest->unavailable_reason, text(row, "UnavailableReason"));
    }
}


TEST(GamesharedReference, CatalogValidationAndRewards) {
    for (const auto& value : vectors().at("CatalogCases").as_array()) {
        const auto& row = value.as_object();
        const auto kind = text(row, "Kind");
        const auto input = text(row, "Json");
        CatalogDiagnostic diagnostic;
        const auto capture = [&](const auto& result) {
            diagnostic = {result.error, result.exception_type, result.message};
        };
        if (kind == "Item") capture(parse_items(input));
        else if (kind == "Quest") capture(parse_quests(input));
        else if (kind == "Skill") capture(parse_skills(input));
        else if (kind == "ProgressItem") capture(parse_items(input, true));
        else FAIL() << kind;
        SCOPED_TRACE(kind + ": " + input);
        const auto error = diagnostic.error;
        EXPECT_EQ(error == CatalogError::none, row.at("Valid").as_bool());
        const auto reference_error = text(row, "Error");
        if (kind == "ProgressItem") EXPECT_EQ(diagnostic.exception_type, reference_error);
        else EXPECT_EQ(diagnostic.message, reference_error);
        if (reference_error.starts_with("JSON ") || reference_error == "JsonReaderException") {
            EXPECT_EQ(error, CatalogError::invalid_json);
        }
        if (reference_error == "InvalidOperationException") {
            EXPECT_EQ(error, CatalogError::invalid_definition);
        }
    }
    const auto directory = std::filesystem::path(GAMESHARED_CANONICAL_CATALOG_DIR).parent_path() / "ProgressServer";
    const auto rewards = load_rewards(directory / RewardCatalog::default_file_name);
    ASSERT_TRUE(rewards);
    const auto& rows = vectors().at("Rewards").as_array();
    ASSERT_EQ(rewards.value.definitions.size(), rows.size());
    for (const auto& value : rows) {
        const auto& row = value.as_object();
        const auto* reward = rewards.value.find(text(row, "EnemyId"));
        ASSERT_TRUE(reward);
        EXPECT_EQ(reward->experience, row.at("Experience").as_int64());
        EXPECT_EQ(reward->drop_max_stack, row.at("DropMaxStack").as_int64());
        EXPECT_EQ(reward->drop_definition_version, i32(row.at("DropDefinitionVersion")));
        EXPECT_EQ(reward->drop_item_id, text(row, "DropItemId"));
        EXPECT_EQ(reward->has_drop(), row.at("HasDrop").as_bool());
    }
}

TEST(GamesharedReference, StarterTownBoundaries) {
    const auto& starter = vectors().at("Starter").as_object();
    for (const auto& value : starter.at("Zones").as_array()) {
        const auto& row = value.as_object();
        auto* zone = resolve_starter_town_zone(row.at("X").to_number<double>(), row.at("Z").to_number<double>());
        EXPECT_EQ(zone ? std::optional{std::string(zone->name)} : std::nullopt, optional_text(row.at("Name")));
    }
    for (const auto& value : starter.at("Flags").as_array()) {
        const auto& row = value.as_object();
        EXPECT_EQ(starter_town_enabled(optional_text(row.at("Text")).value_or("")), row.at("Enabled").as_bool());
    }
}

TEST(GamesharedReference, StarterTown) {
    const auto& expected = vectors().at("Catalogs").as_object();
    EXPECT_EQ(starter_town_zones().size(), expected.at("StarterZones").as_array().size());
    EXPECT_EQ(starter_town_gather_points().size(), expected.at("StarterGather").as_array().size());
    EXPECT_EQ(starter_town_service_points().size(), expected.at("StarterServices").as_array().size());
    EXPECT_EQ(starter_town_fingerprint(), text(expected, "StarterFingerprint"));
    ASSERT_TRUE(resolve_starter_town_zone(550, 650));
    EXPECT_EQ(resolve_starter_town_zone(550, 650)->name, "StarterTownEast"sv);
    EXPECT_FALSE(resolve_starter_town_zone(551, 650));
}
}
}
