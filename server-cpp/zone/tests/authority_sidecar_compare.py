import hashlib
import pathlib
import struct
import subprocess
import sys
import tempfile

peer, reference = sys.argv[1:]
root = pathlib.Path(tempfile.mkdtemp(prefix="side-compare-", dir="/build/zone-persist"))
cs = ["dotnet", reference]
cpp = [peer]


def run(tool, path, op, *extra, check=True):
    path.mkdir(exist_ok=True)
    return subprocess.run([*tool, str(path), "side-" + op, *map(str, extra)],
                          capture_output=True, text=True, check=check)


def state(path):
    actual = run(cpp, path, "inspect").stdout.strip()
    expected = run(cs, path, "inspect").stdout.strip()
    assert actual == expected, (actual, expected)
    return actual


a, b = root / "cs", root / "cpp"
run(cs, a, "create")
run(cpp, b, "create")
filename = next(a.glob("*.lifecycle")).name
get = lambda p: (p / filename).read_bytes()
assert get(a) == get(b)
assert state(a) == state(b) == "Valid 2"
data = get(a)
run(cs, b, "next")
run(cpp, a, "next")
assert get(a) == get(b) and state(a) == state(b) == "Valid 3"
print("byte-identical sidecars and bidirectional continuation:", len(data), "bytes")
for n in range(1, 13):
    path = root / str(n)
    assert run(cpp, path, "create", n, check=False).returncode == 70
    expected = "RecoveryRequired 0" if n < 5 else ("Valid 1" if n < 11 else "Valid 2")
    assert state(path) == expected
print("12 sidecar write/fsync process-exit boundaries matched")
slot = len(data)//2
for pos, expected in [(0, "HardCorruption 0"), (slot-1,"Valid 2"), (slot,"HardCorruption 0"), (2*slot-1,"Valid 1")]:
    path=root/("flip-"+str(pos))
    path.mkdir()
    altered=bytearray(data)
    altered[pos]^=1
    (path/filename).write_bytes(altered)
    assert state(path)==expected
print("4 committed-header / torn-footer corruption cases matched")

for change, value in [("length", 2**31-1), ("generation", 2**63-1)]:
    path = root / ("overflow-" + change)
    path.mkdir()
    altered = bytearray(data)
    footer = len(data) - 132
    struct.pack_into(">I" if change == "length" else ">q", altered,
                     footer + (16 if change == "length" else 24), value)
    altered[footer+100:] = hashlib.sha256(altered[footer:footer+100]).digest()
    (path / filename).write_bytes(altered)
    assert state(path) == "HardCorruption 0"
print("2 authenticated footer length/generation errors matched")
