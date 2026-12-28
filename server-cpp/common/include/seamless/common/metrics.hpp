#pragma once
#include <seamless/common/http.hpp>
#include <vector>

namespace seamless::common {
class Metrics {
public:
    using Labels = std::vector<std::string>;
    Metrics();
    ~Metrics();
    class Metric;
    Metric counter(std::string name, std::string help, Labels label_names = {});
    Metric gauge(std::string name, std::string help, Labels label_names = {});
    Metric histogram(std::string name, std::string help, std::vector<double> buckets, Labels label_names = {});
    std::string render() const;
private:
    struct Impl;
    std::shared_ptr<Impl> impl_;
    friend void register_metrics(HttpServer&, const Metrics&);
};
class Metrics::Metric {
public:
    // A resolved sample keeps the registry's structural mutex out of steady-state
    // updates.  It is valid for the lifetime of its Metrics registry.
    class Child {
      public:
        void add(double value = 1) const;
        void set(double value) const;
        void observe(double value) const;
      private:
        friend class Metric;
        Child(std::shared_ptr<Impl> impl, void *family, void *sample)
            : impl_(std::move(impl)), family_(family), sample_(sample) {}
        std::shared_ptr<Impl> impl_;
        void *family_{};
        void *sample_{};
    };
    void initialize(const Labels& labels) const;
    Child child(const Labels& labels) const;
    void add(double value = 1, const Labels& labels = {}) const;
    void set(double value, const Labels& labels = {}) const;
    void observe(double value, const Labels& labels = {}) const;
private:
    friend class Metrics;
    Metric(std::shared_ptr<Impl> impl, std::string name);
    std::shared_ptr<Impl> impl_;
    std::string name_;
};
void register_metrics(HttpServer& server, const Metrics& metrics);
// process_* families (CPU time, memory, threads, descriptors) read from /proc. Every /metrics
// endpoint appends this to its registry text; Metrics::render() itself stays registry-only.
std::string render_process_metrics();
}
