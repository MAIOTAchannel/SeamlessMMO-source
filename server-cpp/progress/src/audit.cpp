#include <seamless/progress/audit.hpp>
#include <boost/json/array.hpp>
namespace seamless::progress {
std::vector<ItemAcquisition> positive_changes(const ItemTotals& before,const ItemTotals& after) {
    std::vector<ItemAcquisition> result;
    for(const auto& [key,quantity]:after){
        auto it=before.find(key);auto previous=it==before.end()?0:it->second;
        if(quantity>previous)result.push_back({key.first,key.second,quantity-previous});
    }
    return result;
}
namespace {
void emit(const std::string& user,std::string operation,const char* trigger,std::int64_t revision,
          boost::json::object extra,const std::vector<ItemAcquisition>& items,const common::LogSink& sink) {
    if(items.empty())return;
    common::StructuredEvent event;
    event.source="progress";event.server_id=common::resolve_server_id("progress",{"POD_NAME"});
    event.event="Inventory.ItemAcquired";event.outcome="committed";event.player_id=user;event.operation_id=std::move(operation);
    event.extra={{"trigger",trigger},{"progressRevision",revision}};
    for(auto& pair:extra)event.extra.emplace(pair.key(),pair.value());
    boost::json::array list;
    for(auto& item:items)list.emplace_back(boost::json::object{{"itemId",item.item_id},{"definitionVersion",item.version},{"quantity",item.quantity}});
    event.extra.emplace("items",std::move(list));common::write_event(event,sink);
}
}
void audit_command(const std::string& user,std::int64_t epoch,std::int64_t seq,std::int64_t revision,
                   const ItemTotals& before,const ItemTotals& after,const common::LogSink& sink) noexcept {
    try{emit(user,std::to_string(epoch)+":"+std::to_string(seq),"normal_command",revision,
             {{"commandEpoch",epoch},{"commandSequence",seq}},positive_changes(before,after),sink);}catch(...) {}
}
void audit_event(const std::string& user,const std::string& id,std::int64_t seq,std::int64_t revision,
                 const std::vector<ItemAcquisition>& items,const common::LogSink& sink) noexcept {
    try{emit(user,id,"server_event",revision,{{"eventSequence",seq}},items,sink);}catch(...) {}
}
}
