#pragma once
#include "transfer.hpp"

namespace seamless::gateway {
// GatewayServer.cs:329–331. The transfer query must only observe an already pending disconnect.
template<class Check> bool disconnect_owner_lost(bool recorded_loss,bool pending,Check transfer_lost) {
    return recorded_loss || (pending && transfer_lost());
}
// GatewayServer.cs:6547–6553. Return true only if ordinary retirement may run this tick.
template<class Consume> bool continue_disconnect_retirement(bool &recovery,Consume consume) {
    const auto disposition=consume();
    if(disposition==DisconnectTransferDisposition::recovery_required) recovery=true;
    return disposition==DisconnectTransferDisposition::absent;
}
}
