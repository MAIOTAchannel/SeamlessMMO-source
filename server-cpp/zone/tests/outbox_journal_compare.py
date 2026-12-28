"""Compare journal bytes, inspection and authorized repair against the linked C# source."""
import hashlib
import pathlib
import resource
import struct
import subprocess
import sys
import tempfile

resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
peer, reference = sys.argv[1:]
root = pathlib.Path(tempfile.mkdtemp(prefix="journal-compare-", dir="/build/zone-persist"))
cs = ["dotnet", reference]
cpp = [peer]


def run(tool, directory, action, *args, check=True):
    return subprocess.run([*tool, str(directory), action, *map(str, args)],
                          capture_output=True, text=True, check=check)


def same_state(directory):
    actual = run(cpp, directory, "inspect").stdout
    expected = run(cs, directory, "inspect").stdout
    assert actual == expected, (directory, actual, expected)
    return expected.split()[0]


def directory(name):
    path = root / name
    path.mkdir()
    return path


a, b = directory("cs"), directory("cpp")
run(cs, a, "create")
run(cpp, b, "create")
journal = next(a.glob("*.outbox"))
data = journal.read_bytes()
assert (b / journal.name).read_bytes() == data
assert same_state(a) == same_state(b) == "Complete"
run(cs, b, "recover")
print("byte-identical generation and bidirectional open:", len(data), "bytes")


def compare_repair(name, data):
    first, second = directory(name + "-cs"), directory(name + "-cpp")
    for path in first, second:
        (path / journal.name).write_bytes(data)
    status = same_state(first)
    cs_result = run(cs, first, "recover", check=False)
    cpp_result = run(cpp, second, "recover", check=False)
    assert (cs_result.returncode == 0) == (cpp_result.returncode == 0), (name, status, cpp_result.stderr)
    assert (first / journal.name).read_bytes() == (second / journal.name).read_bytes(), name
    if status == "Invalid":
        reason=cpp_result.stderr.strip()
        assert reason and reason in cs_result.stderr,(name,reason,cs_result.stderr)
    if status != "Invalid":
        assert same_state(second) == "Complete"
        assert run(cs,first,"dump").stdout == run(cpp,second,"dump").stdout
    return status


for boundary in range(1, 13):
    path = directory(f"crash-{boundary}")
    result = run(cpp, path, "create", boundary, check=False)
    assert result.returncode == 70, result
    compare_repair(f"boundary-{boundary}", (path / journal.name).read_bytes())
print("12 process-exit boundaries matched C# inspection and repair")

offsets = [0]
while offsets[-1] < len(data):
    pos = offsets[-1]
    size = struct.unpack_from(">I", data, pos + 10)[0]
    offsets.append(pos + 110 + size)
for i, (start, end) in enumerate(zip(offsets, offsets[1:])):
    for n in (1, 77, 78, end-start-1):
        status = compare_repair(f"cut-{i}-{n}", data[:start+n])
        assert status == ("Invalid" if i == 0 else "PartialTail")
    for n in (0, 10, 46, end-start-1):
        bad = bytearray(data)
        bad[start+n] ^= 1
        assert compare_repair(f"flip-{i}-{n}", bad) == "Invalid"
bad = bytearray(data)
start, end = offsets[-2:]
struct.pack_into(">q", bad, start+2, 5)
bad[start+46:start+78] = hashlib.sha256(bad[start:start+46]).digest()
bad[end-32:end] = hashlib.sha256(bad[start:end-32]).digest()
assert compare_repair("sequence-gap", bad) == "Invalid"
print("16 torn frames, 16 bit flips, 1 authenticated sequence gap matched")

lc, ln = directory("long-cs"), directory("long-cpp")
run(cs,lc,"long")
run(cpp,ln,"long")
assert (lc/journal.name).read_bytes()==(ln/journal.name).read_bytes()
assert same_state(lc)==same_state(ln)=="Complete"
run(cs,ln,"finish")
run(cpp,lc,"finish")
assert (lc/journal.name).read_bytes()==(ln/journal.name).read_bytes()
print("maximum UTF-8 enemy field and cross-language ack/seal continuation matched")



for index in range(4):
    for mode in ("short", "short-eio", "sync-eio"):
        name = f"io-{index}-{mode}"
        path = directory(name)
        result = run(cpp, path, "create", index*3+1, mode, check=False)
        damaged = (path / journal.name).read_bytes()
        if mode == "short":
            assert result.returncode == 0 and damaged == data
        else:
            assert result.returncode == 1 and "journal I/O" in result.stderr
            status = compare_repair(name + "-check", damaged)
            if mode == "short-eio":
                assert status == ("PartialTail" if index else "Invalid")
            else:
                assert status == "Complete" and damaged == data[:offsets[index+1]]
print("12 syscall injections matched: short write, short write then EIO, fsync EIO for each frame")

def frame_with(index, *, kind=None, sequence=None, payload=None, parent=None):
    start, end = offsets[index:index + 2]
    core = bytearray(data[start:start+46])
    if kind is not None:
        core[0] = kind
    if sequence is not None:
        struct.pack_into(">q", core, 2, sequence)
    if parent is not None:
        core[14:46] = parent
    if payload is None:
        payload = data[start+78:end-32]
    struct.pack_into(">I", core, 10, len(payload))
    total = bytes(core) + hashlib.sha256(core).digest() + payload
    return total + hashlib.sha256(total).digest()


header = data[78:offsets[1]-32]
ack = data[offsets[2]+78:offsets[3]-32]
cases = [
    ("header-kind", frame_with(0, kind=2)),
    ("header-version", frame_with(0, payload=bytes(4)+header[4:])),
    ("header-limit", frame_with(0, payload=header[:-1]+b"\x01")),
    ("header-sequence", frame_with(0, sequence=2)),
    ("unknown-kind", data[:offsets[2]]+frame_with(2, kind=42)),
    ("parent", data[:offsets[1]]+frame_with(1, parent=bytes(32))),
    ("cross-kind-ack", data[:offsets[2]]+frame_with(2, payload=ack[:-6]+struct.pack(">I",12)+b"UnknownEnemy")),
    ("seal-sequence", data[:offsets[3]]+frame_with(3, payload=bytes(8))),
]
for name, value in cases:
    assert compare_repair(name, value) == "Invalid"
print("8 rehashed header, chain, kind, acknowledgement and seal violations matched")

for boundary in range(1, 4):
    path = directory(f"repair-crash-{boundary}")
    (path / journal.name).write_bytes(data[:-1])
    assert run(cpp, path, "recover", boundary, check=False).returncode == 70
    recovered = (path / journal.name).read_bytes()
    assert recovered == (data[:-1] if boundary == 1 else data[:offsets[-2]])
    expected = "PartialTail" if boundary == 1 else "Complete"
    assert compare_repair(f"repair-boundary-{boundary}", recovered) == expected
print("3 repair truncate/fsync process-exit boundaries matched")
