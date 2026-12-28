#pragma once
#include <cstdint>
namespace seamless::progress {
struct SocketBytes { std::uint64_t received, sent; };
bool socket_bytes(int fd, SocketBytes& bytes);
}
