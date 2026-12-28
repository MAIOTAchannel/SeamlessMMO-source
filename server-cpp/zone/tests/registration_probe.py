"""Exercise transport failure, stale registration and remote drain against the native host."""
import argparse
import http.server
import json
import socket
import struct
import subprocess
import threading


def frame(flag, payload):
    return bytes([flag]) + struct.pack(">I", len(payload)) + payload


def free_port(kind):
    with socket.socket(type=kind) as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class Manager(http.server.BaseHTTPRequestHandler):
    def reply(self, body, mime, code=200):
        self.send_response(code)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        self.server.polls.append(self.path)
        stop = self.path == "/api/zones/B/drain" and "B" in self.server.owners
        self.reply(json.dumps({"draining": stop}).encode(), "application/json")

    def do_POST(self):
        self.rfile.read(int(self.headers.get("Content-Length", "0")))
        if self.path.endswith("/Register"):
            self.server.registers += 1
            name = bytes([64 + self.server.registers])
            # RegisterReply { success: true, zone_id: name, zone_generation: registers }
            message = b"\x08\x01\x12\x01" + name + b"\x18" + bytes([self.server.registers])
        elif self.path.endswith("/UpdateStatus"):
            self.server.owners.append(self.headers.get("zone-id"))
            if len(self.server.owners) == 1:
                self.reply(b"", "application/octet-stream", 503)
                return
            # Second status invalidates A. Third status confirms B.
            message = b"" if len(self.server.owners) == 2 else b"\x08\x01"
        else:
            self.reply(b"", "application/octet-stream", 404)
            return
        self.reply(frame(0, message) + frame(128, b"grpc-status: 0\r\n"), "application/grpc-web+proto")


def main(command, pack, bind, advertise):
    with http.server.HTTPServer((bind, 0), Manager) as server:
        server.registers, server.owners, server.polls = 0, [], []
        thread = threading.Thread(target=server.serve_forever)
        thread.start()
        try:
            subprocess.run([*command, "-worldPack", pack, "-zoneName", "StarterTown", "-zonePort",
                            str(free_port(socket.SOCK_DGRAM)), "-metricsPort", str(free_port(socket.SOCK_STREAM)),
                            "-zoneManagerAddress", f"http://{advertise}:{server.server_port}"],
                           timeout=55, check=True)
        finally:
            server.shutdown()
            thread.join()
        assert server.registers == 2, server.registers
        assert server.owners == ["A", "A", "B"], server.owners
        assert all(f"/api/zones/{name}/drain" in server.polls for name in ("A", "B")), server.polls
        print("Register x2, status A/503 -> A/rejected -> B/accepted, B drain -> exit 0")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--advertise", default="127.0.0.1")
    parser.add_argument("--pack", required=True)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    main(args.command, args.pack, args.bind, args.advertise)
