#pragma once
#include <seamless/common/log.hpp>
#include <cstdint>
#include <map>
namespace seamless::progress {
using ItemTotals=std::map<std::pair<std::string,int>,std::int64_t>;
struct ItemAcquisition {std::string item_id; int version; std::int64_t quantity;};
std::vector<ItemAcquisition> positive_changes(const ItemTotals& before,const ItemTotals& after);
void audit_command(const std::string& user,std::int64_t epoch,std::int64_t sequence,std::int64_t revision,
                   const ItemTotals& before,const ItemTotals& after,const common::LogSink& sink={}) noexcept;
void audit_event(const std::string& user,const std::string& event_id,std::int64_t sequence,std::int64_t revision,
                 const std::vector<ItemAcquisition>& items,const common::LogSink& sink={}) noexcept;
}
