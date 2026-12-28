#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include <seamless/progress/database.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/routes.hpp>
#include <seamless/progress/social_rules.hpp>

#include <algorithm>

#include <charconv>
#include <limits>
#include <set>

namespace seamless::progress {
namespace {
using boost::json::array;
using boost::json::object;

using common::http::status;
using gameshared::trim;
using gameshared::utf16_length;

using social::Request;

Param str(std::string v) { return {25, std::move(v)}; }
Param uuid(std::string v) { return {2950, std::move(v)}; }
Param num(std::int64_t v) { return {20, std::to_string(v)}; }

std::string db_text(const Result& r, int row, int col) {
    auto v = typed_field(r, row, col, {25});
    if (!v) throw DbError("42804");
    return *v;
}

std::int64_t db_number(const Result& r, int row, int col) {
    auto v = typed_field(r, row, col, {20});
    if (!v) throw DbError("42804");
    std::int64_t n{};
    auto end = v->data() + v->size();
    auto parsed = std::from_chars(v->data(), end, n);
    if (parsed.ec != std::errc{} || parsed.ptr != end) throw DbError("42804");
    return n;
}

bool canonical_uuid(const std::string& s) {
    return parse_guid(s) == s && s != "00000000-0000-0000-0000-000000000000";
}

bool bounded_trimmed(std::string_view s, std::size_t length) {
    return !s.empty() && s == trim(s) && utf16_length(s) <= length && s.size() <= length * 4;
}

bool no_control(std::string_view s) {
    for (std::size_t i = 0; i < s.size(); ++i) {
        auto ch = static_cast<unsigned char>(s[i]);
        if (ch < 32 || ch == 127) return false;
        if (ch == 0xc2 && i + 1 < s.size() && static_cast<unsigned char>(s[i + 1]) <= 0x9f) return false;
    }
    return true;
}

bool valid_tuple(const Request& r) {
    return valid_user(r.user) && r.session > 0 && r.epoch > 0 && r.token > 0 &&
           canonical_uuid(r.auth) && canonical_uuid(r.claim) && bounded_trimmed(r.gateway, 128);
}

void lock_user(PGconn* c, const std::string& user) {
    query(c, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",
          {str("trade-user:" + user)});
}

void lock_users(PGconn* c, const Request& r, bool two) {
    if (!two || r.user == r.target) {
        lock_user(c, r.user);
    } else if (gameshared::compare_ordinal(r.user, r.target) < 0) {
        lock_user(c, r.user);
        lock_user(c, r.target);
    } else {
        lock_user(c, r.target);
        lock_user(c, r.user);
    }
}

bool current_consumer(PGconn* c, const Request& r) {
    return field(query(c, "SELECT 1 FROM trade_proof.session_registration s JOIN trade_proof.player_progress_consumer p ON p.user_id=s.user_id WHERE s.user_id=$1 AND s.auth_session_id=$2 AND s.session_epoch=$3 AND p.auth_session_id=$2 AND p.session_epoch=$3 AND p.consumer_epoch=$4 AND p.consumer_claim_id=$5 AND p.gateway_instance_id=$6 AND p.routing_owner_fencing_token=$7;",
                       {str(r.user), uuid(r.auth), num(r.session), num(r.epoch), uuid(r.claim), str(r.gateway), num(r.token)}), 0, 0).has_value();
}

std::string command_hash(std::initializer_list<std::string_view> fields) {
    std::string bytes;
    for (auto f : fields) {
        const auto size = static_cast<std::uint32_t>(f.size());
        for (unsigned shift = 0; shift < 32; shift += 8)
            bytes.push_back(static_cast<char>((size >> shift) & 0xffU));
        bytes.append(f);
    }
    auto digest = common::sha256(bytes);
    if (!digest) throw std::runtime_error("SHA-256 failed");
    std::string result;
    constexpr char hex[] = "0123456789abcdef";
    for (unsigned char byte : *digest) {
        result.push_back(hex[byte >> 4]);
        result.push_back(hex[byte & 15]);
    }
    return result;
}

object friend_reply(std::string_view outcome, std::string_view id = {}, std::string_view message = {}) {
    return {{"Outcome", outcome}, {"Recorded", false}, {"OperationId", id},
            {"Pair", nullptr}, {"Snapshot", nullptr}, {"Message", message}};
}

object pair_reply(const Request& r, std::string_view state, std::string_view requester, std::int64_t revision) {
    return {{"UserId", r.user}, {"OtherUserId", r.target}, {"State", state},
            {"RequesterUserId", requester}, {"Revision", revision}};
}

object friend_changed(const Request& r, std::string_view state, std::string_view requester, std::int64_t revision) {
    auto result = friend_reply("Changed", r.id);
    result["Pair"] = pair_reply(r, state, requester, revision);
    return result;
}

void advance_friend_users(PGconn* c, const Request& r, std::int64_t revision) {
    for (const auto* user : {&r.user, &r.target}) {
        query(c, "INSERT INTO trade_proof.friend_user_state(user_id,revision) VALUES($1,$2) ON CONFLICT(user_id) DO UPDATE SET revision=GREATEST(trade_proof.friend_user_state.revision,excluded.revision),updated_at=clock_timestamp();",
              {str(*user), num(revision)});
    }
}

object mutate_friend(PGconn* c, const Request& r) {
    auto fail = [&](std::string_view outcome, std::string_view message) { return friend_reply(outcome, r.id, message); };
    if (!field(query(c, "SELECT 1 FROM trade_proof.player_root WHERE user_id=$1;", {str(r.target)}), 0, 0))
        return fail("InvalidTarget", "Target does not exist.");
    const auto [low, high] = std::minmax(r.user, r.target);
    auto pair = query(c, "SELECT user_low,user_high,state,requester_user_id,revision FROM trade_proof.friend_pair WHERE user_low=$1 AND user_high=$2 FOR UPDATE;",
                      {str(low), str(high)});
    bool exists = PQntuples(pair.get()) != 0;
    if (r.operation == "Request") {
        if (exists) return fail("InvalidState", "Friend pair already exists.");
        const auto has_capacity = [&](const std::string& user, bool outgoing) {
            return db_number(query(c, "SELECT count(*) FROM trade_proof.friend_pair WHERE state='Pending' AND (user_low=$1 OR user_high=$1) AND (requester_user_id=$1)=$2;",
                                   {str(user), {16, outgoing ? "true" : "false"}}), 0, 0) < 100;
        };
        if (!has_capacity(r.user, true) || !has_capacity(r.target, false))
            return fail("LimitExceeded", "Pending request limit reached.");
        const auto last = db_number(query(c, "SELECT greatest(COALESCE((SELECT revision FROM trade_proof.friend_user_state WHERE user_id=$1),0),COALESCE((SELECT revision FROM trade_proof.friend_user_state WHERE user_id=$2),0));",
                                          {str(r.user), str(r.target)}), 0, 0);
        if (last == std::numeric_limits<std::int64_t>::max()) throw std::overflow_error("friend revision");
        const auto next = last + 1;
        query(c, "INSERT INTO trade_proof.friend_pair(user_low,user_high,state,requester_user_id,revision) VALUES($1,$2,'Pending',$3,$4);",
              {str(low), str(high), str(r.user), num(next)});
        advance_friend_users(c, r, next);
        return friend_changed(r, "Pending", r.user, next);
    }
    const bool remove = r.operation == "Remove";
    if (!exists || db_text(pair, 0, 2) != (remove ? "Friends" : "Pending"))
        return fail("InvalidState", remove ? "Friendship is unavailable." : "Pending request is unavailable.");
    const auto requester = db_text(pair, 0, 3);
    if ((r.operation == "Accept" || r.operation == "Reject") && requester == r.user)
        return fail("NotRecipient", r.operation == "Accept" ? "Only the recipient may accept." : "Only the recipient may reject.");
    if (r.operation == "Cancel" && requester != r.user)
        return fail("NotRequester", "Only the requester may cancel.");
    const auto previous = db_number(pair, 0, 4);
    if (r.revision != previous)
        return fail("RevisionMismatch", remove ? "Friend revision is stale." : "Friend request revision is stale.");
    if (r.operation == "Accept") {
        const auto has_capacity = [&](const std::string& user) {
            return db_number(query(c, "SELECT count(*) FROM trade_proof.friend_pair WHERE state=$1 AND (user_low=$2 OR user_high=$2);",
                                   {str("Friends"), str(user)}), 0, 0) < 100;
        };
        if (!has_capacity(r.user) || !has_capacity(r.target))
            return fail("LimitExceeded", "Friend limit reached.");
    }
    if (previous == std::numeric_limits<std::int64_t>::max()) throw std::overflow_error("friend revision");
    const auto next = previous + 1;
    if (r.operation == "Accept") {
        query(c, "UPDATE trade_proof.friend_pair SET state='Friends',revision=$1,updated_at=clock_timestamp() WHERE user_low=$2 AND user_high=$3;",
              {num(next), str(low), str(high)});
    } else {
        query(c, "DELETE FROM trade_proof.friend_pair WHERE user_low=$1 AND user_high=$2;", {str(low), str(high)});
    }
    advance_friend_users(c, r, next);
    return r.operation == "Accept" ? friend_changed(r, "Friends", requester, next) : friend_changed(r, "", "", next);
}

object friend_snapshot(PGconn* c, const Request& r) {
    const auto revision = db_number(query(c, "SELECT COALESCE((SELECT revision FROM trade_proof.friend_user_state WHERE user_id=$1),0);",
                                          {str(r.user)}), 0, 0);
    array friends, incoming, outgoing;
    auto pairs = query(c, "SELECT user_low,user_high,state,requester_user_id,revision FROM trade_proof.friend_pair WHERE user_low=$1 OR user_high=$1 ORDER BY state,user_low,user_high;",
                       {str(r.user)});
    for (int i = 0; i < PQntuples(pairs.get()); ++i) {
        Request identity;
        identity.user = r.user;
        const auto low = db_text(pairs, i, 0);
        identity.target = low == r.user ? db_text(pairs, i, 1) : low;
        const auto state = db_text(pairs, i, 2);
        const auto requester = db_text(pairs, i, 3);
        auto& group = state == "Friends" ? friends : requester == r.user ? outgoing : incoming;
        group.push_back(pair_reply(identity, state, requester, db_number(pairs, i, 4)));
    }
    auto result = friend_reply("Ok");
    result["Snapshot"] = object{{"Revision", revision}, {"Friends", std::move(friends)},
                                {"Incoming", std::move(incoming)}, {"Outgoing", std::move(outgoing)}};
    return result;
}

object guild_reply(std::string_view outcome, std::string_view id = {}, std::string_view message = {}) {
    return {{"Outcome", outcome}, {"Recorded", false}, {"OperationId", id}, {"GuildId", ""},
            {"GuildName", ""}, {"MasterUserId", ""}, {"Revision", 0}, {"Members", array{}},
            {"Message", message}};
}

bool guild_ready(PGconn* c) {
    return typed_field(query(c, "SELECT state='Ready' FROM trade_proof.guild_cutover_state WHERE id=1;"),
                       0, 0, {16}) == "t";
}

std::optional<std::string> member_guild(PGconn* c, const std::string& user) {
    return typed_field(query(c, "SELECT guild_id FROM trade_proof.guild_member WHERE user_id=$1;", {str(user)}),
                       0, 0, {25});
}

Result lock_guild(PGconn* c, const std::string& guild, bool lock_rows = true) {
    return query(c, lock_rows ? "SELECT name,master_user_id,revision FROM trade_proof.guild_state WHERE guild_id=$1 AND state='Active' FOR UPDATE;" : "SELECT name,master_user_id,revision FROM trade_proof.guild_state WHERE guild_id=$1 AND state='Active';", {str(guild)});
}

std::int64_t member_count(PGconn* c, const std::string& guild) {
    return db_number(query(c, "SELECT count(*) FROM trade_proof.guild_member WHERE guild_id=$1;", {str(guild)}), 0, 0);
}

object member_reply(std::string_view user, std::int64_t order) {
    return {{"UserId", user}, {"JoinOrder", order}};
}

object fill_guild(object result, const std::string& guild, const Result& state) {
    result["GuildId"] = guild;
    result["GuildName"] = db_text(state, 0, 0);
    result["MasterUserId"] = db_text(state, 0, 1);
    result["Revision"] = db_number(state, 0, 2);
    return result;
}

object guild_snapshot(PGconn* c, const std::string& guild, bool lock_rows = true) {
    if (!lock_rows) {
        auto rows = query(
            c,
            "SELECT s.name, s.master_user_id, s.revision, m.user_id, m.join_order "
            "FROM trade_proof.guild_state s "
            "LEFT JOIN trade_proof.guild_member m ON m.guild_id=s.guild_id "
            "WHERE s.guild_id=$1 AND s.state='Active' "
            "ORDER BY m.join_order;",
            {str(guild)});
        if (PQntuples(rows.get()) == 0)
            return guild_reply("InvalidState", "", "Guild is unavailable.");
        auto result = fill_guild(guild_reply("Ok"), guild, rows);
        auto& members = result["Members"].as_array();
        for (int i = 0; i < PQntuples(rows.get()); ++i) {
            auto user = typed_field(rows, i, 3, {25});
            auto order = typed_field(rows, i, 4, {20});
            if (user && order) {
                members.push_back(member_reply(*user, db_number(rows, i, 4)));
            } else if (user || order) {
                throw DbError("42804");
            }
        }
        return result;
    }
    auto state = lock_guild(c, guild, true);
    if (PQntuples(state.get()) == 0)
        return guild_reply("InvalidState", "", "Guild is unavailable.");
    auto result = fill_guild(guild_reply("Ok"), guild, state);
    auto members = query(c, "SELECT user_id,join_order FROM trade_proof.guild_member WHERE guild_id=$1 ORDER BY join_order;", {str(guild)});
    for (int i = 0; i < PQntuples(members.get()); ++i)
        result["Members"].as_array().push_back(member_reply(db_text(members, i, 0), db_number(members, i, 1)));
    return result;
}

object read_guild(PGconn* c, const Request& r) {
    if (r.operation == "OwnSnapshot") {
        auto guild = member_guild(c, r.user);
        return guild ? guild_snapshot(c, *guild, false) : guild_reply("InvalidState", "", "User has no guild.");
    }
    if (field(query(c, "SELECT 1 FROM trade_proof.guild_member WHERE user_id=$1;", {str(r.target)}), 0, 0))
        return guild_reply("InvalidState", "", "Target already belongs to a guild.");
    auto guild = member_guild(c, r.user);
    if (!guild) return guild_reply("InvalidState", "", "Actor has no guild.");
    auto state = query(
        c,
        "SELECT s.name, s.master_user_id, s.revision, "
        "(SELECT count(*) FROM trade_proof.guild_member m WHERE m.guild_id=s.guild_id) "
        "FROM trade_proof.guild_state s "
        "WHERE s.guild_id=$1 AND s.state='Active';",
        {str(*guild)});
    if (PQntuples(state.get()) == 0) return guild_reply("InvalidState", "", "Guild unavailable.");
    auto reply = fill_guild(guild_reply("Changed"), *guild, state);
    if (reply["MasterUserId"].as_string() != r.user) return guild_reply("NotMaster", "", "Only master may invite.");
    if (db_number(state, 0, 3) >= 50) return guild_reply("GuildFull", "", "Guild is full.");
    return reply;
}

object mutate_guild(PGconn* c, const Request& r) {
    auto fail = [&](std::string_view outcome, std::string_view message) { return guild_reply(outcome, r.id, message); };
    auto changed = [&] (const std::string& guild) {
        auto result = guild_snapshot(c, guild);
        result["Outcome"] = "Changed";
        result["OperationId"] = r.id;
        return result;
    };
    if (r.operation == "Create" || r.operation == "AcceptInvite") {
        if (member_guild(c, r.user)) return fail("InvalidState", "User already belongs to a guild.");
        if (r.operation == "Create") {
            const auto name = trim(r.name);
            if (!bounded_trimmed(name, 24)) return fail("NameInvalid", "Guild name is invalid.");
            auto guid = common::make_guid();
            if (!guid) throw std::runtime_error("Guild id generation failed");
            std::erase(*guid, '-');
            const auto guild = "guild-" + *guid;
            query(c, "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES($1,'Active',$2,$3,1,2);",
                  {str(guild), str(std::string(name)), str(r.user)});
            query(c, "INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES($2,$1,1);", {str(guild), str(r.user)});
            auto result = guild_reply("Changed", r.id);
            result["GuildId"] = guild;
            result["GuildName"] = name;
            result["MasterUserId"] = r.user;
            result["Revision"] = 1;
            result["Members"].as_array().push_back(member_reply(r.user, 1));
            return result;
        }
        auto state = query(c, "SELECT name,master_user_id,revision,next_join_order FROM trade_proof.guild_state WHERE guild_id=$1 AND state='Active' FOR UPDATE;",
                           {str(r.guild)});
        if (PQntuples(state.get()) == 0) return fail("InviteExpired", "Guild is unavailable.");
        const auto name = db_text(state, 0, 0);
        const auto master = db_text(state, 0, 1);
        const auto revision = db_number(state, 0, 2);
        const auto order = db_number(state, 0, 3);
        if (member_count(c, r.guild) >= 50) return fail("GuildFull", "Guild is full.");
        if (revision == std::numeric_limits<std::int64_t>::max() || order == std::numeric_limits<std::int64_t>::max())
            return fail("LimitExceeded", "Guild limit reached.");
        query(c, "INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES($1,$2,$3);",
              {str(r.user), str(r.guild), num(order)});
        query(c, "UPDATE trade_proof.guild_state SET revision=$2,next_join_order=$3,updated_at=clock_timestamp() WHERE guild_id=$1;",
              {str(r.guild), num(revision + 1), num(order + 1)});
        auto result = changed(r.guild);
        result["GuildName"] = name;
        result["MasterUserId"] = master;
        return result;
    }

    bool kick = r.operation == "Kick";
    if (kick && r.user == r.target) return fail("InvalidTarget", "Cannot kick self.");
    auto guild = member_guild(c, r.user);
    if (!guild) return fail("InvalidState", "User has no guild.");
    auto state = lock_guild(c, *guild);
    if (PQntuples(state.get()) == 0) return fail("InvalidState", "Guild is unavailable.");
    const auto name = db_text(state, 0, 0);
    auto master = db_text(state, 0, 1);
    const auto revision = db_number(state, 0, 2);
    if (kick && master != r.user) return fail("NotMaster", "Only master may kick.");
    if (revision == std::numeric_limits<std::int64_t>::max()) return fail("LimitExceeded", "Guild limit reached.");
    if (kick) {
        if (!field(query(c, "SELECT 1 FROM trade_proof.guild_member WHERE guild_id=$1 AND user_id=$2;",
                         {str(*guild), str(r.target)}), 0, 0))
            return fail("InvalidTarget", "Target is not a member.");
        query(c, "DELETE FROM trade_proof.guild_member WHERE user_id=$1;", {str(r.target)});
        query(c, "UPDATE trade_proof.guild_state SET revision=$1,updated_at=clock_timestamp() WHERE guild_id=$2;",
              {num(revision + 1), str(*guild)});
        auto result = changed(*guild);
        result["GuildName"] = name;
        return result;
    }
    auto count = member_count(c, *guild);
    query(c, "DELETE FROM trade_proof.guild_member WHERE user_id=$1;", {str(r.user)});
    if (count == 1) {
        query(c, "UPDATE trade_proof.guild_state SET state='Disbanded',master_user_id=NULL,revision=$1,updated_at=clock_timestamp() WHERE guild_id=$2;",
              {num(revision + 1), str(*guild)});
        auto result = guild_reply("Changed", r.id);
        result["GuildId"] = *guild;
        result["GuildName"] = name;
        result["Revision"] = revision + 1;
        return result;
    }
    if (master == r.user) {
        master = db_text(query(c, "SELECT user_id FROM trade_proof.guild_member WHERE guild_id=$1 ORDER BY join_order LIMIT 1;",
                               {str(*guild)}), 0, 0);
    }
    query(c, "UPDATE trade_proof.guild_state SET master_user_id=$1,revision=$2,updated_at=clock_timestamp() WHERE guild_id=$3;",
          {str(master), num(revision + 1), str(*guild)});
    return changed(*guild);
}

bool one_of(std::string_view value, std::initializer_list<std::string_view> choices) {
    return std::find(choices.begin(), choices.end(), value) != choices.end();
}

bool guild_outcome(std::string_view operation, std::string_view outcome) {
    if (operation == "Create") return one_of(outcome, {"Changed", "InvalidState", "NameInvalid"});
    if (operation == "AcceptInvite") return one_of(outcome, {"Changed", "InvalidState", "InviteExpired", "GuildFull", "LimitExceeded"});
    if (operation == "Leave") return one_of(outcome, {"Changed", "InvalidState", "LimitExceeded"});
    return one_of(outcome, {"Changed", "InvalidState", "InvalidTarget", "NotMaster", "LimitExceeded"});
}

std::optional<object> replay_guild(const object& input, const Request& r, std::string_view outcome) {
    auto result = guild_reply(outcome, r.id);
    if (input.size() != result.size() || !guild_outcome(r.operation, outcome)) return {};
    for (auto& kv : result) {
        auto v = input.if_contains(kv.key());
        if (!v || v->kind() != kv.value().kind()) return {};
        kv.value() = *v;
    }
    auto text = [&](const char* key) { return std::string_view(result.at(key).as_string()); };
    auto revision = result["Revision"].as_int64();
    const auto& members = result["Members"].as_array();
    if (!result["Recorded"].as_bool() || text("Outcome") != outcome || text("OperationId") != r.id ||
        members.size() > 50 || utf16_length(text("Message")) > 1024)
        return {};
    if (outcome != "Changed") {
        if (!text("GuildId").empty() || !text("GuildName").empty() || !text("MasterUserId").empty() ||
            revision != 0 || !members.empty() || text("Message").empty()) return {};
        return result;
    }
    if (!text("Message").empty() || !bounded_trimmed(text("GuildId"), 128) || !no_control(text("GuildId")) ||
        !bounded_trimmed(text("GuildName"), 24) || revision <= 0)
        return {};
    std::set<std::string> users;
    std::int64_t previous = 0;
    array ordered;
    for (const auto& item : members) {
        auto m = item.if_object();
        if (!m || m->size() != 2) return {};
        auto u = m->if_contains("UserId");
        auto j = m->if_contains("JoinOrder");
        if (!u || !u->is_string() || !j || !j->is_int64() || j->as_int64() <= previous) return {};
        std::string user(u->as_string());
        if (!valid_user(user) || !bounded_trimmed(user, 128) || !no_control(user) || !users.insert(user).second)
            return {};
        previous = j->as_int64();
        ordered.push_back(member_reply(user, previous));
    }
    const std::string master(text("MasterUserId"));
    bool valid;
    if (r.operation == "Create") {
        valid = revision == 1 && master == r.user && users.size() == 1 && users.contains(r.user) && previous == 1;
    } else if (r.operation == "AcceptInvite") {
        valid = text("GuildId") == r.guild && users.size() >= 2 && users.contains(r.user) && users.contains(master);
    } else if (r.operation == "Leave") {
        valid = users.empty() ? master.empty() : users.size() <= 49 && !users.contains(r.user) && users.contains(master);
    } else {
        valid = users.size() <= 49 && master == r.user && users.contains(r.user) && !users.contains(r.target);
    }
    if (!valid) return {};
    result["Members"] = std::move(ordered);
    return result;
}

std::optional<object> replay_friend(const object& input, const Request& r, std::string_view outcome) {
    if (!one_of(outcome, {"Changed", "InvalidState", "InvalidTarget", "NotRequester", "NotRecipient",
                         "RevisionMismatch", "LimitExceeded"})) return {};
    auto result = friend_reply("");
    for (auto& kv : result) {
        if (auto v = input.if_contains(kv.key())) kv.value() = *v;
    }
    auto expected = [&](const char* key, std::string_view text) {
        return result.at(key).is_string() && result.at(key).as_string() == text;
    };
    if (!result["Recorded"].is_bool() || !result["Recorded"].as_bool() ||
        !expected("Outcome", outcome) || !expected("OperationId", r.id) || !result["Snapshot"].is_null()) return {};
    if (result["Message"].is_null()) throw std::invalid_argument("Null stored friend message");
    if (!result["Message"].is_string() || utf16_length(result["Message"].as_string()) > 1024) return {};
    if (outcome != "Changed")
        return result["Pair"].is_null() && !result["Message"].as_string().empty() ? std::optional(result) : std::nullopt;
    auto pair = result["Pair"].if_object();
    if (!pair || !expected("Message", "")) return {};
    auto state = r.operation == "Request" ? "Pending" : r.operation == "Accept" ? "Friends" : "";
    std::string requester = r.operation == "Request" ? r.user : r.operation == "Accept" ? r.target : "";
    auto rev = pair->if_contains("Revision");
    if (!rev || !rev->is_int64() || rev->as_int64() <= 0) return {};
    auto canonical = pair_reply(r, state, requester, rev->as_int64());
    for (auto& kv : canonical) {
        auto v = pair->if_contains(kv.key());
        if (!v && (kv.key() == "State" || kv.key() == "RequesterUserId") &&
            kv.value().as_string().empty()) continue;
        if (!v || *v != kv.value()) return {};
    }
    result["Pair"] = std::move(canonical);
    return result;
}

using social::Path;

object execute(Services& svc, const Request& r, Path path) {
    const bool guild = path != Path::friend_command && path != Path::friend_read;
    const bool reading = path == Path::guild_read || path == Path::friend_read;
    const bool replay_only = path == Path::guild_replay;
    const bool writing = !reading && !replay_only;
    auto fail = [&](std::string_view outcome, std::string_view message) {
        return guild ? guild_reply(outcome, r.id, message) : friend_reply(outcome, r.id, message);
    };
    try {
        auto lease = svc.pool.acquire();
        auto c = lease.get();
        Transaction tx(c,writing ? TransactionMode::read_write : TransactionMode::read_only);
        bool entered = replay_only || enter_runtime_gate(c);
        if (!entered && reading)
            return fail("Unavailable", guild ? "Guild cutover is unavailable." : "Progress runtime is unavailable.");
        if (writing) svc.pool.ensure_current_generation(c, svc.generation, true);
        lock_users(c, r, path == Path::friend_command ||
                         (path == Path::guild_command && r.operation == "Kick") ||
                         (path == Path::guild_read && r.operation == "InviteEligibility"));
        if (!writing) svc.pool.ensure_current_generation(c, svc.generation, false);
        if (!current_consumer(c, r)) return fail("ConsumerSuperseded", "The consumer owner is newer.");
        std::string hash;
        if (!reading) {
            auto command_hash = [&] {
                if (r.null_name) throw std::invalid_argument("Null guild name");
                return guild ? social::guild_hash(r) : social::friend_hash(r);
            };
            if (!replay_only) hash = command_hash();
            const char* sql = guild
                ? "SELECT encode(request_sha256,'hex'),operation,outcome,payload::text FROM trade_proof.guild_command_result WHERE actor_user_id=$1 AND session_epoch=$2 AND operation_id=$3 FOR UPDATE;"
                : "SELECT encode(request_sha256,'hex'),operation,outcome,payload::text FROM trade_proof.friend_command_result WHERE actor_user_id=$1 AND session_epoch=$2 AND operation_id=$3 FOR UPDATE;";
            std::vector<Param> args{str(r.user), num(r.session), uuid(r.id)};
            if (replay_only) {
                sql = "SELECT encode(r.request_sha256,'hex'),r.operation,r.outcome,r.payload::text FROM trade_proof.guild_command_result r JOIN trade_proof.session_registration s ON s.user_id=r.actor_user_id AND s.session_epoch=r.session_epoch WHERE r.actor_user_id=$1 AND r.session_epoch=$2 AND r.operation_id=$3 AND s.auth_session_id=$4;";
                args.push_back(uuid(r.auth));
            }
            auto stored = query(c, sql, args);
            if (PQntuples(stored.get()) != 0) {
                if (replay_only) hash = command_hash();
                if (db_text(stored, 0, 0) != hash || db_text(stored, 0, 1) != r.operation)
                    return fail("IdempotencyConflict", "Operation id has different input.");
                auto outcome = db_text(stored, 0, 2);
                boost::system::error_code ec;
                boost::json::parse_options options;
                options.max_depth = 64;
                auto payload = boost::json::parse(db_text(stored, 0, 3), ec, {}, options);
                std::optional<object> result;
                if (!ec && payload.is_object())
                    result = guild ? replay_guild(payload.as_object(), r, outcome) : replay_friend(payload.as_object(), r, outcome);
                if (!result) {
                    svc.pool.schema_failure_flag() = true;
                    return fail("Unavailable", guild ? "Stored guild result is invalid." : "Stored friend result is invalid.");
                }
                tx.commit();
                return *result;
            }
            if (replay_only) {
                tx.commit();
                return fail("NotRecorded", "Guild command is not recorded.");
            }
        }
        if (!entered || !runtime_allowed(c, svc.proof) || (guild && !guild_ready(c)))
            return fail("Unavailable", guild ? "Guild cutover is not ready." : "Progress runtime is unavailable.");
        object result;
        if (reading) {
            result = guild ? read_guild(c, r) : friend_snapshot(c, r);
        } else {
            result = guild ? mutate_guild(c, r) : mutate_friend(c, r);
            result["Recorded"] = true;
            query(c, guild
                      ? "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES($1,$2,$3,decode($4,'hex'),$5,$6,CAST($7 AS jsonb));"
                      : "INSERT INTO trade_proof.friend_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES($1,$2,$3,decode($4,'hex'),$5,$6,CAST($7 AS jsonb));",
                  {str(r.user), num(r.session), uuid(r.id), str(hash), str(r.operation),
                   str(std::string(result["Outcome"].as_string())), str(boost::json::serialize(result))});
        }
        tx.commit();
        return result;
    } catch (const std::overflow_error&) {
        return fail("LimitExceeded", guild ? "Guild limit reached." : "Friend revision limit reached.");
    } catch (const DbError& e) {
        if (writing) svc.metrics.save_failures.add(1, {guild ? "guild_command" : "friend_command"});
        if (e.state == "42804") {
            svc.pool.schema_failure_flag() = true;
            return fail("Unavailable", guild ? "Guild schema is invalid." : "Friend schema is invalid.");
        }
        return fail("Unavailable", guild ? "Guild database is unavailable." : "Friend database is unavailable.");
    }
}

bool bind_request(const DtoValue& body, Request& r, Path path, std::string_view route_operation) {
    const bool guild = path != Path::friend_command && path != Path::friend_read;
    const bool read = path == Path::guild_read || path == Path::friend_read;
    r.protocol = guild ? 2 : 1;
    const bool bound = bind_dto_object(body, [&](std::string_view name, const DtoValue& field) {
        auto is = [&](std::string_view property) { return dto_name(name, property); };
        auto read_string = [&](std::string& out, bool* is_null = nullptr) {
            std::optional<std::string> text;
            if (!dto_string(field, text)) return false;
            if (is_null) *is_null = !text.has_value();
            // A null must still fail the request fields that require an empty string.
            out = text ? std::move(*text) : std::string(1, '\0');
            return true;
        };
        if (is("ProtocolVersion")) {
            std::int32_t protocol{};
            if (!dto_int32(field, protocol)) return false;
            r.protocol = protocol;
            return true;
        }
        if (is("UserId")) return read_string(r.user, &r.null_user);
        if (is("AuthSessionId")) return read_string(r.auth);
        if (is("ConsumerClaimId")) return read_string(r.claim);
        if (is("GatewayInstanceId")) return read_string(r.gateway, &r.null_gateway);
        if (is("SessionEpoch")) return dto_int64(field, r.session);
        if (is("ConsumerEpoch")) return dto_int64(field, r.epoch);
        if (is("RoutingOwnerFencingToken")) return dto_int64(field, r.token);
        if (path != Path::friend_read && is("TargetUserId")) return read_string(r.target, &r.null_target);
        if (!read && is("OperationId")) return read_string(r.id, &r.null_id);
        if ((!read && is("Operation")) || (path == Path::guild_read && is("ReadKind")))
            return read_string(r.operation);
        if (!read && guild && is("Name")) return read_string(r.name, &r.null_name);
        if (!read && guild && is("GuildId")) return read_string(r.guild);
        if (!read && guild && is("FromUserId")) return read_string(r.from, &r.null_from);
        if (!read && is(guild ? "InviteRevision" : "ExpectedPairRevision"))
            return dto_int64(field, r.revision);
        return true;
    });
    if (!route_operation.empty()) r.operation = route_operation;
    return bound;
}


}

std::string social::guild_hash(const Request& r) {
    const auto revision = std::to_string(r.revision);
    return command_hash({"guild-command-v2", r.user, r.id, r.operation, r.name, r.guild, r.from, revision, r.target});
}

std::string social::friend_hash(const Request& r) {
    const auto revision = std::to_string(r.revision);
    return command_hash({"friend-command-v1", r.user, r.id, r.operation, r.target, revision});
}

bool social::valid_request(const Request& r, Path path) {
    const bool guild = path != Path::friend_command && path != Path::friend_read;
    if (r.protocol != (guild ? 2 : 1) || r.null_user || r.null_gateway || !valid_tuple(r)) return false;
    if (path == Path::friend_read) return true;
    if (path == Path::guild_read) {
        return r.operation == "OwnSnapshot" ? r.target.empty()
             : r.operation == "InviteEligibility" && !r.null_target && valid_user(r.target) && r.target != r.user;
    }
    if (!canonical_uuid(r.id)) return false;
    if (path == Path::friend_command) {
        return !r.null_target && valid_user(r.target) && r.target != r.user &&
               (r.operation == "Request" ? r.revision == 0 :
                one_of(r.operation, {"Accept", "Reject", "Cancel", "Remove"}) && r.revision > 0);
    }
    if (r.operation == "AcceptInvite") {
        return r.name.empty() && bounded_trimmed(r.guild, 128) && no_control(r.guild) &&
               !r.null_from && valid_user(r.from) && r.revision > 0 && r.target.empty();
    }
    if (!r.guild.empty() || !r.from.empty() || r.revision != 0) return false;
    if (r.operation == "Create") return r.target.empty();
    if (r.operation == "Leave") return r.name.empty() && r.target.empty();
    return r.operation == "Kick" && r.name.empty() && !r.null_target && valid_user(r.target);
}

namespace {
common::HttpResponse handle(Services& svc, const common::HttpRequest& http, Path path, std::string_view operation) {
    std::string json;
    if (auto error = read_json_body(http, json)) return common::response(*error);
    auto body = parse_dto_json(json);
    Request r;
    if (!body || !bind_request(*body, r, path, operation))
        return common::response(status::bad_request);
    const bool guild = path != Path::friend_command && path != Path::friend_read;
    auto fail = [&](std::string_view outcome, std::string_view message) {
        auto id = r.null_id ? std::string_view{} : std::string_view(r.id);
        return guild ? guild_reply(outcome, id, message) : friend_reply(outcome, id, message);
    };
    object result;
    if (!valid_request(r, path)) {
        std::string_view message;
        switch (path) {
            case Path::guild_command: message = "Invalid guild command."; break;
            case Path::guild_replay: message = "Invalid recorded guild command."; break;
            case Path::guild_read: message = "Invalid guild read."; break;
            case Path::friend_command: message = "Invalid friend command."; break;
            case Path::friend_read: message = "Invalid friend read."; break;
        }
        result = fail("InvalidInput", message);
    } else {
        if (!svc.dispatcher.run(r.user, [&] { result = execute(svc, r, path); }))
            result = fail("Busy", "The user queue is full.");
    }
    const auto& outcome = result["Outcome"].as_string();
    auto code = guild && outcome == "Unavailable" ? status::service_unavailable
                : !guild && (outcome == "InvalidInput" || outcome == "Busy") ? status::bad_request : status::ok;
    if (guild && json_reply(code, result).body().size() > 1024 * 1024)
        return common::response(status::service_unavailable);
    return aspnet_json_reply(code, result);
}
}

void register_guild_friends_api(common::HttpServer& server, Services& svc) {
    auto post = [&](const char* route, Path path, std::string_view operation = {}) {
        server.route(common::http::verb::post, route,
                     [&svc, path, operation](const auto& req, const auto&) { return handle(svc, req, path, operation); });
    };
    post("/api/guild/create", Path::guild_command, "Create");
    post("/api/guild/accept-invite", Path::guild_command, "AcceptInvite");
    post("/api/guild/leave", Path::guild_command, "Leave");
    post("/api/guild/kick", Path::guild_command, "Kick");
    post("/api/guild/recorded-command", Path::guild_replay);
    post("/api/guild/own-snapshot", Path::guild_read, "OwnSnapshot");
    post("/api/guild/invite-eligibility", Path::guild_read, "InviteEligibility");
    post("/api/friends/command", Path::friend_command);
    post("/api/friends/read", Path::friend_read);
}
}
