#include <seamless/common/log.hpp>
#include <boost/json/array.hpp>
#include <gtest/gtest.h>

namespace seamless::common {
TEST(StructuredLogNested, MatchesCSharpAcquisitionVector) {
    StructuredEvent event;
    event.extra["items"] = boost::json::array{boost::json::object{
        {"itemId", "猫\r\n\x01\t"}, {"definitionVersion", 1}, {"quantity", 3}}};
    // StructuredEventLog.FormatEvent with WriteSafeString and WriteSafeNumber inside WriteStartArray.
    EXPECT_TRUE(format_event(event).ends_with(R"("items":[{"itemId":"\u732B   ","definitionVersion":1,"quantity":3}]})"));
}
TEST(StructuredLogNested, RejectsForbiddenKeysInsideArrays) {
    StructuredEvent event;
    event.extra["items"] = boost::json::array{boost::json::object{{"accessToken", "example"}}};
    EXPECT_THROW(format_event(event), std::invalid_argument);
}
}
