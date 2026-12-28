#include <seamless/common/metrics.hpp>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <unistd.h>

namespace seamless::common {
namespace {
// Fields of /proc/self/stat that follow the parenthesised command name; index 0 is "state".
std::vector<std::string> stat_fields() {
    std::ifstream file("/proc/self/stat");
    std::string text((std::istreambuf_iterator<char>(file)), {});
    const auto close = text.rfind(')');
    std::vector<std::string> fields;
    if (close == std::string::npos) return fields;
    std::istringstream rest(text.substr(close + 1));
    for (std::string field; rest >> field;) fields.push_back(std::move(field));
    return fields;
}
double status_kb(const std::string& text, const char* key) {
    const auto at = text.find(key);
    return at == std::string::npos ? 0.0 : std::strtod(text.c_str() + at + std::char_traits<char>::length(key), nullptr);
}
double boot_time() {
    std::ifstream file("/proc/stat");
    for (std::string line; std::getline(file, line);)
        if (line.starts_with("btime ")) return std::strtod(line.c_str() + 6, nullptr);
    return 0;
}
}
// Same family names as the prometheus-net defaults the C# servers expose,
// plus the conventional process_resident_memory_bytes.
std::string render_process_metrics() {
    const auto fields = stat_fields();
    if (fields.size() < 22) return {};
    const auto ticks = static_cast<double>(sysconf(_SC_CLK_TCK));
    const auto field = [&](std::size_t n) { return std::strtod(fields[n].c_str(), nullptr); };
    std::ifstream status_file("/proc/self/status");
    const std::string status((std::istreambuf_iterator<char>(status_file)), {});
    const auto resident = status_kb(status, "VmRSS:") * 1024;
    const auto shared = (status_kb(status, "RssFile:") + status_kb(status, "RssShmem:")) * 1024;
    std::size_t handles = 0;
    std::error_code error;
    for (std::filesystem::directory_iterator it("/proc/self/fd", error), end; !error && it != end; it.increment(error))
        ++handles;
    if (handles) --handles; // The directory iterator's own descriptor.
    std::string output;
    const auto emit = [&](const char* name, const char* type, const char* help, double value) {
        char number[64];
        std::snprintf(number, sizeof(number), "%.17g", value);
        output += std::string("# HELP ") + name + ' ' + help + "\n# TYPE " + name + ' ' + type + '\n' + name + ' ' +
                  number + '\n';
    };
    emit("process_cpu_seconds_total", "counter", "Total user and system CPU time spent in seconds.",
         (field(11) + field(12)) / ticks);
    emit("process_resident_memory_bytes", "gauge", "Resident memory size in bytes.", resident);
    emit("process_working_set_bytes", "gauge", "Process working set", resident);
    emit("process_private_memory_bytes", "gauge", "Process private memory size", resident - shared);
    emit("process_virtual_memory_bytes", "gauge", "Virtual memory size in bytes.", status_kb(status, "VmSize:") * 1024);
    emit("process_num_threads", "gauge", "Total number of threads", field(17));
    emit("process_open_handles", "gauge", "Number of open handles", static_cast<double>(handles));
    if (const auto boot = boot_time(); boot > 0)
        emit("process_start_time_seconds", "gauge", "Start time of the process since unix epoch in seconds.",
             boot + field(19) / ticks);
    return output;
}
}
