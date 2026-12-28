"""Run against disposable Redis only. Arguments are its container IP and both ZoneManager binaries."""
import http.client
import json
import os
import pathlib
import secrets
import select
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request
import uuid

host, cs_manager, cpp_manager, lease_peer, cs_reference, journal_peer = sys.argv[1:]
root = pathlib.Path(tempfile.mkdtemp(dir="/build/zone-persist", prefix="leases-"))
# Keep executable inodes stable while other targets are being relinked in the shared build.
lease_peer = shutil.copy2(lease_peer, root / "lease_client_peer")
journal_peer = shutil.copy2(journal_peer, root / "outbox_journal_peer")
base = "http://127.0.0.1:17622"
for label, command in [("C#", ["dotnet", cs_manager]), ("C++", [cpp_manager])]:
    prefix = "persistence-test-" + uuid.uuid4().hex
    env = dict(os.environ, ZONEMANAGER_GRPC_PORT="17622", ZONE_REGISTRY_STORE="redis",
               ZONE_REGISTRY_PREFIX=prefix, ZONE_REGISTRY_REDIS_CONNECTION=host + ":6379")
    for role in ["ACTIVE", "RECOVERY", "VALIDATOR"]:
        env["ZONE_OUTBOX_LEASE_" + role + "_SECRET"] = secrets.token_hex(24)

    def redis(*args):
        args = [x.encode() for x in args]
        wire = b"*%d\r\n" % len(args) + b"".join(b"$%d\r\n" % len(x) + x + b"\r\n" for x in args)
        with socket.create_connection((host, 6379), timeout=2) as conn:
            conn.sendall(wire)
            assert conn.recv(1024).startswith(b":")

    def live(enabled):
        key = prefix + ":{zone-registry}:zones"
        if enabled:
            redis("HSET", key, "試験-zone", json.dumps({"e": int(time.time()*1000)+120000, "g": 1}))
        else:
            redis("HDEL", key, "試験-zone")

    def cpp(op, expected=0, *args):
        run = subprocess.run([lease_peer, base, op, *args], env=env, capture_output=True, text=True, timeout=45)
        assert run.returncode == expected, (label, op, run.returncode, run.stderr)
        if expected == 1:
            assert "outbox lease acquisition failed" in run.stderr, run.stderr

    with open(root / (label + ".log"), "w") as log:
        server = subprocess.Popen(command, env=env, stdout=log, stderr=log)
        try:
            for attempt in range(100):
                try:
                    with urllib.request.urlopen(base, timeout=1): break
                except OSError:
                    assert server.poll() is None, (root, label, server.returncode)
                    time.sleep(.1)
            else: raise RuntimeError("ZoneManager startup timeout")
            live(True)
            cpp("bad", 1)
            cpp("renew")
            for point, count in [("before-fence", 0), ("after-fence", 1)]:
                live(True)
                dest = root / (label + "-" + point)
                dest.mkdir()
                old = subprocess.Popen(["dotnet", cs_reference, str(dest), point, base], env=env,
                                       stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
                try:
                    assert select.select([old.stdout], [], [], 10)[0], "reference did not reach fence"
                    ready = old.stdout.readline().strip()
                    assert ready == "ready", (ready, old.stderr.read() if old.poll() is not None else "")
                    cpp("active", 1)
                    live(False)
                    cpp("recovery")
                    proof=json.loads((dest/"old-proof.json").read_text())
                    fields=dict(HolderId=proof["HolderId"], RequestId=proof["RequestId"], ZoneId="試験-zone",
                                RuntimeGeneration=1, UserId="試験-user", SessionEpoch=1,
                                PlacementId="11111111-1111-4111-8111-111111111111", Mode="Active")
                    headers={"Content-Type":"application/json","X-Zone-Outbox-Lease-Credential":env["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"]}
                    for op, params, outcome in [("check",dict(FencingToken=str(proof["FencingToken"]),ExpiresUnixMilliseconds=proof["ExpiresUnixMilliseconds"]),"Invalid"),
                                                ("renew",dict(TtlMilliseconds=30000),"Fenced")]:
                        headers["X-Zone-Outbox-Fencing-Token"]=str(proof["FencingToken"])
                        req=urllib.request.Request(base+"/internal/zone-outbox-leases/"+op,json.dumps(fields|params).encode(),headers)
                        with urllib.request.urlopen(req,timeout=2) as reply: assert json.load(reply)["Outcome"]==outcome
                    out, err = old.communicate("resume\n", timeout=10)
                    assert old.returncode == 0, (point, out, err)
                    inspect = subprocess.check_output([journal_peer, str(dest), "inspect"], text=True)
                    assert f"pending={count}" in inspect and inspect.startswith("Complete"), inspect
                finally:
                    if old.poll() is None: old.kill(); old.wait()
            live(True)
            for graceful in (True,False):
                dest = root / (label + "-handover-" + str(graceful))
                dest.mkdir()
                old=subprocess.Popen(["dotnet",cs_reference,str(dest),"hold",base],env=env,stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True)
                try:
                    assert select.select([old.stdout],[],[],10)[0]
                    expiry=int(old.stdout.readline().strip())
                    cpp("open-existing", 1, str(dest))
                    if graceful: old.communicate("\n",timeout=5)
                    else:
                        old.kill(); old.wait()
                        cpp("open-existing", 1, str(dest))
                        time.sleep(max(0,expiry/1000-time.time())+.1)
                    cpp("open-existing", 0, str(dest))
                    state = subprocess.check_output([journal_peer, str(dest), "inspect"], text=True)
                    assert "sealed=True" in state and "frame=1" in state
                finally:
                    if old.poll() is None: old.kill(); old.wait()
            print(label, "passed acquire/check/renew/validate/release, bad credentials, live conflict, pre/post-flush fencing, journal open after release or TTL", flush=True)
        finally:
            server.terminate()
            try: server.wait(5)
            except subprocess.TimeoutExpired: server.kill(); server.wait()

