#include <seamless/progress/progress_metrics.hpp>

namespace seamless::progress {
ProgressMetrics::ProgressMetrics(common::Metrics& registry)
    : commands(registry.counter("progress_postgres_commands_total",
          "PostgreSQL SQL commands executed through libpq; outcomes are not classified.", {"outcome"})),
      bytes(registry.counter("progress_postgres_bytes_total",
          "PostgreSQL TCP payload bytes sampled around libpq calls, including transaction control.", {"direction"})),
      duration(registry.histogram("progress_postgres_duration_seconds",
          "PostgreSQL SQL command duration observed around libpq calls.",
          {0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10})),
      transaction_duration(registry.histogram("progress_postgres_transaction_duration_seconds",
          "PostgreSQL transaction control duration observed around libpq calls.",
          {0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10}, {"statement"})),
      save_failures(registry.counter("progress_save_failures_total",
          "Progress write transactions that failed with a database or schema error and were rolled back.", {"operation"})) {
    for (auto operation : {"normal_command", "kill_reward", "server_event", "trade_command",
                           "session_registration", "guild_command", "friend_command",
                           "zone_placement", "lifecycle_recovery"})
        save_failures.add(0, {operation});
}
}
