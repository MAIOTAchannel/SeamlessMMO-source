#!/usr/bin/env python3
"""Fail when a tracked scene or prefab carries a non-development gatewayConnectionKey.

Needs neither Unity nor a license. The development value is read from the
DevConnectionKey constant in NetworkEndpointConfig.cs, so it is not duplicated here.
Mirrors PublicConnectionKeyScanTests.FindViolations: a direct
`gatewayConnectionKey: value` line, and a prefab override
(`propertyPath: gatewayConnectionKey` followed by `value: ...`).
Output names files and line numbers only. Key values are never printed.

A file that is still a Git LFS pointer cannot be inspected, so it is an error, not a pass:
fetch scene and prefab objects first (git lfs pull --include="*.unity,*.prefab").

Usage:
  check_connection_key.py                 scan files tracked by git (repository root = cwd)
  check_connection_key.py --root <dir>    scan every .unity/.prefab under <dir> instead
                                          (for checking the scanner against a scratch copy)
"""
import argparse
import os
import re
import subprocess
import sys

CONFIG = "unity/Assets/_Shared/Scripts/NetworkEndpointConfig.cs"
DEV_KEY_DECLARATION = re.compile(r'\bconst\s+string\s+DevConnectionKey\s*=\s*"((?:[^"\\]|\\.)*)"\s*;')
KEY_LINE = re.compile(r"^\s*gatewayConnectionKey:\s*(.*?)\s*$")
OVERRIDE_PATH_LINE = re.compile(r"^\s*(?:-\s*)?propertyPath:\s*gatewayConnectionKey\s*$")
OVERRIDE_VALUE_LINE = re.compile(r"^\s*value:\s*(.*?)\s*$")
LFS_POINTER_PREFIX = "version https://git-lfs.github.com/spec/"
EXTENSIONS = (".unity", ".prefab")


def read_text(path):
    """Decode like File.ReadAllText: honour a UTF-16 or UTF-8 byte order mark, else UTF-8."""
    with open(path, "rb") as handle:
        data = handle.read()
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        return data.decode("utf-16", errors="replace")
    return data.decode("utf-8-sig", errors="replace")


def read_dev_key(config_path):
    try:
        found = DEV_KEY_DECLARATION.findall(read_text(config_path))
    except OSError as error:
        raise SystemExit("error: could not open %s (%s)" % (config_path, type(error).__name__))
    if len(found) != 1 or not found[0] or "\\" in found[0]:
        raise SystemExit("error: could not read exactly one plain DevConnectionKey constant from " + config_path)
    return found[0]


def find_violations(content, dev_key):
    """Return the 1-based line numbers whose key value is neither empty nor the development value."""
    lines = content.replace("\r\n", "\n").split("\n")
    result = []
    for index, line in enumerate(lines):
        value_line = index
        match = KEY_LINE.match(line)
        if not match:
            if not OVERRIDE_PATH_LINE.match(line) or index + 1 >= len(lines):
                continue
            match = OVERRIDE_VALUE_LINE.match(lines[index + 1])
            if not match:
                continue
            value_line = index + 1
        value = match.group(1).strip().strip("\"'")
        if value and value != dev_key:
            result.append(value_line + 1)
    return result


def tracked_files():
    # :(icase) so that Foo.PREFAB or Bar.Unity is listed too, as the EditMode test does (OrdinalIgnoreCase).
    output = subprocess.run(["git", "ls-files", "-z", "--", ":(icase)*.unity", ":(icase)*.prefab"],
                            check=True, capture_output=True).stdout
    return [name for name in output.decode("utf-8").split("\0") if name]


def files_under(root):
    found = []
    for directory, _, names in os.walk(root):
        for name in names:
            if name.lower().endswith(EXTENSIONS):
                found.append(os.path.join(directory, name))
    return sorted(found)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", help="scan this directory instead of the files tracked by git")
    parser.add_argument("--config", default=CONFIG, help="path to NetworkEndpointConfig.cs")
    arguments = parser.parse_args()

    dev_key = read_dev_key(arguments.config)
    files = files_under(arguments.root) if arguments.root else tracked_files()
    if not files:
        raise SystemExit("error: no .unity or .prefab file to scan")

    violations, pointers, unreadable, scanned = [], [], [], 0
    for path in files:
        try:
            content = read_text(path)
        except OSError as error:
            unreadable.append("%s (%s)" % (path.replace("\\", "/"), type(error).__name__))
            continue
        if content.startswith(LFS_POINTER_PREFIX):
            pointers.append(path)
            continue
        scanned += 1
        violations.extend("%s:%d" % (path.replace("\\", "/"), line) for line in find_violations(content, dev_key))

    print("scanned %d scene/prefab file(s)" % scanned)
    failed = False
    if pointers:
        failed = True
        print("error: not inspected because the content is a Git LFS pointer (fetch it first):")
        for path in pointers:
            print("  " + path.replace("\\", "/"))
    if unreadable:
        failed = True
        print("error: could not be read:")
        for entry in unreadable:
            print("  " + entry)
    if violations:
        failed = True
        print("error: non-development gatewayConnectionKey found (values are not shown):")
        for entry in violations:
            print("  " + entry)
    if failed:
        return 1
    print("ok: every gatewayConnectionKey is empty or the development value")
    return 0


if __name__ == "__main__":
    sys.exit(main())
