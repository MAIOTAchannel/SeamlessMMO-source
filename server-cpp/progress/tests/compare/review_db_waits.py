"""Run with Python on the Docker host. Services run in the dev image in the test DB network namespace.
Arguments: disposable DB container name, seamless-progress path, ProgressServer.dll path.
The DB must be dedicated to this run, initialized with trust, and allow >=150 connections and publish container port 5186 to host loopback.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import http.client
import json
import subprocess
import time


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("db")
parser.add_argument("native")
parser.add_argument("reference")
parser.add_argument("--only", choices=["all", "defaults", "limit", "cancel"], default="all")
args = parser.parse_args()
if not args.db.startswith("progress-review-test-"):
    parser.error("expected a dedicated progress-review-test- PostgreSQL container")
port = int(subprocess.check_output(["docker", "port", args.db, "5186/tcp"], text=True).strip().rsplit(":",1)[1])
auth = {"X-Progress-Secret": "compare", "Content-Type": "application/json"}
psql = ["docker", "exec", "-i", args.db, "psql", "-XqAt", "-U", "postgres", "-v", "ON_ERROR_STOP=1"]


def sql(statement):
    return subprocess.check_output(psql + ["-c", statement], text=True, timeout=10).strip()


def until(predicate, seconds=12):
    limit = time.monotonic() + seconds
    while time.monotonic() < limit:
        if predicate():
            return
        time.sleep(0.05)
    raise AssertionError("condition did not become true")


def request(user, operation="GetPlayer", timeout=50):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=timeout)
    try:
        conn.request("POST", "/api/progress/command",
                     json.dumps({"UserId": user, "SessionEpoch": 1, "Command": {"Operation": operation}}), auth)
        reply = conn.getresponse()
        assert reply.status == 200, reply.status
        return json.loads(reply.read())
    finally:
        conn.close()


def running(container):
    return subprocess.check_output(["docker", "inspect", "-f", "{{.State.Running}}", container],
                                   text=True).strip() == "true"


@contextmanager
def server(command, settings):
    service = args.db + "-app"
    cmd = ["docker", "run", "-d", "--name", service, "--network", "container:" + args.db,
           "-v", "seamless-cpp-build:/build", "-e", "PROGRESS_RUNTIME_MODE=IsolatedProof",
           "-e", "PROGRESS_SERVICE_SECRET=compare",
           "-e", "PROGRESS_POSTGRES_CONNECTION_STRING=Host=127.0.0.1;Username=postgres;Database=postgres;" + settings,
           "-e", "ASPNETCORE_URLS=http://0.0.0.0:5186", "seamless-cpp-dev:latest", *command]
    container = subprocess.check_output(cmd, text=True).strip()
    try:
        def ready():
            assert running(container), "server exited during startup"
            try:
                conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1)
                conn.request("GET", "/health", headers=auth)
                return conn.getresponse().status == 200
            except OSError:
                return False
            finally:
                conn.close()
        until(ready, 25)
        yield container
    except BaseException:
        subprocess.run(["docker", "logs", "--tail", "10", container])
        raise
    finally:
        if running(container):
            subprocess.run(["docker", "stop", "-t", "40", container], check=True, stdout=subprocess.DEVNULL)
        subprocess.run(["docker", "rm", container], check=True, stdout=subprocess.DEVNULL)


@contextmanager
def held(statement):
    with subprocess.Popen(psql, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as proc:
        try:
            proc.stdin.write("BEGIN; " + statement + "; SELECT 'locked';\n")
            proc.stdin.flush()
            while True:
                line = proc.stdout.readline()
                if line.strip() == "locked":
                    break
                assert line, "lock fixture exited"
            yield
        finally:
            proc.stdin.close()
            proc.wait(timeout=8)


def waiting():
    return int(sql("SELECT count(*) FROM pg_stat_activity WHERE datname='postgres' AND wait_event_type='Lock'"))


def user_lock(user):
    return "SELECT pg_advisory_xact_lock(hashtextextended('trade-user:" + user + "',0))"


def timing(label, seconds, operation):
    start = time.monotonic()
    reply = operation()
    elapsed = time.monotonic() - start
    print(f"{label}: {elapsed:.2f}s {reply['Outcome']}", flush=True)
    assert seconds - 0.3 <= elapsed < seconds + 3 and reply["Outcome"] == "Unavailable"


def session_failures(container):
    metrics = subprocess.check_output(["docker", "exec", container, "curl", "-fsS",
                                       "http://127.0.0.1:9185/metrics"], text=True)
    key = 'progress_save_failures_total{operation="session_registration"} '
    return float(next(line[len(key):] for line in metrics.splitlines() if line.startswith(key)))


def disconnected_request():
    conn = http.client.HTTPConnection("127.0.0.1", port)
    conn.request("POST", "/api/progress/session", json.dumps({
        "UserId": "aborted-user", "SessionId": "aborted-registration"}), auth)
    until(lambda: waiting() == 1)
    conn.close()
    until(lambda: waiting() == 0, 4)


def register_shutdown_user():
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=50)
    try:
        conn.request("POST", "/api/progress/session", json.dumps({
            "UserId": "shutdown-user", "SessionId": "shutdown-session"}), auth)
        return conn.getresponse().read()
    finally:
        conn.close()


def check(command, name):
    print(name, flush=True)
    if args.only in ("defaults", "all"):
        with server(command, "Maximum Pool Size=1"):
            with held(user_lock("alpha")), ThreadPoolExecutor(1) as workers:
                start = time.monotonic()
                slow = workers.submit(request, "alpha")
                until(lambda: waiting() == 1)
                timing("default pool", 15, lambda: request("beta"))
                assert slow.result()["Outcome"] == "Unavailable"
                elapsed = time.monotonic() - start
                assert 29.7 <= elapsed < 34, elapsed
                print(f"default command: {elapsed:.2f}s Unavailable", flush=True)
        if args.only == "defaults":
            return
    if args.only == "all":
        with server(command, "Maximum Pool Size=1;Timeout=1;Command Timeout=3"):
            with held(user_lock("alpha")), ThreadPoolExecutor(1) as workers:
                slow = workers.submit(request, "alpha")
                until(lambda: waiting() == 1)
                timing("pool", 1, lambda: request("beta"))
                assert slow.result()["Outcome"] == "Unavailable"
            with held(user_lock("alpha")):
                timing("command", 3, lambda: request("alpha"))
    with server(command, "Maximum Pool Size=150;Command Timeout=0") as container:
        failures = session_failures(container)
        with held(user_lock("aborted-user")):
            disconnected_request()
        assert sql("SELECT count(*) FROM trade_proof.player_root WHERE user_id='aborted-user'") == "0"
        assert session_failures(container) == failures
        print("client disconnect: SQL waiter removed; no registration or save failure", flush=True)
        with ThreadPoolExecutor(4) as workers:
            with held("SELECT pg_advisory_xact_lock(hashtextextended('trade-user:held' || i, 0)) "
                      "FROM generate_series(0,3) AS i"):
                futures = [workers.submit(request, "held" + str(i)) for i in range(4)]
                until(lambda: waiting() == 4)
                assert request("beta", timeout=3)["Outcome"] == "Ok"
                assert waiting() == 4
            assert all(f.result()["Outcome"] == "SessionExpired" for f in futures)
        print("four user locks still held while a fifth user completed", flush=True)
        if args.only != "cancel":
            with ThreadPoolExecutor(128) as workers:
                with held("LOCK TABLE trade_proof.service_state IN ACCESS EXCLUSIVE MODE"):
                    futures = [workers.submit(request, "user" + str(i)) for i in range(128)]
                    until(lambda: waiting() == 128, 20)
                    start = time.monotonic()
                    overflow = request("overflow")
                    elapsed = time.monotonic() - start
                    assert overflow["Outcome"] == "Busy" and 2.7 <= elapsed < 6, (overflow, elapsed)
                    assert waiting() == 128
                    print(f"128 PostgreSQL waiters; 129th Busy after {elapsed:.2f}s", flush=True)
                assert all(f.result()["Outcome"] == "SessionExpired" for f in futures)
        if args.only == "limit":
            return
        with held(user_lock("shutdown-user")), ThreadPoolExecutor(1) as workers:
            future = workers.submit(register_shutdown_user)
            until(lambda: waiting() == 1)
            start = time.monotonic()
            subprocess.run(["docker", "kill", "--signal", "TERM", container], check=True, stdout=subprocess.DEVNULL)
            assert subprocess.check_output(["docker", "wait", container], text=True, timeout=43).strip() == "0"
            until(lambda: waiting() == 0, 4)
            print(f"SIGTERM during SQL wait: exit 0 after {time.monotonic()-start:.2f}s; DB wait cleared", flush=True)
            try:
                future.result()
            except (OSError, http.client.HTTPException):
                pass
    assert sql("SELECT count(*) FROM trade_proof.session_registration WHERE user_id='shutdown-user'") == "0"
    assert sql("SELECT count(*) FROM trade_proof.player_root WHERE user_id='shutdown-user'") == "0"


assert sql("SELECT to_regnamespace('trade_proof') IS NULL") == "t", "expected an empty test DB"
commands = [["dotnet", args.reference], [args.native]]
with server(commands[0], ""):
    sql("INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES ('alpha',1),('beta',1); "
        "INSERT INTO trade_proof.wallet VALUES ('alpha',100),('beta',100); "
        "INSERT INTO trade_proof.trade(trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at) "
        "VALUES('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','alpha','beta','Open',0,0,'test',0,0,'2099-02-03 04:05:06.789123+09'); "
        "UPDATE trade_proof.player_root SET active_trade_id='aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'; "
        "ALTER ROLE postgres SET DateStyle='SQL, DMY'; ALTER ROLE postgres SET timezone='Asia/Kathmandu';")
reference = None
for command in commands:
    with server(command, ""):
        reply = request("alpha", "GetActiveTrade")
        assert reply["Outcome"] == "Ok", reply
        stamp = reply["Trade"]["ExpiresAtUnixMs"]
        assert str(stamp) == sql("SELECT floor(extract(epoch FROM expires_at)*1000)::bigint FROM trade_proof.trade")
        if reference is not None:
            assert reply == reference
        reference = reply
        print(f"SQL, DMY; Asia/Kathmandu: {stamp}", flush=True)
    check(command, command[0])
