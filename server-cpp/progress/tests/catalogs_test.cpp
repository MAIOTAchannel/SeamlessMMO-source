#include <seamless/progress/catalogs.hpp>
#include <filesystem>
#include <fstream>
#include <gtest/gtest.h>
namespace seamless::progress {
TEST(ProgressCatalogs, MatchesManagedBundleFingerprint) {
    auto load=[](const char* file) {
        std::ifstream input(std::filesystem::read_symlink("/proc/self/exe").parent_path()/file);
        return boost::json::parse(std::string{std::istreambuf_iterator<char>(input),{}}).as_object();
    };
    Catalogs catalogs{load("items.json"),load("quests.json"),load("skills.json"),load("reward-catalog.json")};
    normalize_quest_objectives(catalogs.quests, boost::json::serialize(catalogs.quests));
    catalogs.validate();
    EXPECT_EQ(catalogs.fingerprint(),"89186AF147139ED156611347E25F10FA9709D07995727CD78E1D1F0ABCA48C9B");
}
TEST(ProgressCatalogs, NormalizesVisitAndPreservesOtherObjectiveCounts) {
    const auto normalize=[](std::string_view kind, int count) {
        boost::json::object objective{{"kind", kind}, {"targetId", "target"}, {"requiredCount", count}};
        boost::json::object quest{{"id","example"}, {"objectives",boost::json::array{objective}}};
        boost::json::object catalog{{"quests",boost::json::array{quest}}};
        normalize_quest_objectives(catalog, boost::json::serialize(catalog));
        return catalog.at("quests").as_array()[0].as_object().at("objectives").as_array()[0].as_object();
    };
    for (auto count : {-1, 0, 1, 2}) {
        const auto visit=normalize("VisitZone",count);
        EXPECT_EQ(visit.at("requiredCount").as_int64(),1);
        EXPECT_EQ(visit.at("description").as_string(),"target");
    }
    for (auto kind : {"Kill", "Gather", "Craft", "Equip"}) {
        EXPECT_EQ(normalize(kind,2).at("requiredCount").as_int64(),2);
        EXPECT_THROW(normalize(kind,0),std::invalid_argument);
    }
}
}
