"""Summarize movement_replay audit JSON for each Unity capture as Markdown."""
import argparse
import hashlib
import json
import math
import struct
from pathlib import Path


def f32(x):
    return struct.unpack("f", struct.pack("f", x))[0]


def vector(values):
    return tuple(map(f32, values))


def display(v):
    return "(" + ",".join(f"{x:.8g}" for x in v) + ")"


def trajectory(record, samples):
    frames = record["frames"]
    if len(samples) != len(frames):
        raise ValueError("incomplete trajectory")
    cfg = record["config"]
    if "capsuleBoundsHeight" in record:
        height = record["capsuleBoundsHeight"]
    else:
        # Valid for the supplied recordings only.
        assert cfg["rotation"] == [0, 0, 0, 1] and cfg["axis"] == 1 and cfg["scale"] == [1, 1, 1]
        height = cfg["height"]
    errors = []
    flags = [0, 0, 0]
    first = None
    for fr, actual in zip(frames, samples):
        assert fr["frame"] == actual["frame"]
        ref = fr["state"]
        p = vector(ref["position"])
        distance = math.dist(p, actual["p"])
        errors.append(distance)
        mismatches = [ref["grounded"] != actual["g"], ref["jump"] != actual["j"], abs(p[1]-actual["p"][1]) >= height]
        flags = [a + b for a,b in zip(flags, mismatches)]
        if first is None and (distance > .03 or any(mismatches)):
            first = str(fr["frame"])
    return (max(errors), sorted(errors)[math.ceil(.99*len(errors))-1], sum(errors), errors[-1], *flags, first or "—")


def hit(value):
    if not isinstance(value, dict):
        return json.dumps(value)
    return f'{value["shape"]}/{value["face"]} d={value["distance"]:.8g} p={display(value["point"])} n={display(value["normal"])}'


def load(path):
    return json.loads(path.read_bytes())


def report(records, audit):
    rows, details, signatures = [], [], set()
    prefix = []
    for path in sorted(records.glob("*.json")):
        name = path.stem
        r = load(path)
        sig = [r[k] for k in ("scene","prefab","config","initial","seed")]
        sig += [[(fr["dt"],fr["input"]) for fr in r["frames"]]]
        signatures.add(hashlib.sha256(json.dumps(sig,sort_keys=True).encode()).digest())
        if name.endswith("-fixed"):
            twin=load(records/(name[:-6]+"-long.json"))
            for a,b in zip(r["frames"],twin["frames"]):
                if (a["dt"],a["input"]) != (b["dt"],b["input"]):
                    break
                prefix.append((math.dist(vector(a["state"]["position"]),vector(b["state"]["position"])),a["state"]==b["state"]))
        inj=load(audit/(name+".i.json"))
        sim=load(audit/(name+".s.json"))
        raw=sim["firstRaw"]
        strict=(audit/(name+".inject")).read_text()
        mode="③" if r["packDigest"] else "②"
        st=trajectory(r,sim["samples"])
        it=trajectory(r,inj["samples"])
        strict_ok="queries matched" in strict
        rows.append("|"+"|".join([name,"一致" if strict_ok else strict[:45],mode+(" 一致" if raw is None else " f"+str(raw["query"]["frame"])),
            "/".join(f"{x:.6g}" for x in it[:4]),"/".join(f"{x:.6g}" for x in st[:4]),"/".join(map(str,st[4:7])),st[-1]])+"|")
        if raw:
            q=raw["query"]
            frame=q["frame"]
            fr=r["frames"][frame]
            ac=sim["samples"][frame]
            inp=fr["input"]
            points="/".join(display(q[k]) for k in ("a","b","origin","dir") if k in q)
            details.append("|"+"|".join([name,str(frame)+"/"+str(raw["index"]),f'{inp["x"]:.5g},{inp["z"]:.5g},{int(inp["jump"])},{int(inp["sprint"])}',
                display(fr["state"]["position"])+" / "+display(ac["p"]),display(fr["state"]["velocity"])+" / "+display(ac["v"]),
                f'{q["kind"]} {points} r={q.get("radius","–")} L={q.get("length","–")} mask={q["mask"]}',hit(q["expected"]),hit(raw["actual"])])+"|")
    print(f"同一 scene/prefab/config/初期状態/seed/dt・入力系列の組は {len(signatures)} 種、記録は {len(rows)} 本。fixed/long の入力・dt が共通の冒頭 {len(prefix)} 対では位置差最大 {max(a for a,b in prefix):.8g} m、状態不一致 {sum(not b for a,b in prefix)} 対。全長の反復記録による自然変動は未測定。")
    print("\n|記録|①厳密|②/③最初の raw hit 差|① max/p99/Σ/末尾 m|自由走行 max/p99/Σ/末尾 m|接地/jump/異階 件数|最初の合格基準逸脱 f|\n|---|---|---|---|---|---|---|")
    print("\n".join(rows))
    print("\n|記録|frame/query（0始まり）|入力 x,z,jump,sprint|位置 Unity / C++|速度 Unity / C++|Unity 入力の raw query（a,b,dir または origin,dir）|Unity shape/face,d,p,n|C++ 同じ入力の hit|\n|---|---|---|---|---|---|---|---|")
    print("\n".join(details))


if __name__ == "__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("records",type=Path)
    parser.add_argument("audit",type=Path)
    args=parser.parse_args()
    if str(args.audit) == "-":
        import io
        import sys
        import tarfile
        # Read a tar stream without extracting any paths on the host.
        with tarfile.open(fileobj=sys.stdin.buffer,mode="r|*") as archive:
            entries={Path(t.name).name: archive.extractfile(t).read() for t in archive if t.isfile()}
        class Volume:
            def __truediv__(self, key):
                class Entry:
                    def read_bytes(self): return entries[key]
                    def read_text(self): return entries[key].decode()
                return Entry()
        report(args.records,Volume())
    else:
        report(args.records,args.audit)

