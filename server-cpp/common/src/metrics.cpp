#include <seamless/common/metrics.hpp>
#include <algorithm>
#include <atomic>
#include "dotnet_number.hpp"
#include <cmath>
#include <mutex>
#include <memory>
#include <set>
#include <stdexcept>

namespace seamless::common {
namespace {
enum class Kind { counter, gauge, histogram };
struct Sample {
    std::atomic<double> value{0};
    std::atomic<std::uint64_t> count{0};
    std::unique_ptr<std::atomic<std::uint64_t>[]> buckets;
    std::size_t bucket_count{};
    void prepare_buckets(std::size_t size) {
        bucket_count = size;
        buckets = std::make_unique<std::atomic<std::uint64_t>[]>(size);
        for (std::size_t i = 0; i < size; ++i) buckets[i].store(0, std::memory_order_relaxed);
    }
};
void atomic_add(std::atomic<double> &target, double value) {
    auto old = target.load(std::memory_order_relaxed);
    while (!target.compare_exchange_weak(old, old + value, std::memory_order_relaxed)) {}
}
struct Family {
    Kind kind;
    std::string help;
    Metrics::Labels names;
    std::vector<double> bounds;
    std::map<Metrics::Labels, Sample> samples;
    Sample& get(const Metrics::Labels& labels) {
        if (labels.size() != names.size()) throw std::invalid_argument("Wrong metric label count");
        auto [it, inserted] = samples.try_emplace(labels);
        if (inserted) it->second.prepare_buckets(bounds.size());
        return it->second;
    }
};
std::string escape(std::string_view input, bool label) {
    std::string output;
    for (const char ch : input) {
        if (ch == '\n') output += "\\n";
        else if (ch == '\\' || (label && ch == '"')) { output += '\\'; output += ch; }
        else output += ch;
    }
    return output;
}
std::string number(double input) {
    if (std::isnan(input)) return "NaN";
    if (std::isinf(input)) return input < 0 ? "-Inf" : "+Inf";
    return detail::dotnet_double(input);
}
bool valid_name(std::string_view name, bool metric) {
    const auto first = [metric](char ch) {
        return ch == '_' || (metric && ch == ':') || (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z');
    };
    return !name.empty() && first(name.front()) && std::ranges::all_of(name, [&](char ch) {
        return first(ch) || (ch >= '0' && ch <= '9');
    });
}
}
struct Metrics::Impl {
    mutable std::mutex mutex;
    std::map<std::string, Family> families;
    void create(const std::string& name, Family family) {
        std::lock_guard guard(mutex);
        if (!valid_name(name, true) || families.contains(name))
            throw std::invalid_argument("Invalid or duplicate metric name");
        std::set<std::string> seen;
        for (const auto& key : family.names) {
            if (!valid_name(key, false) || key.starts_with("__") || !seen.insert(key).second ||
                (family.kind == Kind::histogram && key == "le"))
                throw std::invalid_argument("Invalid or duplicate metric label");
        }
        if (family.names.empty()) family.get({});
        families.emplace(name, std::move(family));
    }
    struct RenderedSample {
        Metrics::Labels labels;
        double value;
        std::uint64_t count;
        std::vector<std::uint64_t> buckets;
    };
    struct RenderedFamily {
        std::string name, help;
        Kind kind;
        Metrics::Labels names;
        std::vector<double> bounds;
        std::vector<RenderedSample> samples;
    };
    std::string render() const {
        std::vector<RenderedFamily> snapshot;
        {
            std::lock_guard guard(mutex);
            snapshot.reserve(families.size());
            for (const auto& [name, family] : families) {
                if (family.samples.empty()) continue;
                auto &copy = snapshot.emplace_back(name, family.help, family.kind, family.names, family.bounds);
                copy.samples.reserve(family.samples.size());
                for (const auto& [values, sample] : family.samples) {
                    auto &sample_copy = copy.samples.emplace_back(values, sample.value.load(std::memory_order_relaxed),
                                                                   sample.count.load(std::memory_order_relaxed));
                    sample_copy.buckets.reserve(sample.bucket_count);
                    for (std::size_t i = 0; i < sample.bucket_count; ++i)
                        sample_copy.buckets.push_back(sample.buckets[i].load(std::memory_order_relaxed));
                }
            }
        }
        std::string output;
        for (const auto& family : snapshot) {
            const auto &name = family.name;
            const auto kind = family.kind == Kind::counter ? "counter" :
                              family.kind == Kind::gauge ? "gauge" : "histogram";
            output += "# HELP " + name + " " + escape(family.help, false) + "\n";
            output += "# TYPE " + name + " " + kind + "\n";
            for (const auto& sample : family.samples) {
                const auto& values = sample.labels;
                std::string labels;
                for (std::size_t i = 0; i < values.size(); ++i) {
                    if (i) labels += ',';
                    labels += family.names[i] + "=\"" + escape(values[i], true) + "\"";
                }
                const auto line = [&](std::string_view suffix, std::string_view fields, std::string_view val) {
                    output += name;
                    output += suffix;
                    if (!fields.empty()) { output += '{'; output += fields; output += '}'; }
                    output += ' ';
                    output += val;
                    output += '\n';
                };
                if (family.kind == Kind::histogram) {
                    const auto prefix = labels.empty() ? labels : labels + ',';
                    line("_sum", labels, number(sample.value));
                    line("_count", labels, std::to_string(sample.count));
                    std::uint64_t cumulative = 0;
                    for (std::size_t i = 0; i < family.bounds.size(); ++i) {
                        cumulative += sample.buckets[i];
                        line("_bucket", prefix + "le=\"" + number(family.bounds[i]) + "\"", std::to_string(cumulative));
                    }
                    line("_bucket", prefix + "le=\"+Inf\"", std::to_string(sample.count));
                } else line("", labels, number(sample.value));
            }
        }
        return output;
    }
};
Metrics::Metrics() : impl_(std::make_shared<Impl>()) {}
Metrics::~Metrics() = default;
Metrics::Metric::Metric(std::shared_ptr<Impl> impl, std::string name)
    : impl_(std::move(impl)), name_(std::move(name)) {}
Metrics::Metric Metrics::counter(std::string name, std::string help, Labels label_names) {
    impl_->create(name, {Kind::counter, std::move(help), std::move(label_names), {}, {}});
    return Metric(impl_, std::move(name));
}
Metrics::Metric Metrics::gauge(std::string name, std::string help, Labels label_names) {
    impl_->create(name, {Kind::gauge, std::move(help), std::move(label_names), {}, {}});
    return Metric(impl_, std::move(name));
}
Metrics::Metric Metrics::histogram(std::string name, std::string help, std::vector<double> buckets, Labels label_names) {
    if (!std::ranges::all_of(buckets, [](double b) { return std::isfinite(b); }) ||
        !std::ranges::is_sorted(buckets) || std::ranges::adjacent_find(buckets) != buckets.end())
        throw std::invalid_argument("Histogram buckets must be finite and strictly increasing");
    impl_->create(name, {Kind::histogram, std::move(help), std::move(label_names), std::move(buckets), {}});
    return Metric(impl_, std::move(name));
}
void Metrics::Metric::initialize(const Labels& labels) const {
    std::lock_guard guard(impl_->mutex);
    impl_->families.at(name_).get(labels);
}
Metrics::Metric::Child Metrics::Metric::child(const Labels& labels) const {
    std::lock_guard guard(impl_->mutex);
    auto& family = impl_->families.at(name_);
    return Child(impl_, &family, &family.get(labels));
}
void Metrics::Metric::add(double value, const Labels& labels) const {
    std::lock_guard guard(impl_->mutex);
    auto& family = impl_->families.at(name_);
    if (family.kind == Kind::histogram || (family.kind == Kind::counter && !(value >= 0)))
        throw std::invalid_argument("Invalid metric increment");
    atomic_add(family.get(labels).value, value);
}
void Metrics::Metric::set(double value, const Labels& labels) const {
    std::lock_guard guard(impl_->mutex);
    auto& family = impl_->families.at(name_);
    if (family.kind != Kind::gauge) throw std::invalid_argument("Only gauges can be assigned");
    family.get(labels).value.store(value, std::memory_order_relaxed);
}
void Metrics::Metric::observe(double value, const Labels& labels) const {
    std::lock_guard guard(impl_->mutex);
    auto& family = impl_->families.at(name_);
    if (family.kind != Kind::histogram) throw std::invalid_argument("Metric must be a histogram");
    if (std::isnan(value)) return;
    auto& sample = family.get(labels);
    sample.count.fetch_add(1, std::memory_order_relaxed);
    atomic_add(sample.value, value);
    const auto bucket = std::ranges::lower_bound(family.bounds, value);
    if (bucket != family.bounds.end())
        sample.buckets[static_cast<std::size_t>(bucket - family.bounds.begin())].fetch_add(1, std::memory_order_relaxed);
}
void Metrics::Metric::Child::add(double value) const {
    auto &family = *static_cast<Family *>(family_);
    if (family.kind == Kind::histogram || (family.kind == Kind::counter && !(value >= 0)))
        throw std::invalid_argument("Invalid metric increment");
    atomic_add(static_cast<Sample *>(sample_)->value, value);
}
void Metrics::Metric::Child::set(double value) const {
    auto &family = *static_cast<Family *>(family_);
    if (family.kind != Kind::gauge) throw std::invalid_argument("Only gauges can be assigned");
    static_cast<Sample *>(sample_)->value.store(value, std::memory_order_relaxed);
}
void Metrics::Metric::Child::observe(double value) const {
    auto &family = *static_cast<Family *>(family_);
    if (family.kind != Kind::histogram) throw std::invalid_argument("Metric must be a histogram");
    if (std::isnan(value)) return;
    auto &sample = *static_cast<Sample *>(sample_);
    sample.count.fetch_add(1, std::memory_order_relaxed);
    atomic_add(sample.value, value);
    const auto bucket = std::ranges::lower_bound(family.bounds, value);
    if (bucket != family.bounds.end())
        sample.buckets[static_cast<std::size_t>(bucket - family.bounds.begin())].fetch_add(1, std::memory_order_relaxed);
}
std::string Metrics::render() const { return impl_->render(); }
void register_metrics(HttpServer& server, const Metrics& metrics) {
    server.route(http::verb::get, "/metrics", [impl = metrics.impl_](const auto&, const auto&) {
        return response(http::status::ok, impl->render() + render_process_metrics(), "text/plain; version=0.0.4; charset=utf-8");
    });
}
}
