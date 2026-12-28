#include <algorithm>
#include <boost/locale/encoding_utf.hpp>
#include <chrono>
#include <fcntl.h>
#include <fstream>
#include <limits>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/guardian_outbox.hpp>
#include <seamless/zone/outbox_journal_frame.hpp>
#include <set>
#include <sys/stat.h>
#include <unistd.h>

namespace seamless::zone {
namespace {
namespace j = boost::json;
using Doc = j::object;
using I = std::int64_t;
void insist(bool v) {
    if (!v)
        throw std::invalid_argument("invalid guardian outbox");
}
bool blank(std::string_view s) {
    auto u = boost::locale::conv::utf_to_utf<char16_t>(s.data(), s.data() + s.size(), boost::locale::conv::stop);
    return std::ranges::all_of(u, [](char16_t c) {
        return c == 32 || (c >= 9 && c <= 13) || c == 0x85 || c == 0xa0 || c == 0x1680 ||
               (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029 || c == 0x202f || c == 0x205f ||
               c == 0x3000;
    });
}
std::string guid() {
    auto s = common::make_guid().value();
    std::erase(s, '-');
    return s;
}
std::string hex(std::string_view bytes) {
    constexpr char chars[] = "0123456789abcdef";
    std::string result;
    for (unsigned char b : bytes) {
        result += chars[b >> 4];
        result += chars[b & 15];
    }
    return result;
}
std::string str(const Doc &obj, const char *key) { return std::string(obj.at(key).as_string()); }
I num(const Doc &obj, const char *key) { return obj.at(key).as_int64(); }
I inc(I n) {
    insist(n < INT64_MAX);
    return n + 1;
}
Doc empty_doc() {
    return {
        {"NextSequence", 1}, {"NextPlayerSequences", Doc{}}, {"PlayerStreams", Doc{}}, {"Pending", j::array{}}};
}
Doc stream(std::string_view id, I seq, I touched) {
    return {{"StreamId", id}, {"NextSequence", seq}, {"LastTouchedUnixMilliseconds", touched}};
}
Doc entry(const GuardianKill &g, I seq, I player_seq, std::string_view stream_id, I time) {
    return {{"PlayerSequence", player_seq},
            {"PlayerStreamId", stream_id},
            {"Sequence", seq},
            {"ZoneName", g.zone},
            {"ServerInstanceKey", g.instance},
            {"ProducerInstanceId", g.producer},
            {"OriginZoneManagerId", g.origin},
            {"PlayerUserId", g.user},
            {"EnemyEntityId", g.enemy},
            {"SpawnGeneration", g.spawn},
            {"KillerEntityId", g.killer},
            {"AttemptCount", 0},
            {"NextAttemptUnixMilliseconds", time}};
}
std::string retirement_candidate(const Doc &streams, const j::array &pending) {
    std::set<std::string> busy;
    for (const auto &p : pending)
        busy.insert(str(p.as_object(), "PlayerUserId"));
    std::optional<std::pair<I, std::u16string>> best;
    std::string victim;
    for (const auto &p : streams) {
        std::string key(p.key());
        if (busy.contains(key))
            continue;
        auto rank = std::pair(num(p.value().as_object(), "LastTouchedUnixMilliseconds"),
                              boost::locale::conv::utf_to_utf<char16_t>(key));
        if (!best || rank < *best) {
            best = rank;
            victim = key;
        }
    }
    insist(best.has_value());
    return victim;
}
void defaults(Doc &dst, const Doc &source) {
    for (auto &p : dst)
        if (const auto *v = source.if_contains(p.key()))
            p.value() = *v;
}
Doc load_doc(const Doc &source, bool &changed) {
    auto out = empty_doc();
    defaults(out, source);
    auto &streams = out.at("PlayerStreams");
    if (streams.is_null())
        streams = Doc{};
    auto &players = streams.as_object();
    for (auto &p : players) {
        auto s = stream("", 1, 0);
        defaults(s, p.value().as_object());
        p.value() = std::move(s);
    }
    auto &legacy = out.at("NextPlayerSequences");
    if (!legacy.is_null())
        for (const auto &p : legacy.as_object()) {
            if (!players.contains(p.key()))
                players[p.key()] = stream("legacy-" + std::string(p.key()), p.value().as_int64(), 0);
            changed = true;
        }
    legacy = Doc{};
    auto &pending = out.at("Pending").as_array();
    std::set<I> seen;
    for (auto &value : pending) {
        auto e = entry({}, 0, 0, "", 0);
        defaults(e, value.as_object());
        auto user = str(e, "PlayerUserId");
        auto ps = num(e, "PlayerSequence"), seq = num(e, "Sequence");
        if (!players.contains(user)) {
            players[user] = stream("legacy-" + user, inc(ps), 0);
            changed = true;
        }
        auto &s = players.at(user).as_object();
        if (blank(str(e, "PlayerStreamId"))) {
            e["PlayerStreamId"] = s.at("StreamId");
            changed = true;
        }
        if (num(s, "NextSequence") <= ps) {
            s["NextSequence"] = inc(ps);
            changed = true;
        }
        for (auto key : {"PlayerStreamId", "ZoneName", "ServerInstanceKey", "ProducerInstanceId",
                         "OriginZoneManagerId", "PlayerUserId"})
            insist(!blank(str(e, key)));
        for (auto key : {"EnemyEntityId", "KillerEntityId", "AttemptCount", "SpawnGeneration"})
            insist(num(e, key) >= 0 && num(e, key) <= INT32_MAX);
        insist(seq >= 1 && ps >= 1 && num(e, "SpawnGeneration") > 0 &&
               num(e, "NextAttemptUnixMilliseconds") >= 0 && seen.insert(seq).second &&
               seq < num(out, "NextSequence"));
        value = std::move(e);
    }
    while (players.size() > 4096) {
        players.stable_erase(retirement_candidate(players, pending));
        changed = true;
    }
    for (const auto &p : players)
        insist(!blank(p.key()) && !blank(str(p.value().as_object(), "StreamId")) &&
               num(p.value().as_object(), "NextSequence") >= 1);
    insist(num(out, "NextSequence") >= 1);
    return out;
}
void quote(std::string &out, std::string_view s) {
    constexpr char hexchar[] = "0123456789ABCDEF";
    out += '"';
    for (auto c :
         boost::locale::conv::utf_to_utf<char16_t>(s.data(), s.data() + s.size(), boost::locale::conv::stop)) {
        switch (c) {
        case '\b':
            out += "\\b";
            continue;
        case '\f':
            out += "\\f";
            continue;
        case '\n':
            out += "\\n";
            continue;
        case '\r':
            out += "\\r";
            continue;
        case '\t':
            out += "\\t";
            continue;
        case '\\':
            out += "\\\\";
            continue;
        default:
            break;
        }
        if (c >= 32 && c < 127 &&
            std::string_view("\"&'<>+`").find(static_cast<char>(c)) == std::string_view::npos)
            out += static_cast<char>(c);
        else {
            out += "\\u";
            for (int shift = 12; shift >= 0; shift -= 4)
                out += hexchar[(c >> shift) & 15];
        }
    }
    out += '"';
}
void serialize(std::string &out, const j::value &v) {
    if (v.is_string()) {
        quote(out, v.as_string());
        return;
    }
    if (v.is_object()) {
        out += '{';
        bool first = true;
        for (const auto &p : v.as_object()) {
            if (!first)
                out += ',';
            first = false;
            quote(out, p.key());
            out += ':';
            serialize(out, p.value());
        }
        out += '}';
        return;
    }
    if (v.is_array()) {
        out += '[';
        bool first = true;
        for (const auto &elem : v.as_array()) {
            if (!first)
                out += ',';
            first = false;
            serialize(out, elem);
        }
        out += ']';
        return;
    }
    out += std::to_string(v.as_int64());
}
} // namespace
std::filesystem::path guardian_outbox_path(const std::filesystem::path &root, std::string_view zone,
                                           std::string_view instance) {
    insist(!blank(root.string()) && !blank(zone) && !blank(instance));
    return root / "guardian-kill-outbox" / ("zone-" + hex(journal_sha256(zone))) /
           ("instance-" + hex(journal_sha256(instance))) / "guardian-kill-outbox.json";
}
GuardianOutbox::GuardianOutbox(std::filesystem::path path) : path_(std::move(path)), doc_(empty_doc()) {
    if (!std::filesystem::exists(path_))
        return;
    try {
        std::ifstream file(path_, std::ios::binary);
        if (!file)
            throw std::runtime_error("cannot read guardian outbox");
        std::string bytes(std::istreambuf_iterator<char>(file), {});
        bool changed = false;
        auto doc = load_doc(j::parse(bytes).as_object(), changed);
        if (changed)
            persist(std::move(doc));
        else
            doc_ = std::move(doc);
        auto &pending = doc_.at("Pending").as_array();
        std::sort(pending.begin(), pending.end(), [](const auto &a, const auto &b) {
            return num(a.as_object(), "Sequence") < num(b.as_object(), "Sequence");
        });
    } catch (const std::bad_alloc &) {
        throw;
    } catch (const std::exception &) {
        operational_ = false;
        auto ticks = std::chrono::duration_cast<std::chrono::duration<I, std::ratio<1, 10000000>>>(
                         std::chrono::system_clock::now().time_since_epoch())
                         .count() +
                     621355968000000000LL;
        std::error_code ec;
        std::filesystem::rename(path_, path_.string() + ".corrupt." + std::to_string(ticks) + "." + guid(), ec);
    }
}
void GuardianOutbox::persist(Doc doc) {
    std::string bytes;
    serialize(bytes, doc);
    if (path_.has_parent_path())
        std::filesystem::create_directories(path_.parent_path());
    auto temp = path_.string() + ".tmp." + guid();
    int fd = open(temp.c_str(), O_CREAT | O_EXCL | O_WRONLY | O_CLOEXEC, 0600);
    if (fd < 0)
        throw std::system_error(errno, std::generic_category());
    try {
        std::size_t pos = 0;
        while (pos < bytes.size()) {
            auto n = write(fd, bytes.data() + pos, bytes.size() - pos);
            if (n < 0 && errno == EINTR)
                continue;
            if (n <= 0)
                throw std::system_error(errno, std::generic_category());
            pos += static_cast<std::size_t>(n);
        }
        if (fsync(fd) < 0)
            throw std::system_error(errno, std::generic_category());
        int close_result = close(fd);
        fd = -1;
        if (close_result < 0 || rename(temp.c_str(), path_.c_str()) < 0)
            throw std::system_error(errno, std::generic_category());
        doc_ = std::move(doc);
    } catch (...) {
        if (fd >= 0)
            close(fd);
        unlink(temp.c_str());
        throw;
    }
}
I GuardianOutbox::append(const GuardianKill &g, I now) {
    insist(operational_ && !blank(g.zone) && !blank(g.instance) && !blank(g.producer) && !blank(g.origin) &&
           !blank(g.user) && g.enemy >= 0 && g.killer >= 0 && g.spawn > 0);
    auto doc = doc_;
    auto &players = doc.at("PlayerStreams").as_object();
    auto &pending = doc.at("Pending").as_array();
    if (!players.contains(g.user)) {
        if (players.size() >= 4096) {
            // Dictionary.Remove followed by Add reuses the freed entry index in .NET.
            auto victim = retirement_candidate(players, pending);
            Doc replaced;
            for (const auto &p : players) {
                if (p.key() == victim)
                    replaced[g.user] = stream(guid(), 1, now);
                else
                    replaced[p.key()] = p.value();
            }
            players = std::move(replaced);
        } else
            players[g.user] = stream(guid(), 1, now);
    }
    auto &player = players.at(g.user).as_object();
    auto seq = num(doc, "NextSequence"), ps = num(player, "NextSequence");
    pending.push_back(entry(g, seq, ps, str(player, "StreamId"), now));
    player["NextSequence"] = inc(ps);
    player["LastTouchedUnixMilliseconds"] = now;
    doc["NextSequence"] = inc(seq);
    persist(std::move(doc));
    return seq;
}
bool GuardianOutbox::ack(std::string_view producer, I seq, I now) {
    insist(operational_);
    auto doc = doc_;
    auto &pending = doc.at("Pending").as_array();
    for (auto it = pending.begin(); it != pending.end(); ++it) {
        auto &e = it->as_object();
        if (num(e, "Sequence") != seq || str(e, "ProducerInstanceId") != producer)
            continue;
        doc.at("PlayerStreams").as_object().at(str(e, "PlayerUserId")).as_object()["LastTouchedUnixMilliseconds"] =
            now;
        pending.erase(it);
        persist(std::move(doc));
        return true;
    }
    return false;
}
void GuardianOutbox::mark_attempt(I seq, I now) {
    insist(operational_);
    auto doc = doc_;
    for (auto &v : doc.at("Pending").as_array()) {
        auto &e = v.as_object();
        if (num(e, "Sequence") != seq)
            continue;
        auto attempts = num(e, "AttemptCount");
        insist(attempts < INT32_MAX);
        auto delay = std::min<I>(30000, 1000LL << std::min<I>(attempts, 5));
        insist(now <= INT64_MAX - delay);
        e["AttemptCount"] = attempts + 1;
        e["NextAttemptUnixMilliseconds"] = now + delay;
        persist(std::move(doc));
        return;
    }
}
std::vector<Doc> GuardianOutbox::due(I now) const {
    std::vector<Doc> out;
    if (operational_)
        for (const auto &v : doc_.at("Pending").as_array())
            if (num(v.as_object(), "NextAttemptUnixMilliseconds") <= now)
                out.push_back(v.as_object());
    return out;
}
} // namespace seamless::zone
