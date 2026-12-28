"""house_generator の出力に「同じ向きの面が同一平面で重なる箇所」が無いか調べる。

重なりは Cycles では黒い筋、Unity では Z ファイティング（ちらつき）になる。
外から見えない重なり（すぐ外側が別の箱で塞がれている面、建物内側を向いた面）は除外する。
軸に平行な面だけが対象で、瓦のように傾いた部品は判定しない。

  python check_overlaps.py -- --seed 7 --count 8        (pip の bpy モジュール)
  blender -b --factory-startup -P check_overlaps.py -- --seed 7 --count 8
"""

import argparse
import collections
import importlib.util
import os
import random
import sys

import bpy  # noqa: F401  pip 版 bpy では bmesh より先に読み込む必要がある
import bmesh
from mathutils import Vector

_spec = importlib.util.spec_from_file_location(
    "house_generator", os.path.join(os.path.dirname(os.path.abspath(__file__)), "house_generator.py"))
hg = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(hg)


def find_overlaps(builder):
    bm = builder.b.bm
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    half_w, half_d = builder.W / 2 + 0.01, builder.Du / 2 + 0.01
    buckets = collections.defaultdict(list)
    for f in bm.faces:
        n = f.normal
        ax = max(range(3), key=lambda i: abs(n[i]))
        if abs(n[ax]) < 0.9999:
            continue
        o = [i for i in range(3) if i != ax]
        vs = [v.co for v in f.verts]
        rect = (min(v[o[0]] for v in vs), max(v[o[0]] for v in vs),
                min(v[o[1]] for v in vs), max(v[o[1]] for v in vs))
        buckets[(ax, n[ax] > 0, round(vs[0][ax], 3))].append((rect, hg.MATERIALS[f.material_index]))

    found = []
    for (ax, positive, plane), rects in buckets.items():
        o = [i for i in range(3) if i != ax]
        for i, (a, mat_a) in enumerate(rects):
            for b, mat_b in rects[i + 1:]:
                r = (max(a[0], b[0]), min(a[1], b[1]), max(a[2], b[2]), min(a[3], b[3]))
                if r[1] - r[0] <= 1e-3 or r[3] - r[2] <= 1e-3:
                    continue
                p = Vector((0.0, 0.0, 0.0))
                p[ax] = plane + (0.003 if positive else -0.003)
                p[o[0]], p[o[1]] = (r[0] + r[1]) / 2, (r[2] + r[3]) / 2
                if any(all(lo[k] < p[k] < hi[k] for k in range(3)) for lo, hi in builder.b.aabbs):
                    continue
                if ax < 2 and (p[ax] > 0) != positive and abs(p.x) < half_w and abs(p.y) < half_d:
                    continue
                found.append((mat_a, mat_b, tuple(round(c, 3) for c in p)))
    return found


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser()
    parser.add_argument("--seed", type=int, default=7)
    parser.add_argument("--count", type=int, default=8)
    args = parser.parse_args(argv)

    rng = random.Random(args.seed)
    total = 0
    for i in range(args.count):
        params = hg.random_params(rng)
        for lod in (0, 1):
            builder = hg.HouseBuilder(params, lod)
            builder.build_parts()
            found = find_overlaps(builder)
            total += len(found)
            print(f"house {i} LOD{lod}: {len(found)}")
            for item in found[:5]:
                print("   ", item)
    print(f"TOTAL {total}")


if __name__ == "__main__":
    main()
