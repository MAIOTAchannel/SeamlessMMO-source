#!/usr/bin/env python3
"""Count unacknowledged records in a stopped or quiescent ZoneOutbox V1 copy."""

import argparse
from collections import deque
from hashlib import sha256
from io import BytesIO
from pathlib import Path
from struct import Struct
import sys

FRAME = Struct(">BBqI32s")
MAX_EVENT = 32768
HASH_SIZE = 32


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def read_exact(stream, size):
    data = stream.read(size)
    require(len(data) == size, "Incomplete record")
    return data


def integer(stream, size):
    return int.from_bytes(read_exact(stream, size), "big", signed=True)


def string(stream, maximum):
    size = integer(stream, 4)
    require(0 <= size <= maximum, "Invalid string size")
    return read_exact(stream, size).decode("utf-8")


def enqueue_identity(payload):
    stream = BytesIO(payload)
    require(integer(stream, 8) >= 0, "Invalid timestamp")
    size = integer(stream, 4)
    require(0 < size <= MAX_EVENT, "Invalid event size")
    event = read_exact(stream, size)
    require(read_exact(stream, HASH_SIZE) == sha256(event).digest() and not stream.read(1),
            "Invalid event checksum")
    fields = BytesIO(event)
    require(read_exact(fields, 5) == b"ZPEV\x01", "Unknown event format")
    require(integer(fields, 4) == 2 and integer(fields, 1) in (1, 2), "Unknown progress event")
    event_id = string(fields, 36)
    string(fields, 128)  # User ID
    integer(fields, 8)  # Session epoch
    string(fields, 36)  # Placement ID
    return event_id, integer(fields, 8)


def ack_identity(payload):
    stream = BytesIO(payload)
    result = string(stream, 36), integer(stream, 8)
    require(string(stream, 128).strip() and not stream.read(1), "Invalid ACK")
    return result


def inspect(path):
    before = path.stat()
    previous = bytes(HASH_SIZE)
    sequence = 0
    last_event = 0
    pending = deque()
    sealed = False
    with path.open("rb") as stream:
        while core := stream.read(FRAME.size):
            require(len(core) == FRAME.size, "Torn journal prefix")
            kind, version, next_sequence, length, chain = FRAME.unpack(core)
            require(version == 1 and next_sequence == sequence and chain == previous, "Invalid chain")
            require(0 <= length <= MAX_EVENT + 512, "Invalid payload size")
            prefix_hash = read_exact(stream, HASH_SIZE)
            require(sha256(core).digest() == prefix_hash, "Invalid prefix checksum")
            payload = read_exact(stream, length)
            previous = read_exact(stream, HASH_SIZE)
            require(sha256(core + prefix_hash + payload).digest() == previous, "Invalid frame checksum")
            if sequence == 0:
                require(kind == 0 and payload[:4] == b"\x00\x00\x00\x01", "Invalid header")
            elif kind == 1:
                identity = enqueue_identity(payload)
                require(not sealed and identity[1] == last_event + 1, "Invalid enqueue order")
                pending.append(identity)
                last_event = identity[1]
            elif kind == 2:
                require(pending and pending[0] == ack_identity(payload), "Invalid ACK order")
                pending.popleft()
            elif kind == 3:
                require(not sealed and len(payload) == 8 and int.from_bytes(payload, "big") == last_event,
                        "Invalid seal")
                sealed = True
            else:
                raise ValueError("Unknown frame kind")
            sequence += 1
    after = path.stat()
    require(sequence > 0 and (before.st_ino, before.st_size, before.st_mtime_ns) ==
            (after.st_ino, after.st_size, after.st_mtime_ns), "Empty or changing journal")
    return len(pending)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("roots", type=Path, nargs=4, metavar="OUTBOX_ROOT")
    args = parser.parse_args()
    require(len({root.resolve() for root in args.roots}) == 4, "Expected four distinct copied roots")
    total = 0
    for index, root in enumerate(args.roots, 1):
        require(root.is_dir() and not root.is_symlink(), f"Invalid copied root {index}")
        paths = sorted(root.glob("*.outbox"))
        count = 0
        for path in paths:
            require(path.is_file() and not path.is_symlink(), f"Unsafe journal path in root {index}")
            try:
                count += inspect(path)
            except (OSError, ValueError) as exc:
                raise ValueError(f"root {index}, journal {path.name}: {exc}") from exc
        print(f"root={index} journals={len(paths)} unacknowledged={count}")
        total += count
    print(f"total_unacknowledged={total}")
    return 1 if total else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError) as exc:
        sys.exit(str(exc))
