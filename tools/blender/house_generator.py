"""SeamlessMMO: 中世風（木組み + 石造 1 階）の家ジェネレーター。

Blender 4.2 LTS 以降を想定（動作確認は 5.0.1 のみ）。
- Blender 内: Scripting タブでこのファイルを開いて Run Script。
  3D カーソル位置に家が 1 棟できる。以後は Shift+A > Mesh > SMMO House で追加し、
  左下の「最後の操作」パネルで寸法・階数・seed などを調整できる。
- コマンドライン（Unity 用 FBX の一括出力）:
  blender -b --factory-startup -P house_generator.py -- --batch 12 --seed 1 --out ./houses [--preview preview.png]

座標は 1 unit = 1 m、原点は家の底面中央（地面 = 0、基礎は Foundation Sink 分だけ地中）。正面（扉）は -Y 側。
UV はワールド座標のボックス投影（1 UV = 1 m）、色の揺らぎは頂点カラー "Tint"（Unity では乗算して使う）。
"""

import argparse
import math
import os
import random
import sys
from dataclasses import dataclass, fields

import bpy  # pip 版 bpy では bmesh より先に読み込む必要がある
import bmesh
from mathutils import Matrix, Quaternion, Vector

MATERIALS = ["Stone", "Plaster", "Timber", "RoofTile", "Glass", "Metal", "Paint", "Plant", "Lamp"]
MAT = {name: i for i, name in enumerate(MATERIALS)}
Z = Vector((0.0, 0.0, 1.0))
X = Vector((1.0, 0.0, 0.0))

# 家ごとに seed で選ぶ配色（Tint = マテリアル基本色への乗算値）
PLASTER_TINTS = [(1.0, 1.0, 1.0), (1.0, 0.95, 0.86), (0.97, 0.92, 0.8), (1.0, 0.9, 0.74), (0.93, 0.93, 0.9)]
TIMBER_TINTS = [(1.0, 1.0, 1.0), (0.6, 0.6, 0.6), (1.8, 0.85, 0.75), (1.3, 1.15, 1.0)]
ROOF_COLORS = [(0.55, 0.22, 0.12), (0.42, 0.17, 0.1), (0.19, 0.2, 0.22), (0.34, 0.23, 0.17)]
PAINT_COLORS = [(0.15, 0.3, 0.18), (0.14, 0.22, 0.36), (0.45, 0.11, 0.08), (0.32, 0.21, 0.12)]
FLOWER_COLORS = [(0.75, 0.08, 0.1), (0.9, 0.5, 0.7), (0.95, 0.8, 0.15), (0.95, 0.95, 0.95)]


@dataclass
class HouseParams:
    width: float = 8.0
    depth: float = 6.0
    floors: int = 2
    floor_height: float = 3.0
    foundation: float = 0.45
    sink: float = 0.6
    jetty: float = 0.35
    roof_pitch: float = 47.0
    overhang: float = 0.5
    shutters: bool = True
    flower_boxes: bool = True
    chimney: bool = True
    seed: int = 0


def random_params(rng):
    floors = rng.choices((1, 2, 3), weights=(2, 5, 3))[0]
    return HouseParams(
        width=round(rng.uniform(6.0, 10.0), 2),
        depth=round(rng.uniform(5.0, 7.0), 2),
        floors=floors,
        floor_height=round(rng.uniform(2.9, 3.2), 2),
        foundation=round(rng.uniform(0.3, 0.6), 2),
        jetty=round(rng.uniform(0.25, 0.5), 2) if floors > 1 else 0.0,
        roof_pitch=round(rng.uniform(42.0, 55.0), 1),
        overhang=round(rng.uniform(0.4, 0.65), 2),
        shutters=rng.random() < 0.75,
        flower_boxes=rng.random() < 0.6,
        chimney=rng.random() < 0.8,
        seed=rng.randrange(1 << 30),
    )


def _vary(tint, rng, amount):
    k = rng.uniform(1.0 - amount, 1.0 + amount)
    return tuple(c * k * rng.uniform(1.0 - amount * 0.3, 1.0 + amount * 0.3) for c in tint)


class MeshBuilder:
    """閉じた直方体・角柱を積み上げて 1 つの bmesh を作る。"""

    def __init__(self):
        self.bm = bmesh.new()
        self.tint = self.bm.loops.layers.color.new("Tint")
        self.aabbs = []  # 検証用（check_overlaps）

    def _finish(self, verts, mat, tint):
        color = (*(tint or (1.0, 1.0, 1.0)), 1.0)
        for f in {f for v in verts for f in v.link_faces}:
            f.material_index = MAT[mat]
            for loop in f.loops:
                loop[self.tint] = color

    def box(self, lo, hi, mat, tint=None):
        lo, hi = Vector(lo), Vector(hi)
        size = hi - lo
        if min(size) <= 1e-4:
            return
        self.aabbs.append((lo, hi))
        m = Matrix.Translation((lo + hi) * 0.5) @ Matrix.Diagonal((*size, 1.0))
        self._finish(bmesh.ops.create_cube(self.bm, size=1.0, matrix=m)["verts"], mat, tint)

    def obox(self, center, axes, size, mat, tint=None):
        """axes の 3 軸（単位ベクトル）に沿った直方体。"""
        m = Matrix((axes[0], axes[1], axes[2])).transposed().to_4x4()
        m.translation = center
        self._finish(bmesh.ops.create_cube(self.bm, size=1.0, matrix=m @ Matrix.Diagonal((*size, 1.0)))["verts"],
                     mat, tint)

    def beam(self, p0, p1, depth_axis, width, depth, mat, tint=None):
        axis = p1 - p0
        a = axis.normalized()
        n = depth_axis.normalized()
        self.obox((p0 + p1) * 0.5, (a, n.cross(a).normalized(), n), (axis.length, width, depth), mat, tint)

    def prism(self, points, extrude, mat, tint=None):
        """凸多角形 points を extrude 方向に押し出した角柱。"""
        front = [self.bm.verts.new(p) for p in points]
        back = [self.bm.verts.new(p + extrude) for p in points]
        self.bm.faces.new(front)
        self.bm.faces.new(list(reversed(back)))
        n = len(points)
        for i in range(n):
            j = (i + 1) % n
            self.bm.faces.new((front[i], back[i], back[j], front[j]))
        self._finish(front + back, mat, tint)

    def cylinder(self, center, radius, height, mat, tint=None, segments=10):
        m = Matrix.Translation(center)
        verts = bmesh.ops.create_cone(self.bm, cap_ends=True, segments=segments, radius1=radius, radius2=radius * 0.85,
                                      depth=height, matrix=m)["verts"]
        self._finish(verts, mat, tint)

    def blob(self, center, radius, mat, tint=None):
        m = Matrix.Translation(center) @ Matrix.Diagonal((1.0, 1.0, 0.8, 1.0))
        self._finish(bmesh.ops.create_icosphere(self.bm, subdivisions=1, radius=radius, matrix=m)["verts"], mat, tint)

    def to_mesh(self, name):
        bm = self.bm
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        uv = bm.loops.layers.uv.new("UVMap")
        for f in bm.faces:
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in f.loops:
                c = loop.vert.co
                if az >= ax and az >= ay:
                    loop[uv].uv = (c.x, c.y)
                elif ax >= ay:
                    loop[uv].uv = (c.y, c.z)
                else:
                    loop[uv].uv = (c.x, c.z)
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        bm.free()
        for key in MATERIALS:
            mesh.materials.append(get_material(key))
        return mesh


class Facade:
    """外壁 1 面のローカル座標: u = 外から見て左→右, v = 上, d = 壁面から外向き。"""

    def __init__(self, b, origin, u, n, length):
        self.b, self.o, self.u, self.n, self.length = b, origin, u, n, length

    def pt(self, u, v, d=0.0):
        return self.o + self.u * u + Z * v + self.n * d

    def box(self, u0, u1, v0, v1, d0, d1, mat, tint=None):
        a, c = self.pt(u0, v0, d0), self.pt(u1, v1, d1)
        self.b.box([min(a[i], c[i]) for i in range(3)], [max(a[i], c[i]) for i in range(3)], mat, tint)

    def beam(self, uv0, uv1, width, d0, d1, mat, tint=None):
        dm = (d0 + d1) * 0.5
        self.b.beam(self.pt(*uv0, dm), self.pt(*uv1, dm), self.n, width, d1 - d0, mat, tint)

    def wall(self, height, thickness, openings, mat, tint=None, u0=0.0, u1=None, front=0.0, base=0.0):
        """開口部 (u0, u1, v0, v1) を実際に空けた壁（v は base..height）。"""
        u1 = self.length if u1 is None else u1
        cur = u0
        for a0, a1, b0, b1 in sorted(openings):
            self.box(cur, a0, base, height, -thickness, front, mat, tint)
            self.box(a0, a1, base, b0, -thickness, front, mat, tint)
            self.box(a0, a1, b1, height, -thickness, front, mat, tint)
            cur = a1
        self.box(cur, u1, base, height, -thickness, front, mat, tint)


def facades(b, width, depth, z):
    """正面(-Y), 右(+X), 背面(+Y), 左(-X) の順。"""
    w, d = width * 0.5, depth * 0.5
    return [
        Facade(b, Vector((-w, -d, z)), Vector((1, 0, 0)), Vector((0, -1, 0)), width),
        Facade(b, Vector((w, -d, z)), Vector((0, 1, 0)), Vector((1, 0, 0)), depth),
        Facade(b, Vector((w, d, z)), Vector((-1, 0, 0)), Vector((0, 1, 0)), width),
        Facade(b, Vector((-w, d, z)), Vector((0, -1, 0)), Vector((-1, 0, 0)), depth),
    ]


class HouseBuilder:
    STONE_T = 0.45
    TIMBER_T = 0.24
    POST = 0.2
    TIMBER_D = 0.16
    WIN_SILL = 0.95

    def __init__(self, p: HouseParams, lod=0):
        self.p = p
        self.lod = lod
        self.rng = random.Random(p.seed)
        self.b = MeshBuilder()
        rng = self.rng
        self.plaster = rng.choice(PLASTER_TINTS)
        self.timber = rng.choice(TIMBER_TINTS)
        self.roof = rng.choice(ROOF_COLORS)
        self.paint = rng.choice(PAINT_COLORS)
        self.detail = lod == 0

        self.W, self.D, self.N, self.H = p.width, p.depth, max(1, p.floors), p.floor_height
        self.F = p.foundation
        self.j = p.jetty if self.N > 1 else 0.0
        self.Du = self.D + 2.0 * self.j
        self.top = self.F + self.N * self.H
        self.pitch = math.radians(p.roof_pitch)
        self.rise = self.Du * 0.5 * math.tan(self.pitch)
        self.ridge = self.top + self.rise

    def build_parts(self):
        self.ground_floor()
        for k in range(1, self.N):
            self.upper_floor(k)
        self.gables()
        self.roof_all()
        if self.p.chimney:
            self.chimney()

    def build(self, name):
        self.build_parts()
        return self.b.to_mesh(name)

    # ------------------------------------------------------------------ 共通部品
    def stone_tint(self):
        return _vary((1.0, 1.0, 1.0), self.rng, 0.12)

    def spaced(self, length, spacing, margin, avoid=()):
        avail = length - 2.0 * margin
        if avail < 0:
            centers = [length * 0.5] if avail > -1.0 else []
        else:
            n = int(avail // spacing) + 1
            centers = [length * 0.5] if n == 1 else [margin + i * avail / (n - 1) for i in range(n)]
        return [c for c in centers if all(abs(c - a) >= r for a, r in avoid)]

    def window(self, f, u0, u1, v0, v1, recess):
        """窓枠・方立・無目・鉛桟・ガラス。開口部の中に奥まって入る。"""
        b, t = f, self.timber
        fw = 0.07
        d0, d1 = -recess - 0.05, -recess + 0.03
        f.box(u0, u1, v0, v0 + fw, d0, d1, "Timber", t)
        f.box(u0, u1, v1 - fw, v1, d0, d1, "Timber", t)
        f.box(u0, u0 + fw, v0 + fw, v1 - fw, d0, d1, "Timber", t)
        f.box(u1 - fw, u1, v0 + fw, v1 - fw, d0, d1, "Timber", t)
        f.box(u0 + fw, u1 - fw, v0 + fw, v1 - fw, -recess - 0.02, -recess, "Glass")
        transom = v0 + (v1 - v0) * 0.68
        f.box(u0 + fw, u1 - fw, transom - 0.03, transom + 0.03, d0, d1 - 0.01, "Timber", t)
        lights = [(u0 + fw, u1 - fw)]
        if u1 - u0 > 0.75:
            mid = (u0 + u1) * 0.5
            f.box(mid - 0.03, mid + 0.03, v0 + fw, v1 - fw, d0, d1 - 0.016, "Timber", t)
            lights = [(u0 + fw, mid - 0.03), (mid + 0.03, u1 - fw)]
        if not self.detail:
            return
        # 鉛桟（小割りのガラス）
        for l0, l1 in lights:
            for rows in ((v0 + fw, transom - 0.03), (transom + 0.03, v1 - fw)):
                nu = max(1, round((l1 - l0) / 0.2))
                nv = max(1, round((rows[1] - rows[0]) / 0.26))
                for i in range(1, nu):
                    u = l0 + (l1 - l0) * i / nu
                    b.box(u - 0.008, u + 0.008, rows[0], rows[1], -recess, -recess + 0.006, "Metal")
                for i in range(1, nv):
                    v = rows[0] + (rows[1] - rows[0]) * i / nv
                    b.box(l0, l1, v - 0.008, v + 0.008, -recess, -recess + 0.009, "Metal")

    def shutters(self, f, u0, u1, v0, v1, base_d):
        sw = (u1 - u0) * 0.5
        for s0 in (u0 - sw - 0.04, u1 + 0.04):
            s1 = s0 + sw
            if not self.detail:
                f.box(s0, s1, v0, v1, base_d, base_d + 0.04, "Paint", self.paint)
                continue
            tint = _vary(self.paint, self.rng, 0.06)
            gap = 0.012
            pw = (sw - 2 * gap) / 3.0
            for i in range(3):
                a = s0 + i * (pw + gap)
                f.box(a, a + pw, v0, v1, base_d, base_d + 0.035, "Paint", tint)
            for v in (v0 + 0.12, v1 - 0.22):
                f.box(s0 + 0.03, s1 - 0.03, v, v + 0.1, base_d + 0.035, base_d + 0.06, "Paint", tint)
            f.beam((s0 + 0.08, v0 + 0.22), (s1 - 0.08, v1 - 0.22), 0.08, base_d + 0.035, base_d + 0.058,
                   "Paint", tint)
            hinge_u = (s1 - 0.25, s1 + 0.02) if s0 < u0 else (s0 - 0.02, s0 + 0.25)
            for v in (v0 + 0.14, v1 - 0.2):
                f.box(hinge_u[0], hinge_u[1], v, v + 0.05, base_d + 0.06, base_d + 0.07, "Metal")

    def flower_box(self, f, u0, u1, v_top, base_d):
        rng = self.rng
        f.box(u0, u1, v_top - 0.22, v_top, base_d, base_d + 0.24, "Paint", self.paint)
        for k in (u0 + 0.1, u1 - 0.1):
            f.beam((k, v_top - 0.5), (k, v_top - 0.22), 0.05, base_d, base_d + 0.2, "Timber", self.timber)
        if not self.detail:
            return
        n = max(2, int((u1 - u0) / 0.13))
        flower = rng.choice(FLOWER_COLORS)
        for i in range(n):
            u = u0 + (u1 - u0) * (i + 0.5) / n
            leaf = _vary((0.12, 0.3, 0.08), rng, 0.25)
            self.b.blob(f.pt(u + rng.uniform(-0.03, 0.03), v_top + 0.02, base_d + rng.uniform(0.07, 0.17)),
                        rng.uniform(0.07, 0.1), "Plant", leaf)
            if rng.random() < 0.7:
                self.b.blob(f.pt(u + rng.uniform(-0.05, 0.05), v_top + rng.uniform(0.08, 0.14),
                                 base_d + rng.uniform(0.05, 0.19)), rng.uniform(0.03, 0.045), "Plant",
                            _vary(flower, rng, 0.1))

    def tiles(self, origin, x_axis, up, nrm, x0, x1, slope_len, base_tint):
        """屋根瓦を 1 枚ずつ並べる。origin は軒先の下地面、x0..x1 は x_axis 方向の範囲。"""
        rng = self.rng
        tw, tl, expo, tt = 0.26, 0.42, 0.29, 0.022
        lift = math.atan2(tt, tl)
        up_t = up * math.cos(lift) - nrm * math.sin(lift)
        n_t = up * math.sin(lift) + nrm * math.cos(lift)
        row = 0
        while True:
            butt = -0.06 + row * expo
            length = min(tl, slope_len + 0.04 - butt)
            if length < 0.12:
                break
            x = x0 - 0.05 + rng.uniform(-0.012, 0.012)  # けらばの端面が行間で同一平面にならないよう揺らす
            x_end = x1 + 0.05 + rng.uniform(-0.012, 0.012)
            first = row % 2 == 1
            while x < x_end - 0.04:
                w = min(tw * 0.5 if first else tw, x_end - x)
                first = False
                q = Quaternion(n_t, rng.uniform(-0.035, 0.035))
                ax, ay = q @ x_axis, q @ up_t
                center = (origin + x_axis * (x + w * 0.5) + up * (butt + length * 0.5)
                          + nrm * (tt * 1.1 + rng.uniform(-0.004, 0.004)))
                self.b.obox(center, (ax, ay, n_t), (w - 0.012, length, tt), "RoofTile",
                            _vary(base_tint, rng, 0.14))
                x += w
            row += 1

    # ------------------------------------------------------------------ 1 階（石造）
    def ground_floor(self):
        W, D, H, F, T = self.W, self.D, self.H, self.F, self.STONE_T
        b, rng = self.b, self.rng
        # 基礎（地中まで）
        b.box((-W / 2 - 0.07, -D / 2 - 0.07, -self.p.sink), (W / 2 + 0.07, D / 2 + 0.07, F), "Stone", (0.78, 0.76, 0.74))
        fs = facades(b, W, D, F)
        dw, dh = 1.15, min(2.2, H - 0.5)
        door_c = W * 0.5 + (rng.choice((0.0, -1.0, 1.0)) * W * 0.18 if W >= 7.5 else 0.0)
        ww, wh = 0.9, 1.2
        sw = ww * 0.5 if self.p.shutters else 0.0
        for i, f in enumerate(fs):
            L = f.length
            avoid = [(door_c, dw * 0.5 + 0.55 + ww * 0.5 + sw)] if i == 0 else []
            # 端の窓が隅石 (0.55m) と重ならない余白。鎧戸が無くても額縁石 (0.28m) の分は空ける
            centers = self.spaced(L, 2.3, ww * 0.5 + max(sw + 0.04, 0.3) + 0.62, avoid)
            openings = [(c - ww / 2, c + ww / 2, self.WIN_SILL, self.WIN_SILL + wh) for c in centers]
            if i == 0:
                openings.append((door_c - dw / 2, door_c + dw / 2, 0.0, dh))
            inset = 0.0 if i % 2 == 0 else T
            f.wall(H, T, openings, "Stone", (0.95, 0.93, 0.9), u0=inset, u1=L - inset)
            for u0, u1, v0, v1 in openings:
                self.stone_surround(f, u0, u1, v0, v1, is_door=v0 == 0.0)
                if v0 == 0.0:
                    self.door(f, u0, u1, v1)
                    continue
                self.window(f, u0, u1, v0, v1, 0.22)
                if self.p.shutters:
                    self.shutters(f, u0, u1, v0, v1, 0.035)
            if i == 0:
                self.steps(f, door_c, dw)
                if self.detail and H >= 2.8:
                    self.lantern(f, door_c + dw / 2 + 0.75, 2.35)
                self.door_canopy(f, door_c, dw, dh)
        self.quoins(F, H)

    def stone_surround(self, f, u0, u1, v0, v1, is_door):
        rng = self.rng
        # 壁面の外側 (d >= 0) に貼り、開口部の面と同一平面で重ならないようにする
        f.box(u0 - 0.18, u1 + 0.18, v1, v1 + 0.24, 0.0, 0.035, "Stone", self.stone_tint())
        if not is_door:
            f.box(u0 - 0.12, u1 + 0.12, v0 - 0.1, v0, 0.0, 0.08, "Stone", self.stone_tint())
        v, k = v0, 0
        while v < v1 - 0.05:
            h = min(rng.uniform(0.26, 0.36), v1 - v)
            wide = 0.28 if k % 2 == 0 else 0.18
            f.box(u0 - wide, u0, v + 0.01, v + h - 0.01, 0.0, 0.02, "Stone", self.stone_tint())
            f.box(u1, u1 + (0.46 - wide), v + 0.01, v + h - 0.01, 0.0, 0.02, "Stone", self.stone_tint())
            v += h
            k += 1

    def quoins(self, z0, height):
        W, D = self.W, self.D
        for sx in (-1, 1):
            for sy in (-1, 1):
                cx, cy = sx * W / 2, sy * D / 2
                z, k = z0, 0
                while z < z0 + height - 0.05:
                    h = min(0.32, z0 + height - z)
                    lx, ly = (0.55, 0.3) if k % 2 == 0 else (0.3, 0.55)
                    x0, x1 = sorted((cx - sx * lx, cx + sx * 0.025))
                    y0, y1 = sorted((cy - sy * ly, cy + sy * 0.025))
                    self.b.box((x0, y0, z + 0.012), (x1, y1, z + h - 0.012), "Stone", self.stone_tint())
                    z += h
                    k += 1

    def door(self, f, u0, u1, v1):
        t = self.timber
        rec = -0.28
        f.box(u0, u1, v1 - 0.12, v1, rec - 0.04, rec + 0.1, "Timber", t)
        f.box(u0, u0 + 0.1, 0.0, v1 - 0.12, rec - 0.04, rec + 0.1, "Timber", t)
        f.box(u1 - 0.1, u1, 0.0, v1 - 0.12, rec - 0.04, rec + 0.1, "Timber", t)
        a0, a1, top = u0 + 0.1, u1 - 0.1, v1 - 0.12
        if not self.detail:
            f.box(a0, a1, 0.0, top, rec - 0.05, rec, "Timber", _vary(t, self.rng, 0.1))
            return
        n = max(4, round((a1 - a0) / 0.15))
        pw = (a1 - a0) / n
        for i in range(n):
            f.box(a0 + i * pw + 0.004, a0 + (i + 1) * pw - 0.004, 0.0, top, rec - 0.05, rec,
                  "Timber", _vary(t, self.rng, 0.15))
        for v in (0.35, top - 0.45):
            f.box(a0 + 0.05, a1 - 0.18, v, v + 0.06, rec, rec + 0.012, "Metal")
            f.box(a0 + 0.02, a0 + 0.1, v - 0.03, v + 0.09, rec, rec + 0.016, "Metal")
        f.box(a1 - 0.16, a1 - 0.1, 1.0, 1.12, rec, rec + 0.06, "Metal")

    def steps(self, f, door_c, dw):
        F = self.F
        n = max(1, math.ceil(F / 0.19))
        for k in range(n):  # 奥から手前へ、互いに重ならない列として積む
            f.box(door_c - dw / 2 - 0.25, door_c + dw / 2 + 0.25, -F - 0.25, -k * F / n, 0.07 + k * 0.32,
                  0.07 + (k + 1) * 0.32, "Stone", self.stone_tint())

    def lantern(self, f, u, v):
        f.box(u - 0.03, u + 0.03, v + 0.28, v + 0.34, 0.0, 0.42, "Metal")
        f.box(u - 0.06, u + 0.06, v + 0.15, v + 0.4, -0.02, 0.015, "Metal")
        f.box(u - 0.01, u + 0.01, v + 0.2, v + 0.3, 0.34, 0.36, "Metal")
        f.box(u - 0.1, u + 0.1, v - 0.12, v + 0.2, 0.25, 0.45, "Lamp")
        f.box(u - 0.13, u + 0.13, v + 0.2, v + 0.26, 0.22, 0.48, "Metal")
        f.box(u - 0.11, u + 0.11, v - 0.17, v - 0.12, 0.24, 0.46, "Metal")

    def door_canopy(self, f, door_c, dw, dh):
        depth, ang = 0.85, math.radians(28)
        v_top = min(dh + 0.65, self.H - 0.05)
        v_eave = v_top - depth * math.tan(ang)
        u0, u1 = door_c - dw / 2 - 0.45, door_c + dw / 2 + 0.45
        down = f.n * math.cos(ang) - Z * math.sin(ang)
        for u in (u0 + 0.12, u1 - 0.12):
            # 壁付けの柱・斜めの方杖・屋根下の垂木
            f.box(u - 0.05, u + 0.05, v_eave - 0.75, v_top, 0.0, 0.08, "Timber", self.timber)
            self.b.beam(f.pt(u, v_eave - 0.7, 0.06), f.pt(u, v_eave - 0.04, depth * 0.72), f.u, 0.08, 0.08,
                        "Timber", self.timber)
            self.b.beam(f.pt(u, v_top - 0.05, 0.0), f.pt(u, v_eave - 0.05, depth), f.u, 0.1, 0.09,
                        "Timber", self.timber)
        up, nrm = -down, f.n * math.sin(ang) + Z * math.cos(ang)
        eave = f.pt(0.0, v_eave, depth)
        slope = depth / math.cos(ang)
        mid = f.pt((u0 + u1) * 0.5, v_eave, depth) + up * slope * 0.5 + nrm * 0.02
        self.b.obox(mid, (f.u, up, nrm), (u1 - u0, slope, 0.04), "Timber", self.timber)
        if self.detail:
            self.tiles(eave + nrm * 0.04, f.u, up, nrm, u0, u1, slope, self.roof)
        else:
            self.b.obox(mid + nrm * 0.04, (f.u, up, nrm), (u1 - u0 + 0.1, slope + 0.06, 0.04), "RoofTile", self.roof)

    # ------------------------------------------------------------------ 2 階以上（木組み）
    def upper_floor(self, k):
        W, H, T, P, TD = self.W, self.H, self.TIMBER_T, self.POST, self.TIMBER_D
        z = self.F + k * self.H
        fs = facades(self.b, W, self.Du, z)
        t = self.timber
        for i, f in enumerate(fs):
            L = f.length
            nb = max(3, round(L / 1.35))
            nb += 1 - nb % 2
            posts = [i_ * L / nb for i_ in range(nb + 1)]
            long_side = i % 2 == 0
            # 角柱 (T x T) は正面・背面側だけが持ち、側面の土台・桁は角柱の内側から始める。
            # 同じ向きの面が同一平面で重なるとレンダラーでは黒く、Unity ではちらつくため。
            pu0, pu1 = (0.0, L) if long_side else (T, L - T)
            f.box(pu0, pu1, 0.0, 0.2, -T, 0.0, "Timber", t)
            f.box(pu0, pu1, H - 0.2, H, -T, 0.0, "Timber", t)
            for pi, c in enumerate(posts):
                if pi in (0, nb):
                    if long_side:
                        a0 = 0.0 if pi == 0 else L - T
                        f.box(a0, a0 + T, 0.2, H - 0.2, -T, 0.0, "Timber", t)
                    continue
                f.box(c - P / 2, c + P / 2, 0.2, H - 0.2, -TD, 0.0, "Timber", t)
            wv0 = self.WIN_SILL
            wv1 = min(H - 0.2 - 0.16 - 0.12, wv0 + 1.35)
            openings, holes = [], []
            for bi in range(nb):
                left = T if bi == 0 else posts[bi] + P / 2
                right = L - T if bi == nb - 1 else posts[bi + 1] - P / 2
                lc = T / 2 if bi == 0 else posts[bi]
                rc = L - T / 2 if bi == nb - 1 else posts[bi + 1]
                if bi % 2 == 1:
                    openings.append((left, right, wv0, wv1))
                    # 漆喰壁の穴は木材の内側に隠れる大きさにし、見える開口の縁はすべて木材にする
                    holes.append((left - 0.05, right + 0.05, wv0 - 0.17, wv1 + 0.1))
                    f.box(left, right, wv0 - 0.12, wv0, -TD, -0.005, "Timber", t)
                    f.box(left, right, wv1, wv1 + 0.15, -TD, -0.005, "Timber", t)
                    self.cross(f, lc, rc, 0.2, wv0 - 0.12)
                elif bi == 0:
                    f.beam((rc, 0.2), (lc, H - 0.2), 0.16, -TD, -0.012, "Timber", t)
                elif bi == nb - 1:
                    f.beam((lc, 0.2), (rc, H - 0.2), 0.16, -TD, -0.012, "Timber", t)
                else:
                    self.cross(f, lc, rc, 0.2, H - 0.2)
            wu0, wu1 = (T - 0.02, L - T + 0.02) if long_side else (T, L - T)
            f.wall(H - 0.2, T, holes, "Plaster", self.plaster, u0=wu0, u1=wu1, front=-0.035, base=0.2)
            for u0, u1, v0, v1 in openings:
                self.window(f, u0, u1, v0, v1, 0.12)
                if self.p.shutters:
                    self.shutters(f, u0, u1, v0, v1, 0.005)
                if self.p.flower_boxes and i == 0 and self.rng.random() < 0.7:
                    self.flower_box(f, u0 - 0.05, u1 + 0.05, v0 - 0.14, 0.0)
            if k == 1 and self.j > 0 and i % 2 == 0:
                self.jetty(f)

    def cross(self, f, lc, rc, v0, v1):
        f.beam((lc, v0), (rc, v1), 0.15, -self.TIMBER_D, -0.012, "Timber", self.timber)
        f.beam((lc, v1), (rc, v0), 0.15, -self.TIMBER_D, -0.018, "Timber", self.timber)

    def jetty(self, f):
        j = self.j
        f.box(0.0, f.length, -0.05, 0.0, -j, 0.0, "Timber", self.timber)
        n = max(2, round(f.length / 0.55))
        for i in range(n + 1):
            c = min(max(i * f.length / n, 0.08), f.length - 0.08)
            f.box(c - 0.08, c + 0.08, -0.24, -0.05, -j - 0.3, 0.07, "Timber", _vary(self.timber, self.rng, 0.08))

    # ------------------------------------------------------------------ 妻壁
    def gables(self):
        T, TD, rise = self.TIMBER_T, self.TIMBER_D, self.rise
        t = self.timber
        fs = facades(self.b, self.W, self.Du, self.top)
        for f in (fs[1], fs[3]):
            L = f.length
            top_at = lambda u: rise * (1.0 - abs(u - L / 2) / (L / 2))
            pts = [f.pt(0.0, 0.0, -0.035), f.pt(L, 0.0, -0.035), f.pt(L / 2, rise, -0.035)]
            self.b.prism(pts, -f.n * (T - 0.035), "Plaster", self.plaster)
            f.box(0.0, L, 0.0, 0.18, -TD, 0.0, "Timber", t)
            for sign in (-1.0, 1.0):
                start = Vector((0.0 if sign < 0 else L, 0.0))
                apex = Vector((L / 2, rise))
                a = (apex - start).normalized()
                inward = Vector((a.y, -a.x)) if sign < 0 else Vector((-a.y, a.x))
                p0, p1 = start + inward * 0.11, apex + inward * 0.11
                f.beam(tuple(p0), tuple(p1), 0.22, -TD, 0.01 if sign < 0 else 0.016, "Timber", t)
            has_window = rise > 2.2
            win = (L / 2 - 0.35, L / 2 + 0.35, 0.75, 0.75 + min(0.95, rise * 0.4))
            collar = rise * 0.55
            if has_window and collar < win[3] + 0.2:
                collar = win[3] + 0.25
            if collar < rise - 0.5:
                half = (1.0 - collar / rise) * L / 2
                f.box(L / 2 - half, L / 2 + half, collar, collar + 0.16, -TD, -0.008, "Timber", t)
            if has_window:
                f.box(L / 2 - 0.1, L / 2 + 0.1, 0.18, win[2] - 0.07, -TD, -0.004, "Timber", t)
                self.overlay_window(f, *win)
            else:
                f.box(L / 2 - 0.1, L / 2 + 0.1, 0.18, rise - 0.2, -TD, -0.004, "Timber", t)
            for u in (L * 0.25, L * 0.75):
                f.box(u - 0.08, u + 0.08, 0.18, min(top_at(u), collar) - 0.02, -TD, -0.006, "Timber", t)
            for sign in (-1.0, 1.0):
                u_low, u_high = (L * 0.25, L * 0.5 - 0.1) if sign < 0 else (L * 0.75, L * 0.5 + 0.1)
                if has_window:
                    u_high = L / 2 + sign * 0.45
                f.beam((u_low, 0.18), (u_high, min(collar, top_at(u_high)) - 0.05), 0.13, -TD, -0.015, "Timber", t)

    def overlay_window(self, f, u0, u1, v0, v1):
        t = self.timber
        for a in ((u0 - 0.07, u1 + 0.07, v0 - 0.07, v0), (u0 - 0.07, u1 + 0.07, v1, v1 + 0.07),
                  (u0 - 0.07, u0, v0, v1), (u1, u1 + 0.07, v0, v1)):
            f.box(*a, -0.06, 0.02, "Timber", t)
        f.box(u0, u1, v0, v1, -0.04, -0.025, "Glass")
        mid = (u0 + u1) / 2
        f.box(mid - 0.03, mid + 0.03, v0, v1, -0.05, 0.004, "Timber", t)
        if self.p.shutters:
            self.shutters(f, u0, u1, v0, v1, 0.02)

    # ------------------------------------------------------------------ 屋根
    def roof_all(self):
        W, Du, ov, p = self.W, self.Du, self.p.overhang, self.pitch
        tanp, sinp, cosp = math.tan(p), math.sin(p), math.cos(p)
        xa, xb = -W / 2 - ov, W / 2 + ov
        dt = 0.06
        run = Du / 2 + ov
        slope = run / cosp
        t = self.timber
        for s in (1.0, -1.0):
            up = Vector((0.0, -s * cosp, sinp))
            nrm = Vector((0.0, s * sinp, cosp))
            eave = Vector((0.0, s * run, self.top - ov * tanp))
            self.b.obox(eave + up * slope * 0.5 + nrm * dt * 0.5, (X, up, nrm), (xb - xa, slope, dt), "Timber", t)
            if self.detail:
                self.tiles(eave + nrm * dt, X, up, nrm, xa, xb, slope, self.roof)
                for x in [-W / 2 + 0.15 + i * 0.6 for i in range(int((W - 0.3) / 0.6) + 1)]:
                    p0 = Vector((x, s * (Du / 2 - 0.3), self.ridge - (Du / 2 - 0.3) * tanp)) - nrm * 0.075
                    p1 = Vector((x, s * (run - 0.03), self.ridge - (run - 0.03) * tanp)) - nrm * 0.075
                    self.b.obox((p0 + p1) * 0.5, ((p1 - p0).normalized(), X, nrm), ((p1 - p0).length, 0.1, 0.15),
                                "Timber", t)
            else:
                self.b.obox(eave + up * (slope * 0.5 - 0.03) + nrm * (dt + 0.035), (X, up, nrm),
                            (xb - xa + (0.1 if s > 0 else 0.11), slope + 0.06, 0.07), "RoofTile", self.roof)
            # 鼻隠し（軒先）と破風板（妻側）
            ez = eave.z
            y0, y1 = sorted((s * run, s * (run - 0.05)))
            self.b.box((xa + 0.021, y0, ez - 0.2), (xb - 0.021, y1, ez + 0.02), "Timber", t)
            for xe, sx in ((xa, 1.0), (xb, -1.0)):
                off = 0.005 if s > 0 else 0.009  # 外面が野地板の端より 3cm 外に出る。棟で左右が同一面にならないようずらす
                p0 = Vector((xe - sx * off, s * run, ez))
                p1 = Vector((xe - sx * off, 0.0, self.ridge))
                self.b.beam(p0 + nrm * (dt - 0.14), p1 + nrm * (dt - 0.14), X, 0.3, 0.05, "Timber", t)
        self.ridge_cap(xa, xb, dt / cosp)

    def ridge_cap(self, xa, xb, deck):
        base = self.ridge + deck + 0.02
        seg = 0.4 if self.detail else xb - xa + 0.12
        x = xa - 0.06  # LOD1 の屋根板の端面 (xa - 0.05) と同一平面にしない
        while x < xb + 0.06 - 0.01:
            w = min(seg, xb + 0.06 - x)
            tint = _vary(self.roof, self.rng, 0.1)
            pts = [Vector((x, -0.2, base - 0.1)), Vector((x, 0.2, base - 0.1)), Vector((x, 0.0, base + 0.1))]
            self.b.prism(pts, Vector((w - (0.01 if self.detail else 0.0), 0.0, 0.0)), "RoofTile", tint)
            x += w

    def chimney(self):
        rng = self.rng
        s = rng.choice((-1.0, 1.0))
        x = rng.uniform(-self.W / 2 + 1.2, self.W / 2 - 1.2) if self.W > 3 else 0.0
        y = s * min(self.Du * 0.16, 0.9)
        z0, z1 = self.top - 0.4, self.ridge + 1.1
        self.b.box((x - 0.42, y - 0.36, z0), (x + 0.42, y + 0.36, z1), "Stone", self.stone_tint())
        self.b.box((x - 0.5, y - 0.44, z1 - 0.38), (x + 0.5, y + 0.44, z1 - 0.26), "Stone", self.stone_tint())
        self.b.box((x - 0.52, y - 0.46, z1), (x + 0.52, y + 0.46, z1 + 0.08), "Stone", self.stone_tint())
        if self.detail:
            for dx in (-0.18, 0.18):
                self.b.cylinder(Vector((x + dx, y, z1 + 0.25)), 0.1, 0.35, "RoofTile", (0.62, 0.3, 0.18))


# ---------------------------------------------------------------------- マテリアル（Blender プレビュー用）
def _in(node, key):
    if isinstance(key, int):
        return node.inputs[key]
    return next(s for s in node.inputs if s.name == key and s.enabled)


def get_material(key):
    name = "SMMO_" + key
    mat = bpy.data.materials.get(name)
    if mat is not None:
        return mat
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    node = nt.nodes.new
    link = nt.links.new
    out = node("ShaderNodeOutputMaterial")
    bsdf = node("ShaderNodeBsdfPrincipled")
    link(bsdf.outputs[0], out.inputs["Surface"])
    coord = node("ShaderNodeTexCoord").outputs["Object"]
    tint = node("ShaderNodeVertexColor")
    tint.layer_name = "Tint"

    def mix(a, bcol, fac=1.0, blend="MULTIPLY"):
        m = node("ShaderNodeMix")
        m.data_type, m.blend_type = "RGBA", blend
        for sock, v in (("Factor", fac), ("A", a), ("B", bcol)):
            if isinstance(v, bpy.types.NodeSocket):
                link(v, _in(m, sock))
            else:
                _in(m, sock).default_value = v
        return m.outputs[2]

    def noise(scale, detail=4.0, stretch=(1.0, 1.0, 1.0), roughness=0.55):
        mp = node("ShaderNodeMapping")
        link(coord, mp.inputs["Vector"])
        mp.inputs["Scale"].default_value = stretch
        n = node("ShaderNodeTexNoise")
        link(mp.outputs[0], n.inputs["Vector"])
        n.inputs["Scale"].default_value = scale
        n.inputs["Detail"].default_value = detail
        n.inputs["Roughness"].default_value = roughness
        return n.outputs["Fac"]

    def ramp(fac, a, b_, p0=0.0, p1=1.0):
        r = node("ShaderNodeValToRGB")
        link(fac, r.inputs["Fac"])
        e = r.color_ramp.elements
        e[0].position, e[0].color = p0, (*a, 1.0)
        e[1].position, e[1].color = p1, (*b_, 1.0)
        return r.outputs["Color"]

    def bump(height, strength, distance=0.02):
        bp = node("ShaderNodeBump")
        bp.inputs["Strength"].default_value = strength
        bp.inputs["Distance"].default_value = distance
        link(height, bp.inputs["Height"])
        link(bp.outputs[0], bsdf.inputs["Normal"])

    rough = bsdf.inputs["Roughness"]
    if key == "Stone":
        mp = node("ShaderNodeMapping")
        link(coord, mp.inputs["Vector"])
        mp.inputs["Scale"].default_value = (3.2, 3.2, 5.5)
        vor = node("ShaderNodeTexVoronoi")
        link(mp.outputs[0], vor.inputs["Vector"])
        edge = node("ShaderNodeTexVoronoi")
        edge.feature = "DISTANCE_TO_EDGE"
        link(mp.outputs[0], edge.inputs["Vector"])
        mortar = ramp(edge.outputs["Distance"], (0.0, 0.0, 0.0), (1.0, 1.0, 1.0), 0.03, 0.09)
        stone = ramp(_sep_r(nt, vor.outputs["Color"]), (0.2, 0.19, 0.17), (0.44, 0.41, 0.36))
        stone = mix(stone, ramp(noise(9.0), (0.7, 0.7, 0.7), (1.12, 1.12, 1.1), 0.3, 0.7))
        col = mix(ramp(noise(30.0), (0.42, 0.4, 0.36), (0.52, 0.5, 0.45)), stone, mortar, "MIX")
        col = mix(col, tint.outputs["Color"])
        # 地際（0〜1.2m）の泥はね・湿気による黒ずみ
        z = node("ShaderNodeSeparateXYZ")
        link(coord, z.inputs[0])
        link(mix(col, ramp(z.outputs[2], (0.55, 0.53, 0.5), (1.0, 1.0, 1.0), 0.0, 1.2)), bsdf.inputs["Base Color"])
        rough.default_value = 0.9
        h = mix(mortar, noise(14.0), 0.35, "MULTIPLY")
        bump(h, 0.7, 0.03)
    elif key == "Plaster":
        base = ramp(noise(1.6), (0.72, 0.68, 0.6), (0.86, 0.83, 0.75))
        streak = ramp(noise(3.0, 6.0, (1.0, 1.0, 0.18)), (0.78, 0.76, 0.72), (1.0, 1.0, 1.0), 0.35, 0.6)
        col = mix(mix(base, streak), tint.outputs["Color"])
        link(col, bsdf.inputs["Base Color"])
        rough.default_value = 0.95
        bump(noise(35.0, 8.0), 0.18, 0.01)
    elif key == "Timber":
        grain = noise(6.0, 8.0, (1.0, 1.0, 14.0), 0.65)
        col = ramp(grain, (0.1, 0.06, 0.035), (0.24, 0.15, 0.085), 0.35, 0.7)
        link(mix(col, tint.outputs["Color"]), bsdf.inputs["Base Color"])
        rough.default_value = 0.75
        bump(grain, 0.35, 0.01)
    elif key == "RoofTile":
        moss = ramp(noise(2.2, 5.0), (0.0, 0.0, 0.0), (1.0, 1.0, 1.0), 0.58, 0.72)
        col = mix(tint.outputs["Color"], ramp(noise(18.0), (0.7, 0.7, 0.7), (1.08, 1.08, 1.08)))
        col = mix(col, (0.16, 0.2, 0.08, 1.0), mix(moss, (0.6, 0.6, 0.6, 1.0)), "MIX")
        link(col, bsdf.inputs["Base Color"])
        rough.default_value = 0.8
        bump(noise(40.0, 6.0), 0.25, 0.005)
    elif key == "Glass":
        bsdf.inputs["Base Color"].default_value = (0.02, 0.025, 0.03, 1.0)
        rough.default_value = 0.06
        _in(bsdf, "Specular IOR Level").default_value = 0.8
    elif key == "Metal":
        bsdf.inputs["Base Color"].default_value = (0.05, 0.048, 0.045, 1.0)
        bsdf.inputs["Metallic"].default_value = 1.0
        rough.default_value = 0.6
    elif key == "Paint":
        wear = ramp(noise(8.0, 6.0, (1.0, 1.0, 3.0)), (0.7, 0.7, 0.7), (1.05, 1.05, 1.05), 0.3, 0.7)
        link(mix(tint.outputs["Color"], wear), bsdf.inputs["Base Color"])
        rough.default_value = 0.7
    elif key == "Plant":
        link(tint.outputs["Color"], bsdf.inputs["Base Color"])
        rough.default_value = 0.85
    elif key == "Lamp":
        bsdf.inputs["Base Color"].default_value = (1.0, 0.75, 0.4, 1.0)
        _in(bsdf, "Emission Color").default_value = (1.0, 0.62, 0.3, 1.0)
        _in(bsdf, "Emission Strength").default_value = 4.0
    return mat


def _sep_r(nt, color):
    sep = nt.nodes.new("ShaderNodeSeparateColor")
    nt.links.new(color, sep.inputs[0])
    return sep.outputs[0]


# ---------------------------------------------------------------------- オブジェクト生成・出力
def build_mesh(params, name, lod=0):
    return HouseBuilder(params, lod).build(name)


def create_house(params=None, name="House", scene=None, location=(0.0, 0.0, 0.0), lods=(0,)):
    """lods が複数なら空オブジェクトの下に Name_LOD0 / Name_LOD1 を作る（Unity が LODGroup を自動生成）。"""
    scene = scene or bpy.context.scene
    params = params or HouseParams()
    if len(lods) == 1:
        obj = bpy.data.objects.new(name, build_mesh(params, name, lods[0]))
        obj.location = location
        scene.collection.objects.link(obj)
        return obj
    root = bpy.data.objects.new(name, None)
    root.location = location
    scene.collection.objects.link(root)
    for lod in lods:
        child = bpy.data.objects.new(f"{name}_LOD{lod}", build_mesh(params, f"{name}_LOD{lod}", lod))
        child.parent = root
        child.hide_render = lod != lods[0]
        scene.collection.objects.link(child)
    return root


def export_fbx(root, scene, path):
    view_layer = scene.view_layers[0]
    targets = {root, *root.children}
    for o in scene.objects:
        o.select_set(o in targets, view_layer=view_layer)
    with bpy.context.temp_override(scene=scene, view_layer=view_layer):
        bpy.ops.export_scene.fbx(
            filepath=path,
            use_selection=True,
            object_types={"MESH", "EMPTY"},
            mesh_smooth_type="FACE",
            colors_type="LINEAR",
            apply_scale_options="FBX_SCALE_ALL",
            axis_forward="-Z",
            axis_up="Y",
            bake_space_transform=True,
            add_leaf_bones=False,
        )


def _prop(field):
    kw = {"name": field.name.replace("_", " ").title(), "default": field.default}
    if field.type in (int, "int"):
        lo_hi = {"floors": (1, 4), "seed": (0, 1 << 30)}[field.name]
        return bpy.props.IntProperty(min=lo_hi[0], max=lo_hi[1], **kw)
    if field.type in (bool, "bool"):
        return bpy.props.BoolProperty(**kw)
    return bpy.props.FloatProperty(min=0.0, max=90.0, **kw)


class SMMO_OT_add_house(bpy.types.Operator):
    bl_idname = "mesh.smmo_house_add"
    bl_label = "SMMO House"
    bl_options = {"REGISTER", "UNDO"}
    __annotations__ = {f.name: _prop(f) for f in fields(HouseParams)}

    def execute(self, context):
        params = HouseParams(**{f.name: getattr(self, f.name) for f in fields(HouseParams)})
        obj = create_house(params, "House", context.scene, tuple(context.scene.cursor.location))
        for o in context.selected_objects:
            o.select_set(False)
        obj.select_set(True)
        context.view_layer.objects.active = obj
        return {"FINISHED"}


def _menu(self, context):
    self.layout.operator(SMMO_OT_add_house.bl_idname, icon="HOME")


def register():
    if not hasattr(bpy.types, "MESH_OT_smmo_house_add"):
        bpy.utils.register_class(SMMO_OT_add_house)
        bpy.types.VIEW3D_MT_mesh_add.append(_menu)


# ---------------------------------------------------------------------- プレビュー描画
def _ground_material(name, colors, scale, stone=False):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    bsdf = nt.nodes["Principled BSDF"]
    coord = nt.nodes.new("ShaderNodeTexCoord").outputs["Object"]
    tex = nt.nodes.new("ShaderNodeTexVoronoi" if stone else "ShaderNodeTexNoise")
    nt.links.new(coord, tex.inputs["Vector"])
    tex.inputs["Scale"].default_value = scale
    r = nt.nodes.new("ShaderNodeValToRGB")
    nt.links.new(tex.outputs["Distance" if stone else "Fac"], r.inputs["Fac"])
    e = r.color_ramp.elements
    e[0].color, e[1].color = (*colors[0], 1.0), (*colors[1], 1.0)
    if stone:
        e[0].position, e[1].position = 0.0, 0.5
    nt.links.new(r.outputs["Color"], bsdf.inputs["Base Color"])
    bsdf.inputs["Roughness"].default_value = 0.95
    bp = nt.nodes.new("ShaderNodeBump")
    bp.inputs["Strength"].default_value = 0.5
    nt.links.new(tex.outputs["Distance" if stone else "Fac"], bp.inputs["Height"])
    nt.links.new(bp.outputs[0], bsdf.inputs["Normal"])
    return mat


def setup_preview_scene(scene, size, street_width=0.0):
    bm = bmesh.new()
    bmesh.ops.create_grid(bm, x_segments=1, y_segments=1, size=size)
    ground = bpy.data.objects.new("Ground", bpy.data.meshes.new("Ground"))
    bm.to_mesh(ground.data)
    bm.free()
    ground.location.z = -0.01
    ground.data.materials.append(_ground_material("SMMO_PreviewGrass", ((0.07, 0.11, 0.03), (0.16, 0.2, 0.07)), 1.5))
    scene.collection.objects.link(ground)
    if street_width > 0:
        bm = bmesh.new()
        bmesh.ops.create_grid(bm, x_segments=1, y_segments=1, size=1.0,
                              matrix=Matrix.Diagonal((size, street_width * 0.5, 1.0, 1.0)))
        street = bpy.data.objects.new("Street", bpy.data.meshes.new("Street"))
        bm.to_mesh(street.data)
        bm.free()
        street.data.materials.append(_ground_material("SMMO_PreviewCobble", ((0.12, 0.11, 0.1), (0.4, 0.38, 0.34)),
                                                      4.0, stone=True))
        scene.collection.objects.link(street)

    sun = bpy.data.objects.new("Sun", bpy.data.lights.new("Sun", "SUN"))
    sun.data.energy = 4.0
    sun.data.angle = math.radians(1.5)
    sun.data.color = (1.0, 0.93, 0.82)
    sun.rotation_euler = (math.radians(52), 0.0, math.radians(-35))
    scene.collection.objects.link(sun)

    world = scene.world or bpy.data.worlds.new("World")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    bg = nt.nodes["Background"]
    sky = nt.nodes.new("ShaderNodeTexSky")
    for sky_type in ("MULTIPLE_SCATTERING", "NISHITA", "SINGLE_SCATTERING"):
        try:
            sky.sky_type = sky_type
            break
        except TypeError:
            continue
    if hasattr(sky, "sun_disc"):
        sky.sun_disc = False
    if hasattr(sky, "sun_elevation"):
        sky.sun_elevation = math.radians(38)
    nt.links.new(sky.outputs[0], bg.inputs["Color"])
    bg.inputs["Strength"].default_value = 0.35

    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 48
    scene.cycles.use_denoising = True
    scene.render.resolution_x, scene.render.resolution_y = 1600, 900
    scene.view_settings.exposure = 0.0


def render_camera(scene, location, target, path, lens=35.0):
    cam = bpy.data.objects.new("Camera", bpy.data.cameras.new("Camera"))
    cam.data.lens = lens
    cam.location = location
    cam.rotation_euler = (Vector(target) - Vector(location)).to_track_quat("-Z", "Y").to_euler()
    scene.collection.objects.link(cam)
    scene.camera = cam
    scene.render.filepath = os.path.abspath(path)
    bpy.ops.render.render(write_still=True, scene=scene.name)


def render_street(scene, houses_params, path):
    """家を通りの両側に並べた町並みプレビュー。"""
    street = 5.0
    x_cursor = {1: 0.0, -1: 0.0}
    for i, params in enumerate(houses_params):
        side = 1 if i % 2 == 0 else -1
        x = x_cursor[side] + params.width / 2
        x_cursor[side] += params.width + 0.8
        y = side * (street / 2 + params.depth / 2 + params.jetty * (params.floors > 1) + 0.4)
        obj = create_house(params, f"Street_{i}", scene, (x, y, 0.0))
        obj.rotation_euler.z = 0.0 if side > 0 else math.pi
    length = max(x_cursor.values())
    setup_preview_scene(scene, length * 3 + 60.0, street)
    render_camera(scene, (-6.0, -1.2, 1.9), (length * 0.45, 0.4, 3.2), path, lens=26.0)


def render_hero(scene, params, path):
    create_house(params, "Hero", scene)
    setup_preview_scene(scene, 80.0)
    h = params.foundation + params.floors * params.floor_height
    render_camera(scene, (params.width * 0.75 + 4.5, -(params.depth / 2 + 9.5), 1.8), (0.0, 0.0, h * 0.62), path, 30.0)


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description="SeamlessMMO house generator")
    parser.add_argument("--batch", type=int, default=0, help="ランダムな家を N 棟生成して FBX 出力する")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--out", default="houses", help="FBX の出力先フォルダ")
    parser.add_argument("--preview", help="プレビュー PNG の出力先（_street / _hero が付く）")
    args = parser.parse_args(argv)

    register()
    if args.batch <= 0:
        create_house(location=tuple(bpy.context.scene.cursor.location))
        return

    rng = random.Random(args.seed)
    all_params = [random_params(rng) for _ in range(args.batch)]
    scene = bpy.data.scenes.new("SMMO_Houses")  # 開いているシーンには触れない
    os.makedirs(args.out, exist_ok=True)
    for i, params in enumerate(all_params):
        root = create_house(params, f"House_{args.seed}_{i:03d}", scene, lods=(0, 1))
        export_fbx(root, scene, os.path.join(args.out, root.name + ".fbx"))
        tris = [sum(len(p.vertices) - 2 for p in c.data.polygons) for c in root.children]
        print(f"{root.name}: LOD0 {tris[0]} tris / LOD1 {tris[1]} tris")
    print(f"Exported {len(all_params)} houses to {os.path.abspath(args.out)}")
    if args.preview:
        stem, ext = os.path.splitext(args.preview)
        render_street(bpy.data.scenes.new("SMMO_Street"), all_params, f"{stem}_street{ext or '.png'}")
        render_hero(bpy.data.scenes.new("SMMO_Hero"), all_params[0], f"{stem}_hero{ext or '.png'}")


if __name__ == "__main__":
    main()
