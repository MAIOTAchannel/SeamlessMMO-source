#include <seamless/auth/auth.hpp>
#include <sqlite3.h>
#include <array>

namespace seamless::auth {
namespace {
StoreError sqlite_error(int code) {
    switch (code & 0xff) {
        case SQLITE_OK: case SQLITE_DONE: case SQLITE_ROW: return StoreError::none;
        case SQLITE_BUSY: case SQLITE_LOCKED: return StoreError::busy;
        case SQLITE_CONSTRAINT: return StoreError::constraint;
        default: return StoreError::sqlite;
    }
}

class Database {
public:
    Database(const std::string& path, bool existing) {
        const auto flags = SQLITE_OPEN_READWRITE | (existing ? 0 : SQLITE_OPEN_CREATE);
        error = sqlite_error(sqlite3_open_v2(path.c_str(), &db_, flags, nullptr));
        if (error == StoreError::none) error = sqlite_error(sqlite3_busy_timeout(db_, 30000));
    }

    StoreError exec(const char* sql) const {
        if (error != StoreError::none) return error;
        return sqlite_error(sqlite3_exec(db_, sql, nullptr, nullptr, nullptr));
    }

    sqlite3* get() const { return db_; }
    ~Database() { sqlite3_close(db_); }
    Database(const Database&) = delete;
    Database& operator=(const Database&) = delete;
    StoreError error;
private:
    sqlite3* db_ = nullptr;
};

class Statement {
public:
    Statement(const Database& db, const char* sql) : error(db.error) {
        if (error == StoreError::none)
            error = sqlite_error(sqlite3_prepare_v2(db.get(), sql, -1, &stmt_, nullptr));
    }
    ~Statement() { sqlite3_finalize(stmt_); }
    Statement(const Statement&) = delete;
    Statement& operator=(const Statement&) = delete;

    void text(int index, std::string_view value) {
        if (error == StoreError::none)
            error = sqlite_error(sqlite3_bind_text64(stmt_, index, value.empty() ? "" : value.data(),
                value.size(), SQLITE_TRANSIENT, SQLITE_UTF8));
    }
    void blob(int index, const std::string& value) {
        if (error == StoreError::none)
            error = sqlite_error(sqlite3_bind_blob64(stmt_, index, value.data(), value.size(), SQLITE_TRANSIENT));
    }
    void number(int index, std::int64_t value) {
        if (error == StoreError::none)
            error = sqlite_error(sqlite3_bind_int64(stmt_, index, value));
    }
    int step() {
        if (error != StoreError::none) return SQLITE_ERROR;
        const int code = sqlite3_step(stmt_);
        error = sqlite_error(code);
        return code;
    }
    std::string text(int index) const {
        const auto* bytes = reinterpret_cast<const char*>(sqlite3_column_text(stmt_, index));
        return column_bytes(index, bytes);
    }
    std::string blob(int index) const {
        return column_bytes(index, static_cast<const char*>(sqlite3_column_blob(stmt_, index)));
    }
    bool is_null(int index) const { return sqlite3_column_type(stmt_, index) == SQLITE_NULL; }
    std::int64_t number(int index) const { return sqlite3_column_int64(stmt_, index); }
    int small_number(int index) const { return sqlite3_column_int(stmt_, index); }
    StoreError error;
private:
    std::string column_bytes(int index, const char* bytes) const {
        return bytes ? std::string(bytes, static_cast<std::size_t>(sqlite3_column_bytes(stmt_, index))) : std::string{};
    }
    sqlite3_stmt* stmt_ = nullptr;
};

struct SqliteTimer {
    AuthMetrics* metrics;
    const char* operation;
    Stopwatch::time_point start = Stopwatch::now();
    ~SqliteTimer() {
        if (metrics) metrics->sqlite.observe(elapsed(start), {operation});
    }
};

StoreResult<bool> has_revision(const Database& db) {
    Statement stmt(db, "PRAGMA table_info(users);");
    while (stmt.step() == SQLITE_ROW) {
        if (stmt.text(1) == "management_revision") return {true};
    }
    return {false, stmt.error};
}

StoreError insert_user(const Database& db, const User& user, Time now) {
    Statement stmt(db, R"sql(
        INSERT INTO users (user_id, username, password_salt, password_hash, hash_iterations, created_at_utc)
        VALUES (?, ?, ?, ?, ?, ?);
    )sql");
    stmt.text(1, user.id);
    stmt.text(2, user.username);
    stmt.blob(3, user.password.salt);
    stmt.blob(4, user.password.hash);
    stmt.number(5, user.password.iterations);
    stmt.text(6, format_time(now));
    stmt.step();
    return stmt.error;
}

ManagedUser managed_row(const Statement& stmt) {
    return {stmt.text(0), stmt.text(1), stmt.text(2),
            stmt.is_null(3) ? std::nullopt : std::optional(stmt.text(3)), stmt.number(4)};
}

StoreResult<ManagedUser> read_and_commit(const Database& db, std::string_view id) {
    ManagedUser row;
    {
        Statement stmt(db, "SELECT user_id, username, created_at_utc, last_login_utc, management_revision "
                           "FROM users WHERE user_id=?;");
        stmt.text(1, id);
        if (stmt.step() != SQLITE_ROW)
            return {{}, stmt.error == StoreError::none ? StoreError::sqlite : stmt.error};
        row = managed_row(stmt);
    }
    return {std::move(row), db.exec("COMMIT;")};
}
}

std::optional<PasswordHash> hash_password(std::string_view password, const common::RandomSource& random,
                                          AuthMetrics* metrics) {
    std::array<unsigned char, PasswordHash::salt_size> salt_bytes{};
    if (!random(salt_bytes)) return {};
    std::string salt(reinterpret_cast<const char*>(salt_bytes.data()), salt_bytes.size());
    const auto start = Stopwatch::now();
    auto hash = common::pbkdf2_sha256(password, salt, PasswordHash::default_iterations, PasswordHash::hash_size);
    if (!hash) return {};
    if (metrics) metrics->pbkdf2.observe(elapsed(start));
    return PasswordHash{std::move(salt), std::move(*hash), PasswordHash::default_iterations};
}

bool verify_password(std::string_view password, const PasswordHash& stored, AuthMetrics* metrics) {
    const auto start = Stopwatch::now();
    const auto hash = common::pbkdf2_sha256(password, stored.salt, stored.iterations,
        static_cast<int>(stored.hash.size()));
    if (!hash) return false;
    if (metrics) metrics->pbkdf2.observe(elapsed(start));
    return common::fixed_time_equal(*hash, stored.hash);
}

UserStore::UserStore(std::string path, bool existing, AuthMetrics* metrics)
    : path_(std::move(path)), existing_(existing), metrics_(metrics) {}

StoreError UserStore::initialize() const {
    Database db(path_, existing_);
    // Serialize migration with other server starts sharing the same database.
    if (const auto error = db.exec("BEGIN IMMEDIATE;"); error != StoreError::none) return error;
    if (const auto error = db.exec(R"sql(
        CREATE TABLE IF NOT EXISTS users (
            user_id TEXT PRIMARY KEY,
            username TEXT NOT NULL UNIQUE COLLATE NOCASE,
            password_salt BLOB NOT NULL,
            password_hash BLOB NOT NULL,
            hash_iterations INTEGER NOT NULL,
            created_at_utc TEXT NOT NULL,
            last_login_utc TEXT,
            management_revision INTEGER NOT NULL DEFAULT 0
        );
    )sql"); error != StoreError::none) return error;
    const auto revision = auth::has_revision(db);
    if (!revision) return revision.error;
    if (!revision.value) {
        if (const auto error = db.exec("ALTER TABLE users ADD COLUMN management_revision INTEGER NOT NULL DEFAULT 0;");
            error != StoreError::none) return error;
    }
    return db.exec("COMMIT;");
}

StoreResult<bool> UserStore::has_revision() const {
    return auth::has_revision(Database(path_, existing_));
}

StoreError UserStore::insert(const User& user, Time now) const {
    const SqliteTimer timer{metrics_, "insert"};
    return insert_user(Database(path_, existing_), user, now);
}

StoreResult<std::optional<User>> UserStore::find(std::string_view username) const {
    const SqliteTimer timer{metrics_, "select"};
    Database db(path_, existing_);
    Statement stmt(db, "SELECT user_id, username, password_salt, password_hash, hash_iterations "
                       "FROM users WHERE username=?;");
    stmt.text(1, username);
    if (stmt.step() != SQLITE_ROW) return {{}, stmt.error};
    return {User{stmt.text(0), stmt.text(1), {stmt.blob(2), stmt.blob(3), stmt.small_number(4)}}};
}

StoreError UserStore::update_login(std::string_view id, Time now) const {
    const SqliteTimer timer{metrics_, "update"};
    Database db(path_, existing_);
    Statement stmt(db, "UPDATE users SET last_login_utc=? WHERE user_id=?;");
    stmt.text(1, format_time(now));
    stmt.text(2, id);
    stmt.step();
    return stmt.error;
}

StoreResult<std::int64_t> UserStore::count() const {
    const SqliteTimer timer{metrics_, "select"};
    Database db(path_, existing_);
    Statement stmt(db, "SELECT COUNT(*) FROM users;");
    if (stmt.step() == SQLITE_ROW) return {stmt.number(0)};
    return {0, stmt.error == StoreError::none ? StoreError::sqlite : stmt.error};
}

StoreResult<std::vector<ManagedUser>> UserStore::list(std::string_view search, int limit, int offset) const {
    Database db(path_, existing_);
    Statement stmt(db, R"sql(
        SELECT user_id, username, created_at_utc, last_login_utc, management_revision
        FROM users WHERE username LIKE ? ESCAPE '\' COLLATE NOCASE
        ORDER BY username COLLATE NOCASE, user_id LIMIT ? OFFSET ?;
    )sql");
    std::string like = "%";
    for (const char ch : search) {
        if (ch == '%' || ch == '_' || ch == '\\') like += '\\';
        like += ch;
    }
    like += '%';
    stmt.text(1, like);
    stmt.number(2, limit + 1);
    stmt.number(3, offset);
    std::vector<ManagedUser> rows;
    while (stmt.step() == SQLITE_ROW) rows.push_back(managed_row(stmt));
    return {std::move(rows), stmt.error};
}

StoreResult<ManagedUser> UserStore::create(const User& user, Time now) const {
    Database db(path_, existing_);
    if (const auto error = db.exec("BEGIN IMMEDIATE;"); error != StoreError::none) return {{}, error};
    if (const auto error = insert_user(db, user, now); error != StoreError::none) return {{}, error};
    return read_and_commit(db, user.id);
}

StoreResult<ManagedUser> UserStore::update(std::string_view id, std::int64_t version, std::string_view username,
                                          const std::optional<PasswordHash>& password) const {
    Database db(path_, existing_);
    if (const auto error = db.exec("BEGIN IMMEDIATE;"); error != StoreError::none) return {{}, error};
    {
        Statement stmt(db, password
            ? "UPDATE users SET username=?1, password_salt=?4, password_hash=?5, hash_iterations=?6, "
              "management_revision=management_revision+1 WHERE user_id=?2 AND management_revision=?3;"
            : "UPDATE users SET username=?1, management_revision=management_revision+1 "
              "WHERE user_id=?2 AND management_revision=?3;");
        stmt.text(1, username);
        stmt.text(2, id);
        stmt.number(3, version);
        if (password) {
            stmt.blob(4, password->salt);
            stmt.blob(5, password->hash);
            stmt.number(6, password->iterations);
        }
        stmt.step();
        if (stmt.error != StoreError::none) return {{}, stmt.error};
        if (sqlite3_changes(db.get()) != 1) return {{}, StoreError::conflict};
    }
    return read_and_commit(db, id);
}

StoreError UserStore::remove(std::string_view id, std::int64_t version) const {
    Database db(path_, existing_);
    Statement stmt(db, "DELETE FROM users WHERE user_id=? AND management_revision=?;");
    stmt.text(1, id);
    stmt.number(2, version);
    stmt.step();
    if (stmt.error != StoreError::none) return stmt.error;
    return sqlite3_changes(db.get()) == 1 ? StoreError::none : StoreError::conflict;
}
}
