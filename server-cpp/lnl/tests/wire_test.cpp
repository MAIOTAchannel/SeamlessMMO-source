#include "seamless/lnl/wire.hpp"
#include <gtest/gtest.h>
using namespace seamless::lnl;
TEST(Window, WrapAndDuplicates) {
    AckWindow w;
    for (unsigned seq = 0; seq < 32769; ++seq) {
        unsigned n = seq % 32768;
        ASSERT_EQ(w.receive(n, n), AckWindow::Result::fresh);
        ASSERT_EQ(w.receive(n, n), AckWindow::Result::duplicate);
    }
    EXPECT_EQ(sequence_distance(0, 32767), 1);
    EXPECT_EQ(w.receive(130, 1), AckWindow::Result::outside);
    EXPECT_EQ(w.packet(14, 2).size(), 13u);
}
TEST(Wire, MergedBoundaries) {
    Bytes p{1, 0, 7, 2, 0, 8, 9};
    auto parts = split_merged(p);
    ASSERT_TRUE(parts);
    ASSERT_EQ(parts->size(), 2u);
    EXPECT_EQ(parts->back()[1], 9);
    p.pop_back();
    EXPECT_FALSE(split_merged(p));
}
TEST(Wire, InvalidHeaders) {
    EXPECT_FALSE(inspect(Bytes{1, 0, 0, 16}, 4));
    EXPECT_FALSE(inspect(Bytes{129, 0, 0, 2, 0, 0, 3, 0, 3, 0, 8}, 4));
    Bytes req(18);
    req[0] = 6;
    req[1] = 13;
    req[17] = 28;
    EXPECT_FALSE(parse_request(req));
    req.resize(46);
    auto request = parse_request(req);
    ASSERT_TRUE(request);
    EXPECT_EQ(connect_accept(*request, 9)[11], 9);
}
