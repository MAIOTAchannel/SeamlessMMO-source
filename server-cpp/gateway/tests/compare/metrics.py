"""Compare Gateway-owned Prometheus families in two startup scrapes."""
import difflib
import pathlib
import sys

# Families only the C++ gateway exposes. They have no C# counterpart to compare with.
NATIVE_ONLY = ("gateway_litenetlib_receive_backpressure_drops",)

def contract(path):
    lines = []
    for line in pathlib.Path(path).read_text().splitlines():
        if any(name in line.split("{")[0].split() for name in NATIVE_ONLY):
            continue
        if line.startswith(("# TYPE gateway_", "# HELP gateway_")):
            lines.append(line)
        elif line.startswith("gateway_"):
            key, value = line.rsplit(" ", 1)
            lines.append(key if key.startswith(("gateway_loop_", "gateway_litenetlib_")) else f"{key} {float(value)}")
    if not lines:
        raise ValueError(f"No gateway metrics in {path}")
    return sorted(lines)

reference, candidate = map(contract, sys.argv[1:])
if reference != candidate:
    print("\n".join(difflib.unified_diff(reference, candidate, lineterm="")))
    sys.exit(1)
print(f"Matched {len(reference)} Gateway metadata and sample lines")
