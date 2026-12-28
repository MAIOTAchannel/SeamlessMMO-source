#pragma once
#include "ports.hpp"

namespace seamless::gateway {

// GatewayServer.cs:5975-5995. Called once per row of the ordered global topology snapshot.
void ensure_recovery_connection(Ports &, std::string_view manager, std::string_view name,
                                const Endpoint &);
}
