"""Check deterministic Guardian snapshots and restart across implementations."""
from pathlib import Path
from tempfile import TemporaryDirectory
import subprocess
import sys

peer, reference = sys.argv[1:]
with TemporaryDirectory(prefix="guardian-compare-") as root:
    first, second = (Path(root) / name for name in ("cs", "cpp"))
    seed = '{"NextSequence":2,"NextPlayerSequences":{"u😺":7},"Pending":[]}'
    for directory in (first, second):
        directory.mkdir()
        (directory / "guardian-kill-outbox.json").write_text(seed, encoding="utf-8")
    for left, right in ((first, second), (second, first)):
        subprocess.run(["dotnet", reference, left, "guardian"], check=True)
        subprocess.run([peer, right], check=True)
        data = (left / "guardian-kill-outbox.json").read_bytes()
        assert data == (right / "guardian-kill-outbox.json").read_bytes()
        print("Guardian snapshot matched:", len(data), "bytes")
