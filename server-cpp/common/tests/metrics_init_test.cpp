#include <seamless/common/metrics.hpp>
#include <gtest/gtest.h>

TEST(MetricsInitialization, PrometheusNet821WithLabels) {
    seamless::common::Metrics metrics;
    metrics.counter("init_counter", "counter", {"operation"}).initialize({"write"});
    metrics.gauge("init_gauge", "gauge", {"operation"}).initialize({"write"});
    auto hist = metrics.histogram("init_hist", "histogram", {1, 2}, {"operation"});
    hist.initialize({"write"});
    EXPECT_EQ(metrics.render(), R"(# HELP init_counter counter
# TYPE init_counter counter
init_counter{operation="write"} 0
# HELP init_gauge gauge
# TYPE init_gauge gauge
init_gauge{operation="write"} 0
# HELP init_hist histogram
# TYPE init_hist histogram
init_hist_sum{operation="write"} 0
init_hist_count{operation="write"} 0
init_hist_bucket{operation="write",le="1"} 0
init_hist_bucket{operation="write",le="2"} 0
init_hist_bucket{operation="write",le="+Inf"} 0
)");
    hist.observe(1, {"write"});
    auto observed = metrics.render();
    hist.initialize({"write"});
    EXPECT_EQ(metrics.render(), observed);
    EXPECT_THROW(hist.initialize({}), std::invalid_argument);
}
