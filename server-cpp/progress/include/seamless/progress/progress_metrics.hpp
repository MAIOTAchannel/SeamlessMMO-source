#pragma once
#include <seamless/common/metrics.hpp>

namespace seamless::progress {
struct ProgressMetrics {
    explicit ProgressMetrics(common::Metrics& registry);
    common::Metrics::Metric commands;
    common::Metrics::Metric bytes;
    common::Metrics::Metric duration;
    common::Metrics::Metric transaction_duration;
    common::Metrics::Metric save_failures;
};
}
