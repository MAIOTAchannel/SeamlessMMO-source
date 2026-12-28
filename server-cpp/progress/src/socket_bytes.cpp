#include "socket_bytes.hpp"
#include <linux/tcp.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <cstddef>
namespace seamless::progress {
bool socket_bytes(int fd, SocketBytes& bytes) {
    tcp_info info{};
    socklen_t length=sizeof(info);
    if(getsockopt(fd,IPPROTO_TCP,TCP_INFO,&info,&length)!=0 ||
       length<offsetof(tcp_info,tcpi_bytes_received)+sizeof(info.tcpi_bytes_received)) return false;
    // Older kernels expose acknowledged bytes only. With newer kernels, use
    // transmitted payload bytes minus retransmissions to avoid ACK timing bias.
    auto sent = info.tcpi_bytes_acked;
    if (length >= offsetof(tcp_info, tcpi_bytes_sent) + sizeof(info.tcpi_bytes_sent) &&
        info.tcpi_bytes_sent >= info.tcpi_bytes_retrans)
        sent = info.tcpi_bytes_sent - info.tcpi_bytes_retrans;
    bytes = {info.tcpi_bytes_received, sent};
    return true;
}
}
