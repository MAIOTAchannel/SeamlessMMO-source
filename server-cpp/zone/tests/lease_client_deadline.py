"""Compare C# and C++ lease POST redirect handling and response time limits."""
import http.server
import os
import subprocess
import sys
import tempfile
import threading
import time

peer, reference = sys.argv[1:]
mode = "redirect"
paths = []


class Endpoint(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        paths.append(self.path)
        self.rfile.read(int(self.headers["Content-Length"]))
        if mode == "timeout":
            time.sleep(6)
            return
        self.send_response(307 if self.path != "/destination" else 400)
        self.send_header("Location", "/destination")
        self.send_header("Content-Length", "0")
        self.end_headers()


env = dict(os.environ, ZONE_OUTBOX_LEASE_ACTIVE_SECRET="fixture-active-credential",
           ZONE_OUTBOX_LEASE_RECOVERY_SECRET="fixture-recovery-credential")
with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Endpoint) as server, tempfile.TemporaryDirectory() as root:
    base = f"http://127.0.0.1:{server.server_port}"
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        for mode in ("redirect", "timeout"):
            for command in ([peer, base, "active"], ["dotnet", reference, root, "hold", base]):
                paths.clear()
                start = time.monotonic()
                result = subprocess.run(command, env=env, cwd=root, stdout=subprocess.PIPE,
                                        stderr=subprocess.PIPE, timeout=5)
                elapsed = time.monotonic() - start
                assert result.returncode != 0 and paths == ["/internal/zone-outbox-leases/acquire"], paths
                if mode == "timeout":
                    assert 1.5 < elapsed < 5, elapsed
        print("2 clients rejected redirects and honored the 2-second HTTP budget (4 cases)")
    finally:
        server.shutdown()
        thread.join()
