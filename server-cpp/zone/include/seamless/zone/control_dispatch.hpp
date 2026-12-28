#pragma once
#include <seamless/zone/gateway_session.hpp>
namespace seamless::zone {
void handle_control(GatewaySession& sessions, const lnl::Event& event);
}
