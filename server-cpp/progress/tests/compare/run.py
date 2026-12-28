"""Run from the workstation: python server-cpp/progress/tests/compare/run.py [case ...]."""
import concurrent.futures
import contextlib
import http.client
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]


def setting(name, default=""):
    return os.environ.get("PROGRESS_COMPARE_" + name, default)


CPP_BUILD = setting("CPP_BUILD", "/build/progress")
REF_BUILD = setting("REF_BUILD", "/build/progress-ref")


def command(*args, timeout=None):
    return subprocess.check_output(args, cwd=setting("WORKDIR", ROOT), text=True, encoding="utf-8", timeout=timeout).strip()


def build(*args):
    print(command("pwsh", "-NoProfile", "-File", str(ROOT / "server-cpp/tools/dev.ps1"), *args))


def launch(stack, *args):
    identity = command("docker", "run", "-d", *args)
    stack.callback(subprocess.run, ["docker", "rm", "-fv", identity], check=False)
    return identity


def wait_for(check):
    for _ in range(100):
        if check():
            return
        time.sleep(0.25)
    raise TimeoutError("Service readiness deadline")


def sql(db, statement, timeout=None):
    return command("docker", "exec", db, "psql", "-U", "postgres", "-XqAt", "-v", "ON_ERROR_STOP=1", "-c", statement, timeout=timeout)


def snapshot(db, tables, exclusions):
    values = {table: [] for table in tables}
    # One statement sees the same database snapshot for every table.
    queries = []
    for table in sorted(tables):
        expr = "to_jsonb(r)" + "".join(" - '" + k.replace("'", "''") + "'" for k in exclusions.get(table, {}))
        label = table.replace("'", "''")
        queries.append(f"SELECT json_build_array('{label}', ({expr})::text)::text FROM {table} r")
    if queries:
        output = sql(db, " UNION ALL ".join(queries))
        for line in output.splitlines():
            name, row = json.loads(line)
            values[name].append(row)
    return {name: "\n".join(sorted(rows)) for name, rows in values.items()}


def executable(native):
    return [f"{CPP_BUILD}/progress/seamless-progress"] if native else [
        "dotnet", f"{REF_BUILD}/bin/ProgressServer/debug/ProgressServer.dll"]


def load_case(name):
    case = json.loads((HERE / "cases" / (name + ".json")).read_text(encoding="utf-8"))
    env = {}
    if isinstance(case, dict):
        for key, value in case.get("serverEnv", {}).items():
            if not re.fullmatch(r"PROGRESS_[A-Z0-9_]+", key) or key in {
                    "PROGRESS_POSTGRES_CONNECTION_STRING", "PROGRESS_RUNTIME_MODE", "PROGRESS_SERVICE_SECRET"}:
                raise ValueError(f"Unsupported case environment key {key}")
            if isinstance(value, dict) and set(value) == {"fromEnv"}:
                value = os.environ[value["fromEnv"]]
            if not isinstance(value, str) or any(c in value for c in "\x00\r\n"):
                raise ValueError(f"Invalid case environment value for {key}")
            env[key] = value
        case = case["steps"]
    if setting("REWARD_PROOF") == "true":
        env["PROGRESS_ISOLATED_REWARD_PROOF_MODE"] = "true"
    if env.get("PROGRESS_ISOLATED_REWARD_PROOF_MODE", "").lower() == "true" and setting("MODE") != "IsolatedProof":
        raise ValueError("Reward proof requires IsolatedProof mode")
    return case, env


def app_runtime(runtime, env_file):
    args = list(runtime)
    if args[:1] == ["--env-file"]:
        del args[:2]
    return ["--env-file", env_file, *args] if env_file else args


def service(stack, native, env_file=None):
    side = "CPP" if native else "REF"
    name = setting(side + "_DB_NAME")
    options = ["--name", name] if name else []
    db_port = setting(side + "_DB_PORT")
    if db_port:
        options += ["-p", f"127.0.0.1:{db_port}:5432"]
    listen = setting(side + "_LISTEN", "7080")
    host = setting(side + "_PORT")
    db = launch(stack, *options, "-e", "POSTGRES_HOST_AUTH_METHOD=trust", "-p", f"127.0.0.1:{host}:{listen}", "postgres:16-alpine")
    wait_for(lambda: subprocess.run(["docker", "exec", db, "pg_isready", "-U", "postgres"],
                                    stdout=subprocess.DEVNULL).returncode == 0)
    mode = setting("MODE", "Canonical")
    if mode not in ("Canonical", "IsolatedProof"):
        raise ValueError("Unknown comparison mode")
    runtime = ["--network", "container:" + db, "-v", "seamless-cpp-build:/build",
               "-e", "PROGRESS_POSTGRES_CONNECTION_STRING=Host=127.0.0.1;Database=postgres;Username=postgres",
               "-e", f"PROGRESS_RUNTIME_MODE={mode}", "-e", "PROGRESS_SERVICE_SECRET=compare",
               "-e", f"ASPNETCORE_URLS=http://0.0.0.0:{listen}", "seamless-cpp-dev:latest"]
    if mode == "IsolatedProof":
        return start_app(stack, db, app_runtime(runtime, env_file), listen, native)
    exe = executable(native)
    def rejected(reason, code, diagnostic, *env):
        proc = subprocess.run(["docker", "run", "--rm", "--ulimit", "core=0:0",
                               *env, *runtime, "bash", "-c", '"$@"; code=$?; exit "$code"', "child", *exe], capture_output=True, text=True, timeout=25)
        ok = proc.returncode == code and diagnostic in proc.stdout + proc.stderr
        print(reason, "native" if native else "reference", proc.returncode, diagnostic if ok else proc.stderr)
        if not ok:
            raise RuntimeError(f"startup case {reason} failed")
    rejected("missing schema", 78, "ProgressStartupUnavailable")
    rejected("missing catalog", 134, "Quest catalog cannot be loaded",
             "-e", "PROGRESS_QUEST_CATALOG_PATH=/does/not/exist")
    print(command("docker", "run", "--rm", *runtime, "dotnet",
                  f"{REF_BUILD}/bin/ProgressSchemaMigration/debug/ProgressSchemaMigration.dll", "apply"))
    rejected("old schema", 78, "ProgressStartupUnavailable")
    sql(db, """UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1;
        INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256)
        VALUES(1,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','Completed',repeat('c',64),repeat('a',64),repeat('d',64));""")
    for version in range(2, 7):
        print(command("docker","run","--rm",*runtime,"dotnet",
                      f"{REF_BUILD}/bin/ProgressSchemaMigration/debug/ProgressSchemaMigration.dll",
                      "apply","--to-version",str(version)))
        if version == 3:
            sql(db, """UPDATE trade_proof.guild_cutover_state SET state='Ready',operation_id='bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb',
                source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('b',64),
                started_at='2000-01-01 UTC',ready_at='2000-01-01 UTC',updated_at='2000-01-01 UTC' WHERE id=1""")
    return start_app(stack, db, app_runtime(runtime, env_file), listen, native)


def start_app(stack, db, runtime, listen, native):
    app = launch(stack, *runtime, *executable(native))
    port = int(command("docker", "port", db, f"{listen}/tcp").rsplit(":", 1)[1])
    def listening():
        if command("docker", "inspect", "-f", "{{.State.Running}}", app) != "true":
            raise RuntimeError("App with case environment exited during startup" if "--env-file" in runtime else command("docker", "logs", app))
        try:
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1)
            conn.request("GET", "/health")
            return conn.getresponse().status == 401
        except OSError:
            return False
        finally:
            conn.close()
    wait_for(listening)
    return db, app, port, runtime, listen


def request(port, variables, step):
    def expand(s):
        return re.sub(r"\$\{(\w+)\}", lambda m: str(variables[m[1]]), s)
    def substitute(value):
        if isinstance(value, dict):
            return {k: substitute(v) for k, v in value.items()}
        if isinstance(value, list):
            return [substitute(v) for v in value]
        if isinstance(value, str):
            match = re.fullmatch(r"\$\{(\w+)\}", value)
            return variables[match[1]] if match else expand(value)
        return value
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=15)
    try:
        body = step.get("body")
        if body is not None:
            body = (expand(body) if isinstance(body, str)
                    else json.dumps(substitute(body), ensure_ascii=False)).encode()
        if "bodyHex" in step:
            body = bytes.fromhex(step["bodyHex"])
        specified = step.get("headers", {})
        omitted = {k.lower() for k, value in specified.items() if value is None}
        headers = {k: expand(v) for k, v in specified.items() if v is not None}
        if body is not None and "content-type" not in {k.lower() for k in specified}:
            headers["Content-Type"] = "application/json"
        method, path = step.get("method", "GET"), expand(step["path"])
        if omitted.intersection({"host", "accept-encoding"}):
            present = {k.lower() for k in specified}
            conn.putrequest(method, path, skip_host="host" in present, skip_accept_encoding="accept-encoding" in present)
            if "content-length" not in {k.lower() for k in headers} and (body is not None or method in ("POST", "PUT", "PATCH")):
                headers["Content-Length"] = str(len(body or b""))
            for key, value in headers.items():
                conn.putheader(key, value)
            conn.endheaders(body)
        else:
            conn.request(method, path, body, headers)
        res = conn.getresponse()
        data = res.read().decode()
        for name, path in step.get("capture", {}).items():
            value = json.loads(data)
            for key in path.split("."):
                value = value[int(key) if isinstance(value, list) else key]
            variables[name] = value
        major = ("Content-Type", "Content-Length", "Allow", "Connection", "WWW-Authenticate")
        return res.status, data, {k: res.getheader(k) for k in major}
    finally:
        conn.close()


def scalar_spans(body):
    """Locate JSON scalars without changing whitespace, escapes or key order."""
    decoder = json.JSONDecoder()
    spans = {}
    def skip(i):
        while i < len(body) and body[i] in " \t\r\n":
            i += 1
        return i
    def visit(i, path):
        i = skip(i)
        start = i
        if body[i] not in "[{":
            value, i = decoder.raw_decode(body, i)
            spans[path] = (start, i, value)
            return i
        obj = body[i] == "{"
        end = "}" if obj else "]"
        i = skip(i + 1)
        index = 0
        while body[i] != end:
            key = str(index)
            if obj:
                key, i = decoder.raw_decode(body, i)
                i = skip(i) + 1
            i = skip(visit(i, path + (key,)))
            if body[i] == end:
                break
            i = skip(i + 1)
            index += 1
        return i + 1
    json.loads(body)
    visit(0, ())
    return spans


class GeneratedValues:
    def __init__(self):
        self.maps = [{}, {}]

    def key(self, domain, value):
        if type(value) not in (str, int) or value == "":
            raise ValueError(f"Invalid generated {domain}: {value!r}")
        return domain, type(value), value

    def bind(self, domain, values, path):
        keys = [self.key(domain, value) for value in values]
        if keys[0][1] != keys[1][1]:
            raise ValueError(f"Different generated types at {path}")
        tokens = [m.get(k) for m, k in zip(self.maps, keys)]
        if tokens == [None, None]:
            token = len(self.maps[0])
            for m, k in zip(self.maps, keys):
                m[k] = token
        elif tokens[0] != tokens[1]:
            raise ValueError(f"Inconsistent generated {domain} at {path}")
        return self.maps[0][keys[0]]

    def responses(self, responses, paths):
        spans = [scalar_spans(body) for _, body, _ in responses]
        edits = [[], []]
        for path, domain in paths.items():
            locations = [s[tuple(path.split("."))] for s in spans]
            token = self.bind(domain, [v for _, _, v in locations], path)
            for side, (start, end, _) in enumerate(locations):
                edits[side].append((start, end, str(token)))
        result = []
        for (status, body, headers), changes in zip(responses, edits):
            headers = dict(headers)
            if headers["Content-Length"] is not None:
                if int(headers["Content-Length"]) != len(body.encode()):
                    raise ValueError("Invalid Content-Length")
                headers["Content-Length"] = "validated"
            for start, end, token in sorted(changes, reverse=True):
                body = body[:start] + token + body[end:]
            result.append((status, body, headers))
        return result

    def fixture_rows(self, results, paths):
        pairs = [result[1].splitlines() for result in results]
        if any(result[0] != "ok" for result in results) or len(pairs[0]) != len(pairs[1]):
            raise ValueError("Generated fixture returned different row counts or errors")
        seen = set()
        for lines in zip(*pairs):
            rows = [json.loads(line) for line in lines]
            keys = [json.dumps(row["key"], sort_keys=True) for row in rows]
            if keys[0] != keys[1] or keys[0] in seen:
                raise ValueError(f"Generated fixture keys do not match uniquely: {keys}")
            seen.add(keys[0])
            for field, domain in paths.items():
                vals = [row[field] for row in rows]
                if vals == [None, None]:
                    continue
                token = self.bind(domain, vals, field)
                for row in rows:
                    row[field] = token
            if rows[0] != rows[1]:
                raise ValueError(f"Generated fixture differs at key {keys[0]}")

    def rows(self, side, rows, columns):
        def apply(obj, path, domain):
            if obj is None:
                return
            key, *tail = path
            if not tail:
                if obj[key] is not None:
                    obj[key] = self.maps[side][self.key(domain, obj[key])]
            elif key == "*":
                for child in obj:
                    apply(child, tail, domain)
            else:
                apply(obj[key], tail, domain)
        normalized = []
        for line in rows.splitlines():
            row = json.loads(line)
            for column, domain in columns.items():
                apply(row, column.split("."), domain)
            normalized.append(json.dumps(row, sort_keys=True))
        return sorted(normalized)


def render_sql(template, variables, mapped):
    def literal(match):
        name = match[1]
        if name.startswith("generated:"):
            _, domain, token = name.split(":")
            value = next(k[2] for k, n in mapped.items() if k[0] == domain and n == int(token))
        else:
            value = variables[name]
        if value is None:
            return "NULL"
        if type(value) is bool:
            return "TRUE" if value else "FALSE"
        if type(value) is int:
            return str(value)
        if not isinstance(value, str):
            raise ValueError("SQL placeholder requires a scalar")
        return "E'" + value.replace("\\", "\\\\").replace("'", "''") + "'"

    # -c sends one SQL string directly to this run's postgres backend.
    if template.lstrip().startswith("\\"):
        raise ValueError("Fixture must be SQL, not a psql command")
    return re.sub(r"\$\{(\w+|generated:\w+:\d+)\}", literal, template)


def fixture(db, template, variables, mapped, expected_error, bounded=False):
    statement = render_sql(template, variables, mapped)
    if not statement.strip() or statement.lstrip().startswith("\\"):
        raise ValueError("Expected SQL fixture statement")
    options = ["-e", "PGOPTIONS=-c statement_timeout=8000"] if bounded else []
    proc = subprocess.run(["docker", "exec", *options, db, "psql", "-XAt", "-U", "postgres",
                           "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=verbose", "-c", statement],
                          capture_output=True, text=True, encoding="utf-8", timeout=12 if bounded else None)
    error = re.search(r"ERROR:\s+([A-Z0-9]{5}):", proc.stderr)
    if proc.returncode:
        if not error or error[1] != expected_error:
            raise RuntimeError(proc.stderr)
        return ("error", error[1])
    if expected_error:
        raise ValueError(f"Expected SQLSTATE {expected_error}")
    return ("ok", proc.stdout)


def switch(stack, service_info, native, env_file):
    db, app, _, runtime, listen = service_info
    command("docker", "stop", app)
    code = command("docker", "inspect", "-f", "{{.State.ExitCode}}", app)
    if code != "0":
        raise RuntimeError(f"Switch shutdown returned {code}")
    return start_app(stack, db, app_runtime(runtime, env_file), listen, native)


@contextlib.contextmanager
def held_lock(db, statement, finish="ROLLBACK"):
    if not statement.strip() or statement.lstrip().startswith("\\"):
        raise ValueError("Expected SQL lock statement")
    tag = "compare_lock_" + uuid.uuid4().hex
    args = ["docker", "exec", "-i", "-e", "PGAPPNAME=" + tag, db, "psql", "-XqAt",
            "-U", "postgres", "-v", "ON_ERROR_STOP=1", "-c", "BEGIN",
            "-c", "SET LOCAL statement_timeout='8s'; SET LOCAL idle_in_transaction_session_timeout='45s'",
            "-c", statement, "-c", "SELECT 1 /* lock acquired */", "-f", "-"]
    child = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    def ready():
        if child.poll() is not None:
            raise RuntimeError(child.stderr.read().decode())
        return sql(db, f"SELECT pid FROM pg_stat_activity WHERE application_name='{tag}' "
                       "AND state='idle in transaction' AND query LIKE 'SELECT 1 /* lock acquired */%'", timeout=4)
    end = "ROLLBACK"
    try:
        wait_for(ready)
        yield int(ready())
        end = finish
    finally:
        try:
            if child.poll() is None:
                _, stderr = child.communicate((end + ";\n").encode(), timeout=5)
                if child.returncode:
                    raise RuntimeError(stderr.decode(errors="replace"))
            elif end == "COMMIT":
                raise RuntimeError("Lock holder exited before COMMIT")
        finally:
            if child.poll() is None:
                try:
                    sql(db, f"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name='{tag}'",timeout=4)
                finally:
                    child.kill()
                    child.communicate(timeout=5)
            child.stdin.close()
            child.stderr.close()


def locked_requests(spec, services, variables, generated, execute, check, run_fixture):
    blocked = spec.get("blocked", [])
    if isinstance(blocked, dict):
        blocked = [blocked]
    if not blocked and not spec.get("whileHeld"):
        raise ValueError("A lock step requires HTTP requests")
    finish = spec.get("finish", "ROLLBACK").upper()
    if finish not in ("ROLLBACK", "COMMIT"):
        raise ValueError("withLock.finish must be ROLLBACK or COMMIT")
    actions = [{"blocked": step} for step in blocked] + spec.get("whileHeld", [])
    waits = sum("blocked" in step for step in actions)
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(2, waits*2)) as executor:
        batches = []
        with contextlib.ExitStack() as locks:
            holders = [locks.enter_context(held_lock(s[0], render_sql(spec["sql"], variables[i], generated.maps[i]), finish))
                       for i, s in enumerate(services)]
            for action in actions:
                if "sql" in action:
                    run_fixture(action, bounded=True)
                    continue
                if "blocked" not in action:
                    if not check(action, execute(action)):
                        raise AssertionError("HTTP responses differ while holding the DB lock")
                    continue
                step = action["blocked"]
                count = len(batches) + 1
                futures = [executor.submit(request, svc[2], var, step)
                           for svc, var in zip(services, variables)]
                batches.append((step, futures))
                for svc, future, holder in zip(services, futures, holders):
                    def waiting():
                        if future.done():
                            raise AssertionError(f"Expected request to wait for DB lock: {future.result()}")
                        statement = f"""WITH RECURSIVE chain(pid) AS (
                            SELECT {holder} UNION SELECT a.pid FROM pg_stat_activity a JOIN chain c
                            ON c.pid=ANY(pg_blocking_pids(a.pid)))
                            SELECT count(*)-1 >= {count} FROM chain"""
                        return sql(svc[0], statement, timeout=4) == "t"
                    wait_for(waiting)
            if any(f.done() for _, futures in batches for f in futures):
                raise AssertionError("A blocked request completed before release")
        for step, futures in batches:
            check(step, [future.result(timeout=15) for future in futures])


def main():
    cases = [load_case(name) for name in sys.argv[1:] or ["foundation"]]
    if setting("PREBUILT") != "1":
        build("cmake", "-S", "server-cpp", "-B", CPP_BUILD, "-G", "Ninja", "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress")
        build("cmake", "--build", CPP_BUILD, "--target", "seamless-progress", "-j", "2")
        for name in ("ProgressServer", "ProgressSchemaMigration"):
            build("dotnet", "build", f"backend/gateway/{name}/{name}.csproj", "--artifacts-path", REF_BUILD, "-v:q")
    failures = []
    with contextlib.ExitStack() as stack:
        directory = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        def environment_file(env):
            if not env:
                return None
            path = directory / uuid.uuid4().hex
            path.write_text("".join(f"{key}={value}\n" for key, value in env.items()), encoding="utf-8")
            return str(path)
        current_env = cases[0][1]
        env_file = environment_file(current_env)
        candidate_native = True
        services = [service(stack, native, env_file) for native in (False, True)]
        variables = [{}, {}]
        generated = GeneratedValues()
        def execute(step):
            responses = []
            for side, (service_info, values) in enumerate(zip(services, variables)):
                result = request(service_info[2], values, step)
                retry = step.get("retryOnce")
                if retry and result[0] == retry["status"] and result[1] == json.dumps(
                        retry["body"], ensure_ascii=True, separators=(",", ":")):
                    print("RETRY", step.get("name", step["path"]), "ref" if not side else "cpp", result[1])
                    result = request(service_info[2], values, step)
                responses.append(result)
            return responses
        def check(step, responses):
            label = step.get("name", step["path"])
            if step.get("generated"):
                try:
                    responses = generated.responses(responses, step["generated"])
                except (ValueError, KeyError) as error:
                    failures.append(label)
                    print("DIFFER", label, error, responses)
                    return False
            if responses[0] != responses[1]:
                failures.append(label)
                print("DIFFER", label, responses)
                return False
            else:
                print("MATCH", label, responses[0][0])
                return True
        def run_fixture(step, bounded=False):
            results = [fixture(s[0], step["sql"], variables[i], generated.maps[i], step.get("sqlstate"), bounded)
                       for i, s in enumerate(services)]
            if step.get("generated"):
                generated.fixture_rows(results, step["generated"])
            elif results[0] != results[1]:
                raise AssertionError(f"Fixture differs: {results}")
            print("MATCH fixture", step.get("name", ""), "generated values checked" if step.get("generated") else results[0])
        for steps, env in cases:
            if env != current_env:
                current_env = env
                env_file = environment_file(env)
                services = [switch(stack, svc, native, env_file)
                            for svc, native in zip(services, (False, candidate_native))]
            for step in steps:
                if "withLock" in step:
                    locked_requests(step["withLock"], services, variables, generated, execute, check, run_fixture)
                elif "sql" in step:
                    run_fixture(step)
                elif "switch" in step:
                    target = step["switch"]
                    if target not in ("cpp", "ref"):
                        raise ValueError("switch must be cpp or ref")
                    candidate_native = target == "cpp"
                    services = [switch(stack, services[0], False, env_file), switch(stack, services[1], candidate_native, env_file)]
                    print("Switch baseline=ref candidate=" + target)
                elif "parallel" in step:
                    with concurrent.futures.ThreadPoolExecutor() as executor:
                        for child, responses in zip(step["parallel"], executor.map(execute, step["parallel"])):
                            check(child, responses)
                else:
                    check(step, execute(step))
        for _, app, *_ in services:
            metrics = command("docker", "exec", app, "curl", "-fsS", "http://127.0.0.1:9185/metrics")
            for name in ("progress_postgres_commands_total", "progress_postgres_bytes_total",
                         "progress_postgres_duration_seconds", "progress_save_failures_total"):
                if name not in metrics:
                    failures.append(name)
                    print("MISSING metric", name)
            command("docker", "stop", app)
            exit_code = command("docker", "inspect", "-f", "{{.State.ExitCode}}", app)
            if exit_code != "0":
                failures.append("shutdown")
                print("DIFFER shutdown", exit_code)
            else:
                print("SIGTERM exit 0")
        dbs = [s[0] for s in services]
        tables = [set(sql(db, "SELECT quote_ident(schemaname)||'.'||quote_ident(tablename) FROM pg_tables "
                          "WHERE schemaname NOT IN ('pg_catalog','information_schema')").splitlines()) for db in dbs]
        exclusions = json.loads((HERE / "exclusions.json").read_text(encoding="utf-8"))
        config = setting("GENERATED_COLUMNS")
        columns = json.loads((HERE / config).read_text(encoding="utf-8")) if config else {}
        snapshots = [snapshot(db, names, exclusions) for db, names in zip(dbs, tables)]
        for table in sorted(set.union(*tables)):
            if not all(table in t for t in tables):
                failures.append(table)
                print("DIFFER missing table", table)
                continue
            values = [side[table] for side in snapshots]
            if table in columns:
                try:
                    values = [generated.rows(i, rows, columns[table]) for i, rows in enumerate(values)]
                except (ValueError, KeyError) as error:
                    print("DIFFER unmapped", table, error)
                    failures.append(table)
                    continue
            if values[0] != values[1]:
                failures.append(table)
                print("DIFFER table", table)
        print("Compared", len(set.union(*tables)), "tables")
    return int(bool(failures))


if __name__ == "__main__":
    log = setting("LOG")
    if log:
        with open(log, "w", encoding="utf-8", buffering=1) as out, contextlib.redirect_stdout(out):
            sys.exit(main())
    sys.exit(main())



