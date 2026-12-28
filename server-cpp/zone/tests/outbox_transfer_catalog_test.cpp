#include <gtest/gtest.h>
#include <fstream>
#include <sstream>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/outbox_transfer_catalog.hpp>
namespace seamless::zone {
namespace {
void compare_catalog_rows(const std::filesystem::path &path, bool keyed, std::size_t expected_count) {
    std::ifstream rows(path);
    ASSERT_TRUE(rows);
    char temporary[] = "/tmp/zone-catalog-XXXXXX";
    ASSERT_NE(mkdtemp(temporary), nullptr);
    struct Cleanup {
        std::filesystem::path root;
        ~Cleanup() { std::filesystem::remove_all(root); }
    } cleanup{temporary};
    const auto input = cleanup.root / "skills.json";
    std::size_t count = 0;
    for (std::string row; std::getline(rows, row);) {
        std::istringstream columns(row);
        std::string name, encoded;
        std::string key = "a";
        if (keyed) {
            std::string key_bytes;
            ASSERT_TRUE(columns >> key_bytes);
            auto decoded = common::base64_decode(key_bytes);
            ASSERT_TRUE(decoded);
            key = *decoded;
        }
        int expected;
        std::int64_t duration;
        ASSERT_TRUE(columns >> name >> encoded >> expected >> duration);
        SCOPED_TRACE(name);
        auto bytes = common::base64_decode(encoded);
        ASSERT_TRUE(bytes);
        {
            std::ofstream out(input, std::ios::binary);
            out.write(bytes->data(), static_cast<std::streamsize>(bytes->size()));
            ASSERT_TRUE(out.good());
        }
        auto catalog = load_transfer_skill_catalog(input);
        EXPECT_EQ(catalog.has_value(), expected == 1);
        if (catalog) {
            EXPECT_EQ(catalog->maximum_cooldown(key).value_or(-1), duration);
        }
        ++count;
    }
    EXPECT_EQ(count, expected_count);
}
TEST(TransferCatalog, UnityJsonUtilityFileVectors) {
    compare_catalog_rows(ZONE_CATALOG_VECTOR_PATH, false, 26);
}
TEST(TransferCatalog, UnityJsonUtilityScalarVectors) {
    auto vectors = std::filesystem::path(ZONE_CATALOG_VECTOR_PATH).parent_path();
    compare_catalog_rows(vectors / "transfer_catalog_scalar_unity.tsv", true, 15);
}
TEST(TransferCatalog, UnityJsonUtilityExactKeysAndCooldowns) {
    auto vectors = std::filesystem::path(ZONE_CATALOG_VECTOR_PATH).parent_path();
    compare_catalog_rows(vectors / "transfer_catalog_exact_unity.tsv", true, 23);
}
} // namespace
} // namespace seamless::zone