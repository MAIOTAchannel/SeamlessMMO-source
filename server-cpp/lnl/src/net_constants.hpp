#pragma once
#include <array>
#include <cstddef>
namespace seamless::lnl::port::constants {
// NetConstants.cs:43-122
inline constexpr unsigned window = 64, socket_buffer = 1024 * 1024, socket_ttl = 255;
inline constexpr unsigned header = 1, channeled_header = 4, fragment_header = 6;
inline constexpr unsigned fragmented_header = channeled_header + fragment_header;
inline constexpr unsigned max_sequence = 32768, half_sequence = max_sequence / 2;
inline constexpr unsigned protocol_id = 13, udp_header = 68, channel_types = 4;
inline constexpr unsigned fragmented_channels = 2, max_fragments_in_window = window / 2;
inline constexpr std::array mtu{1024u, 1232u-udp_header, 1460u-udp_header,
                                1472u-udp_header,1492u-udp_header,1500u-udp_header};
inline constexpr unsigned initial_mtu = mtu.front(), max_packet = mtu.back();
inline constexpr unsigned max_unreliable = max_packet - header, connection_numbers = 4;
}
