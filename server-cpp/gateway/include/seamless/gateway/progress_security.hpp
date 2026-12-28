#pragma once
#include <stdexcept>

namespace seamless::gateway {
// GatewaySecurityOptions.FromEnvironment reports security failures before runtime construction.
class GatewaySecurityConfigurationError final : public std::invalid_argument {
  public:
    using std::invalid_argument::invalid_argument;
};
}
