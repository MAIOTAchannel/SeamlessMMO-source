Object wire_player(const gameshared::TradePlayer& p) {
    boost::json::array stacks;
    for(const auto& s:p.stacks)
        stacks.emplace_back(Object{{"StackId",s.stack_id},{"Slot",s.slot},{"ItemId",s.item_id},{"DefinitionVersion",s.definition_version},
            {"Quantity",s.quantity},{"MaxStack",s.max_stack},{"Tradable",s.tradable}});
    return {{"UserId",p.user_id},{"Revision",p.revision},{"Gold",p.gold},{"Stacks",std::move(stacks)}};
}
Object wire_trade(const gameshared::TradeView& t) {
    auto lines=[](const std::vector<gameshared::TradeLine>& input) {
        boost::json::array out;
        for(const auto& l:input) out.emplace_back(Object{{"StackId",l.stack_id},{"Quantity",l.quantity}});
        return out;
    };
    return {{"TradeId",t.trade_id},{"State",t.state},{"Revision",t.revision},{"OfferVersion",t.offer_version},
        {"OfferHash",t.offer_hash},{"UserA",t.user_a},{"UserB",t.user_b},{"GoldA",t.gold_a},{"GoldB",t.gold_b},
        {"LinesA",lines(t.lines_a)},{"LinesB",lines(t.lines_b)},{"AcceptedA",t.accepted_a},{"AcceptedB",t.accepted_b},
        {"ExpiresAtUnixMs",t.expires_at_unix_ms}};
}
Object wire_response(const gameshared::TradeResponse& r) {
    Object out{{"Outcome",r.outcome},{"Recorded",r.recorded},{"CommandEpoch",r.command_epoch},{"NextSequence",r.next_sequence},
        {"Trade",nullptr},{"Player",nullptr},{"Message",r.message},{"NotificationEventId",r.notification_event_id}};
    if(r.trade) out["Trade"]=wire_trade(*r.trade);
    if(r.player) out["Player"]=wire_player(*r.player);
    return out;
}
