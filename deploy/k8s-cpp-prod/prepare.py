#!/usr/bin/env python3
"""Generate digest-pinned, field-scoped Kubernetes cutover patches offline."""

import argparse
import copy
import json
import re
from pathlib import Path
from tempfile import NamedTemporaryFile

import yaml

SERVICES = ("progress", "auth", "zonemanager", "gateway")
REPO = "ghcr.io/maiotachannel/seamless-"
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
POD = "/spec/template/spec"


def digest(value):
    if not isinstance(value, str) or not DIGEST.fullmatch(value):
        raise ValueError(f"Invalid OCI digest: {value}")
    return value


def read_documents(path):
    for doc in yaml.safe_load_all(path.read_text(encoding="utf-8-sig")):
        if doc:
            yield from doc["items"] if doc["kind"] == "List" else [doc]


def deployments(path):
    result = {}
    for doc in read_documents(path):
        name = doc.get("metadata", {}).get("name")
        if doc["kind"] == "Deployment" and name in SERVICES:
            if name in result or doc["metadata"].get("namespace", "default") != "default":
                raise ValueError(f"Duplicate or unexpected namespace: {name}")
            result[name] = doc
    if result.keys() != set(SERVICES):
        raise ValueError("Expected exactly the four backend Deployments")
    return result


def pin(args):
    overlay = yaml.safe_load(args.overlay.read_text(encoding="utf-8"))
    for name in SERVICES:
        info = json.loads((args.build / f"{name}-build.json").read_text(encoding="utf-8-sig"))
        value = digest(info["containerimage.digest"])
        entry = next(x for x in overlay["images"] if x["newName"] == f"{REPO}cpp-{name}")
        entry.pop("newTag", None)
        entry["digest"] = value
        print(f"{entry['newName']}@{value}")
    payload = yaml.safe_dump(overlay, sort_keys=False)
    with NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n", dir=args.overlay.parent,
                            prefix=f".{args.overlay.name}.", delete=False) as file:
        staging = Path(file.name)
        file.write(payload)
    try:
        staging.chmod(args.overlay.stat().st_mode)
        staging.replace(args.overlay)
    finally:
        staging.unlink(missing_ok=True)


def differences(left, right, path=""):
    if isinstance(left, dict) and isinstance(right, dict):
        for key in sorted(left.keys() | right.keys()):
            p = f"{path}/{key}"
            if key not in left or key not in right:
                yield p
            else:
                yield from differences(left[key], right[key], p)
    elif isinstance(left, list) and isinstance(right, list) and len(left) == len(right):
        for index, (a, b) in enumerate(zip(left, right)):
            yield from differences(a, b, f"{path}/{index}")
    elif left != right:
        yield path


def remove_appended_entries(path, before, after):
    if after[:len(before)] != before:
        raise ValueError(f"Expected only appended entries at {path}")
    for index in range(len(after) - 1, len(before) - 1, -1):
        entry = after[index]
        entry_path = f"{path}/{index}"
        for key, value in entry.items():
            if key == "configMap":
                for config_key, config_value in value.items():
                    yield {"op": "test", "path": f"{entry_path}/{key}/{config_key}", "value": config_value}
            else:
                yield {"op": "test", "path": f"{entry_path}/{key}", "value": value}
        yield {"op": "remove", "path": entry_path}


def change(doc, path, value):
    parts = path.strip("/").split("/")
    parent = doc
    for key in parts[:-1]:
        parent = parent[int(key)] if isinstance(parent, list) else parent[key]
    key = parts[-1]
    current = parent.get(key)
    if key in parent and current == value:
        return None
    reverse = ({"op": "replace", "path": path, "value": current}
               if key in parent else {"op": "remove", "path": path})
    forward = {"op": "replace" if key in parent else "add", "path": path, "value": value}
    parent[key] = copy.deepcopy(value)
    return forward, reverse


def add_named(previous, candidate, name):
    desired = next(item for item in candidate if item["name"] == name)
    existing = next((item for item in previous if item["name"] == name), None)
    if existing is not None and any(existing.get(k) != v for k, v in desired.items()):
        raise ValueError(f"Conflicting live entry: {name}")
    return previous + ([desired] if existing is None else [])


def write(directory, filename, payload):
    with (directory / filename).open("x", encoding="utf-8", newline="\n") as file:
        json.dump(payload, file, indent=2, ensure_ascii=False)
        file.write("\n")


def reward_overlay(path):
    spec = deployments(path)["progress"]["spec"]["template"]["spec"]
    container = next(c for c in spec["containers"] if c["name"] == "progress")
    name = "progress-reward-catalog"
    volume = next(v for v in spec["volumes"] if v["name"] == name)
    mount = next(m for m in container["volumeMounts"] if m["name"] == name)
    env = next(e for e in container["env"] if e["name"] == "PROGRESS_REWARD_CATALOG_PATH")
    config, = (
        obj for obj in read_documents(path)
        if obj["kind"] == "ConfigMap" and obj["metadata"]["name"] == volume["configMap"]["name"]
        and obj["metadata"].get("namespace", "default") == "default"
    )
    if config.get("immutable") is not True or not config.get("data", {}).get("reward-catalog.json"):
        raise ValueError("progress: missing immutable reward catalog")
    return config, volume, mount, env


def reward_manifest(args):
    config, volume, mount, env = reward_overlay(args.cpp)
    doc = {"apiVersion": "apps/v1", "kind": "Deployment", "metadata": {"name": "progress"},
           "spec": {"template": {"spec": {"volumes": [volume], "containers": [
               {"name": "progress", "volumeMounts": [mount], "env": [env]}
           ]}}}}
    print(json.dumps({"apiVersion": "v1", "kind": "List", "items": [config, doc]}))


def plan(args):
    live, cpp, base = map(deployments, (args.live, args.cpp, args.base))
    old_digests = json.loads(args.old_digests.read_text(encoding="utf-8-sig"))
    args.out.mkdir()
    for name in SERVICES:
        old = live[name]
        target = copy.deepcopy(old)
        old_spec = old["spec"]
        if old_spec.get("paused") or old_spec["replicas"] != 1:
            raise ValueError(f"{name}: expected unpaused, single-replica Deployment")
        pods = old_spec["template"]["spec"]
        base_template = base[name]["spec"]["template"]
        index = next(i for i, c in enumerate(pods["containers"]) if c["name"] == name)
        previous = pods["containers"][index]
        new = cpp[name]["spec"]["template"]["spec"]
        container = next(c for c in new["containers"] if c["name"] == name)
        old_image = previous["image"]
        if not old_image.startswith((f"{REPO}{name}:", f"{REPO}{name}@")):
            raise ValueError(f"{name}: unexpected C# image")
        pinned_old = f"{REPO}{name}@{digest(old_digests[name])}"
        if "@" in old_image and old_image != pinned_old:
            raise ValueError(f"{name}: old digest differs from supplied image")
        new_image = container["image"]
        new_repo, new_digest = new_image.split("@")
        if new_repo != f"{REPO}cpp-{name}":
            raise ValueError(f"{name}: unexpected C++ repo")
        digest(new_digest)
        if previous.get("command") or previous.get("args") or pods.get("initContainers"):
            raise ValueError(f"{name}: runtime override present; review C++ compatibility before planning")
        if {"name": "ghcr-pull"} not in pods.get("imagePullSecrets", []):
            raise ValueError(f"{name}: missing existing ghcr-pull reference")
        fields = [(f"{POD}/containers/{index}/image", new_image),
                  (f"{POD}/terminationGracePeriodSeconds", new["terminationGracePeriodSeconds"])]
        if name == "auth":
            fields += [(f"{POD}/securityContext/{key}", new["securityContext"][key])
                       for key in ("runAsUser", "runAsGroup", "fsGroup")]
        if name == "progress":
            reward_config, reward_volume, _, _ = reward_overlay(args.cpp)
            mount = add_named(previous.get("volumeMounts", []), container["volumeMounts"], "progress-ca")
            volumes = add_named(pods.get("volumes", []), new["volumes"], "progress-ca")
            reward_volume_name = reward_volume["name"]
            mount = add_named(mount, container["volumeMounts"], reward_volume_name)
            volumes = add_named(volumes, new["volumes"], reward_volume_name)
            env = add_named(previous.get("env", []), container["env"], "PROGRESS_REWARD_CATALOG_PATH")
            if len({entry["mountPath"] for entry in mount}) != len(mount):
                raise ValueError("progress: conflicting live mount path")
            fields += [
                ("/spec/strategy", cpp[name]["spec"]["strategy"]),
                (f"{POD}/containers/{index}/securityContext/readOnlyRootFilesystem",
                 container["securityContext"]["readOnlyRootFilesystem"]),
                (f"{POD}/containers/{index}/readinessProbe", container["readinessProbe"]),
                (f"{POD}/containers/{index}/lifecycle", container["lifecycle"]),
                (f"{POD}/containers/{index}/env", env),
                (f"{POD}/containers/{index}/volumeMounts", mount),
                (f"{POD}/volumes", volumes),
            ]
            if previous.get("lifecycle") and previous["lifecycle"] != container["lifecycle"]:
                raise ValueError("progress: live lifecycle override needs review")
        forward = [{"op": "test", "path": "/spec/replicas", "value": 0},
                   {"op": "test", "path": "/spec/template", "value": old_spec["template"]},
                   {"op": "test", "path": "/spec/strategy", "value": old_spec["strategy"]}]
        reverse = [{"op": "test", "path": "/spec/replicas", "value": 0},
                   {"op": "test", "path": f"{POD}/containers/{index}/image", "value": new_image}]
        intended = []
        for path, value in fields:
            edits = change(target, path, value)
            if edits is None:
                continue
            a, b = edits
            if path.endswith("/image"):
                b["value"] = pinned_old
            forward.append(a)
            if name == "progress" and path.endswith(("/env", "/volumeMounts", "/volumes")):
                reverse.extend(remove_appended_entries(path, b.get("value", []), value))
            else:
                reverse.append(b)
            intended.append(path)
        drift = list(differences(old["spec"], target["spec"], "/spec"))
        unexpected = [path for path in drift if not any(path == p or path.startswith(p + "/") for p in intended)]
        if unexpected:
            raise ValueError(f"{name}: unexpected changes: {unexpected}")
        preserved = [path for path in differences(base_template, old_spec["template"], "/spec/template")
                     if not any(path == p or path.startswith(p + "/") for p in intended)]
        print(name, f"replicas={old_spec['replicas']}", f"unexpected={len(unexpected)}")
        for path in intended:
            print("  change ", path)
        for path in preserved:
            print("  retain ", path)
        write(args.out, f"{name}.snapshot.json", old)
        write(args.out, f"{name}.target.json", target)
        write(args.out, f"{name}.forward.json", forward)
        write(args.out, f"{name}.rollback.json", reverse)
        write(args.out, f"{name}.images.json", {"old": pinned_old, "new": new_image})
        if name == "progress":
            write(args.out, "progress.reward-configmap.json", reward_config)


parser = argparse.ArgumentParser(description=__doc__)
commands = parser.add_subparsers(required=True)
pins = commands.add_parser("pin")
pins.add_argument("--build", type=Path, required=True)
pins.add_argument("--overlay", type=Path, required=True)
pins.set_defaults(run=pin)
plans = commands.add_parser("plan")
for option in ("live", "cpp", "base", "old-digests", "out"):
    plans.add_argument(f"--{option}", type=Path, required=True)
plans.set_defaults(run=plan)
rewards = commands.add_parser("reward-manifest")
rewards.add_argument("--cpp", type=Path, required=True)
rewards.set_defaults(run=reward_manifest)
if __name__ == "__main__":
    args = parser.parse_args()
    args.run(args)
