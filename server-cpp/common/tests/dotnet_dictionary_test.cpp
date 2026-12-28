#include "seamless/common/dotnet_dictionary.hpp"
#include <gtest/gtest.h>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>

namespace {
using namespace seamless::common;
struct Collide {
    std::size_t operator()(int) const { return 0; }
};

template <class Range> std::string join(const Range &r) {
    std::ostringstream out;
    bool first = true;
    for (const auto &item : r) {
        if (!first)
            out << ',';
        first = false;
        if constexpr (requires {
                          item.first;
                          item.second;
                      })
            out << item.first << ':' << item.second;
        else
            out << item;
    }
    return out.str();
}
template <DotnetRuntime R> void check_vectors() {
    DotnetDictionary<int, int, R, Collide> d;
    DotnetHashSet<int, R, Collide> s;
    auto path = std::filesystem::path(__FILE__).parent_path() / "vectors/dotnet_dictionary.txt";
    std::ifstream input(path);
    ASSERT_TRUE(input) << path;
    std::string row;
    unsigned lines{};
    while (std::getline(input, row)) {
        if (!row.empty() && row.back() == '\r')
            row.pop_back();
        SCOPED_TRACE(++lines);
        auto a = row.find('|'), b = row.find('|', a + 1);
        ASSERT_NE(a, row.npos);
        ASSERT_NE(b, row.npos);
        int op{}, k{}, v{};
        std::istringstream in(row.substr(0, a));
        ASSERT_TRUE(in >> op >> k >> v);
        bool present = d.contains_key(k);
        switch (op) {
        case 0:
            EXPECT_EQ(d.try_add(k, v), !present);
            EXPECT_EQ(s.add(k), !present);
            break;
        case 1:
            d[k] = v;
            s.add(k);
            break;
        case 2:
            EXPECT_EQ(d.remove(k), present);
            EXPECT_EQ(s.remove(k), present);
            break;
        case 3:
            if (present) {
                EXPECT_THROW(d.add(k, v), std::invalid_argument);
            } else
                d.add(k, v);
            s.add(k);
            break;
        case 4:
            d.clear();
            s.clear();
            break;
        default:
            FAIL() << "unrecognized operation";
        }
        ASSERT_EQ(join(d), row.substr(a + 1, b - a - 1));
        ASSERT_EQ(join(s), row.substr(b + 1));
        ASSERT_EQ(d.count(), s.count());
        ASSERT_EQ(s.contains(k), d.contains_key(k));
        int lookup = -1;
        ASSERT_EQ(d.try_get_value(k, lookup), s.contains(k));
        if (s.contains(k)) {
            EXPECT_EQ(lookup, d.at(k));
        } else {
            EXPECT_EQ(lookup, 0);
        }
    }
    EXPECT_EQ(lines, 3348u);
}
TEST(DotnetDictionary, Net10Reference) { check_vectors<DotnetRuntime::net10>(); }
TEST(DotnetDictionary, UnityMonoReference) { check_vectors<DotnetRuntime::unity_mono>(); }

template <DotnetRuntime R> void empty_refill(std::string expected_set) {
    DotnetDictionary<int, int, R> d;
    DotnetHashSet<int, R> s;
    for (auto k : {1, 2, 3}) {
        d[k] = k;
        s.add(k);
    }
    for (auto k : {2, 1, 3}) {
        d.remove(k);
        s.remove(k);
    }
    for (auto k : {4, 5, 6}) {
        d[k] = k;
        s.add(k);
    }
    EXPECT_EQ(join(d.keys()), "5,6,4");
    EXPECT_EQ(join(s), expected_set);
}
TEST(DotnetDictionary, RemoveLastDiffersByRuntime) {
    empty_refill<DotnetRuntime::net10>("5,6,4");
    empty_refill<DotnetRuntime::unity_mono>("4,5,6");
}
TEST(DotnetDictionary, IndexerViewsAndMutation) {
    DotnetDictionary<std::string, int> d;
    auto keys = d.keys();
    auto values = d.values();
    d.add("x", 1);
    d.add("y", 2);
    d.add("z", 3);
    auto it = d.begin();
    d["x"] = 7;
    d["y"] = d["x"];
    EXPECT_EQ(it->second, 1);
    ++it;
    EXPECT_EQ(it->second, 7);
    EXPECT_EQ(join(keys), "x,y,z");
    EXPECT_EQ(join(values), "7,7,3");
    EXPECT_FALSE(d.try_add("x", 9));
    d.remove("z");
    ++it;
    EXPECT_TRUE(it == d.end());
    it = d.begin();
    d.clear();
    ++it;
    EXPECT_TRUE(it == d.end());
    it = d.begin();
    d.add("new", 99);
    EXPECT_THROW(++it, std::logic_error);
    EXPECT_THROW(static_cast<int>(d["missing"]), std::out_of_range);
    EXPECT_EQ(d.count(), 1u);
}
TEST(DotnetDictionary, UnityInvalidatesSuccessfulChanges) {
    DotnetDictionary<int, int, DotnetRuntime::unity_mono> d;
    d[1] = 1;
    auto it = d.begin();
    d[1] = 1;
    EXPECT_THROW(++it, std::logic_error);
    auto keys = d.keys();
    auto k = keys.begin();
    d.remove(1);
    EXPECT_THROW(++k, std::logic_error);
    it = d.begin();
    d.clear();
    EXPECT_THROW(++it, std::logic_error);
    DotnetHashSet<int, DotnetRuntime::unity_mono> s;
    s.add(1);
    auto e = s.begin();
    EXPECT_FALSE(s.add(1));
    EXPECT_FALSE(s.remove(8));
    EXPECT_EQ(*e, 1);
    s.remove(1);
    EXPECT_THROW(++e, std::logic_error);
    DotnetHashSet<int> modern;
    modern.add(1);
    auto m = modern.begin();
    modern.clear();
    ++m;
    EXPECT_TRUE(m == modern.end());
}
} // namespace

TEST(DotnetDictionary, EqualKeysKeepOriginalRepresentative) {
    struct Hash {
        std::size_t operator()(int k) const { return static_cast<std::size_t>(k % 10); }
    };
    struct Equal {
        bool operator()(int a, int b) const { return a % 10 == b % 10; }
    };
    DotnetDictionary<int, int, DotnetRuntime::net10, Hash, Equal> d;
    d.add(1, 5);
    d[11] = 8;
    EXPECT_EQ(join(d), "1:8");
    DotnetHashSet<int, DotnetRuntime::net10, Hash, Equal> s;
    EXPECT_TRUE(s.add(1));
    EXPECT_FALSE(s.add(11));
    int stored{};
    EXPECT_TRUE(s.try_get_value(21, stored));
    EXPECT_EQ(stored, 1);
    EXPECT_FALSE(s.try_get_value(2, stored));
    EXPECT_EQ(stored, 0);
}
