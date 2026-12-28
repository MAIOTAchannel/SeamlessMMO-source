#pragma once
#include <seamless/progress/routes.hpp>
#include <seamless/progress/player_store.hpp>

namespace seamless::progress {
// Caller holds the generation and user locks in an open transaction.
// Loads and locks the canonical asset and progress rows without committing.
boost::json::object normal_load_snapshot(PGconn*, Services&, const std::string& user, bool lock_rows = true);
boost::json::object normal_load_assets(PGconn*, Services&, const std::string& user, bool lock_rows = true);
bool normal_valid_progress(const PlayerProgress&,const Catalogs&);
}
