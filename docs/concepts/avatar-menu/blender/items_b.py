"""薬瓶・指輪・鍵・鉱石・結晶。"""

import math

import bmesh
import bpy
from mathutils import Vector

import lib
import materials as M
from items import item
from lib import TAU


# ================================================================ 薬瓶

def _radius_at(profile, z):
    for (r0, z0), (r1, z1) in zip(profile, profile[1:]):
        if min(z0, z1) <= z <= max(z0, z1):
            f = 0 if z1 == z0 else (z - z0) / (z1 - z0)
            return r0 + (r1 - r0) * f
    return profile[-1][0]


def potion(liquid_color, density, seed):
    glass = M.glass("flask_glass", (0.9, 0.97, 0.94), 0.015, 1.47)
    # 丸底フラスコ（外壁→口の返し→内壁 を一続きの輪郭にして厚みを持たせる）
    outer = [(0.0, -0.5), (0.12, -0.49), (0.24, -0.45), (0.33, -0.37), (0.385, -0.26), (0.4, -0.15), (0.385, -0.04),
             (0.34, 0.06), (0.26, 0.14), (0.16, 0.19), (0.115, 0.23), (0.105, 0.3), (0.105, 0.44), (0.12, 0.46),
             (0.132, 0.475), (0.132, 0.495)]
    lip = [(0.12, 0.505), (0.095, 0.5)]
    inner = [(0.09, 0.47), (0.09, 0.3), (0.1, 0.235), (0.145, 0.182), (0.245, 0.128), (0.322, 0.052), (0.365, -0.04),
             (0.38, -0.15), (0.365, -0.255), (0.312, -0.355), (0.228, -0.43), (0.115, -0.468), (0.0, -0.478)]
    smooth = lambda pts: [(p.x, p.y) for p in lib.catmull([(r, z, 0.0) for r, z in pts], 4)]
    outer, inner = smooth(outer), smooth(inner)
    flask = lib.lathe("Flask", outer + lip + inner, 128, glass, sharp_angle=80)

    # 中身：内壁より少し内側。液面の縁はわずかに持ち上がる（メニスカス）
    level = 0.02
    inner_up = list(reversed(inner))
    liq = [(0.0, -0.472)]
    for r, z in inner_up[1:]:
        if z >= level:
            break
        liq.append((r - 0.004, z))
    top_r = _radius_at(inner_up, level) - 0.004
    liq += [(top_r, level + 0.007), (top_r - 0.014, level + 0.001), (top_r * 0.6, level), (0.0, level)]
    liquid = lib.lathe("Liquid", liq, 96, M.liquid(f"liq{seed}", liquid_color, density), sharp_angle=80)

    rnd = lib.rng(seed)
    bubbles = []
    bubble_mat = M.glass("bubble", (1, 1, 1), 0.0, 1.0 / 1.34)
    for i in range(18):
        a = rnd.uniform(0, TAU)
        r = rnd.uniform(0.03, 0.3)
        z = rnd.uniform(-0.4, level - 0.02)
        if math.hypot(r, z + 0.15) > 0.32:
            continue
        s = rnd.uniform(0.005, 0.014)
        b = lib.uv_sphere(f"Bubble{i}", s, bubble_mat, 12, 8)
        lib.xform(b, loc=(r * math.cos(a), r * math.sin(a), z))
        bubbles.append(b)

    # コルク栓（少しすぼまった円柱、上面は面取り）と封蝋
    cork = lib.lathe("Cork", [(0.0, 0.33), (0.084, 0.33), (0.088, 0.4), (0.1, 0.52), (0.104, 0.58), (0.097, 0.595), (0.0, 0.595)],
                     48, M.cork(), sharp_angle=35)
    wax_mat = M.wax("seal_wax", (0.42, 0.02, 0.03))
    wax_prof = [(0.0, 0.63), (0.06, 0.628), (0.112, 0.61), (0.126, 0.58), (0.128, 0.53), (0.134, 0.5), (0.131, 0.49), (0.0, 0.49)]
    wax = lib.lathe("Wax", wax_prof, 64, wax_mat, sharp_angle=60)
    lib.displace(wax, lambda co, n: 0.004 * lib.fbm(co * 18, 3, seed=seed))
    drips = []
    for i in range(5):
        a = TAU * i / 5 + rnd.uniform(-0.3, 0.3)
        ln = rnd.uniform(0.03, 0.09)
        path = [(0.132 * math.cos(a), 0.132 * math.sin(a), 0.5), (0.134 * math.cos(a), 0.134 * math.sin(a), 0.5 - ln * 0.6),
                (0.128 * math.cos(a), 0.128 * math.sin(a), 0.5 - ln)]
        drips.append(lib.sweep(f"Drip{i}", lib.catmull(path, 6), None, lambda u: 0.013 * (1 - 0.35 * u), wax_mat))

    # 首の麻紐（2 本撚り）
    rope = []
    for strand in range(2):
        pts = []
        for k in range(240):
            u = k / 240
            tw = u * TAU * 22 + strand * math.pi
            r = 0.118 + 0.006 * math.cos(tw)
            z = 0.29 + 0.006 * math.sin(tw)
            pts.append((r * math.cos(u * TAU), r * math.sin(u * TAU), z))
        rope.append(lib.sweep(f"Rope{strand}", pts, None, 0.0065, M.twine(), closed_path=True))

    # 紙のラベル（胴に巻いた帯）
    cols = []
    for k in range(31):
        a = -2.3 + 1.3 * k / 30
        col = []
        for i in range(24):
            z = -0.27 + 0.2 * i / 23
            rr = _radius_at(outer, z) + 0.003
            col.append((rr * math.cos(a), rr * math.sin(a), z))
        cols.append(col)
    label = lib.loft("Label", cols, M.parchment("label_paper", (0.8, 0.7, 0.5), True), closed=False)
    uv = label.data.uv_layers[0].data
    us = [d.uv[0] for d in uv]
    vs = [d.uv[1] for d in uv]
    for d in uv:
        d.uv = ((d.uv[0] - min(us)) / (max(us) - min(us) + 1e-9), (d.uv[1] - min(vs)) / (max(vs) - min(vs) + 1e-9))
    lib.solidify(label, 0.0015, 1.0)

    parts = [flask, liquid, cork, wax, *drips, *rope, label, *bubbles]
    lib.group("Potion", parts, rot=(math.radians(4), 0, math.radians(18)))
    return {"fill": 0.84, "elevation": 12}


@item
def potionRed():
    return potion((0.95, 0.03, 0.04), 3.5, 3)


@item
def potionBlue():
    return potion((0.04, 0.3, 0.95), 3.2, 7)


# ================================================================ 指輪

def brilliant(radius=1.0):
    """ラウンドブリリアントの頂点群（凸包で面を作る）。"""
    pts = []
    table, crown_h, pav_d = 0.56, 0.16, 0.43
    for k in range(8):
        a = TAU * k / 8 + TAU / 16
        pts.append((table * math.cos(a), table * math.sin(a), crown_h))
    for k in range(8):
        a = TAU * k / 8
        pts.append((0.8 * math.cos(a), 0.8 * math.sin(a), crown_h * 0.55))
    for k in range(32):
        a = TAU * k / 32
        pts.append((math.cos(a), math.sin(a), 0.012))
        pts.append((math.cos(a), math.sin(a), -0.012))
    for k in range(8):
        a = TAU * k / 8
        pts.append((0.55 * math.cos(a), 0.55 * math.sin(a), -0.012 - pav_d * 0.47))
    pts.append((0, 0, -0.012 - pav_d))
    return [(x * radius, y * radius, z * radius) for x, y, z in pts]


@item
def ring():
    gold = M.gold()
    # 腕：上に向かって太く高くなる。断面は内側が平ら、外側は角を残した甲丸
    prof = [(-1.0, -0.2), (1.0, -0.2), (1.0, 0.25), (0.85, 0.7), (0.5, 0.95), (0.0, 1.0), (-0.5, 0.95), (-0.85, 0.7), (-1.0, 0.25)]
    n = 160
    path = [(0.5 * math.sin(TAU * k / n), 0.0, 0.5 * math.cos(TAU * k / n)) for k in range(n)]

    def band_size(u):
        top = 0.5 + 0.5 * math.cos(TAU * u)
        return (0.035 + 0.025 * top ** 3, 0.06 + 0.035 * top ** 3)
    prof = [(-y, x) for x, y in prof]
    shank = lib.sweep("Shank", path, prof, band_size, gold, closed_path=True, up=(0, 1, 0), sharp_angle=40)
    seat = lib.lathe("Seat", [(0.0, 0.52), (0.07, 0.52), (0.1, 0.56), (0.115, 0.62), (0.11, 0.64), (0.09, 0.64), (0.0, 0.64)],
                     48, gold, sharp_angle=35)
    gem = lib.convex_hull("Gem", brilliant(0.16), M.gemstone("ruby", (0.9, 0.02, 0.08), 1.77, 14.0))
    lib.xform(gem, loc=(0, 0, 0.7))
    prongs = []
    for k in range(4):
        a = TAU * k / 4 + TAU / 8
        c, s = math.cos(a), math.sin(a)
        pts = [(0.08 * c, 0.08 * s, 0.56), (0.13 * c, 0.13 * s, 0.64), (0.157 * c, 0.157 * s, 0.7), (0.145 * c, 0.145 * s, 0.73),
               (0.12 * c, 0.12 * s, 0.738)]
        prongs.append(lib.sweep(f"Prong{k}", lib.catmull(pts, 6), None, lambda u: 0.017 * (1 - 0.35 * u), gold))
        tip = lib.uv_sphere(f"ProngTip{k}", 0.012, gold, 16, 8)
        lib.xform(tip, loc=pts[-1])
        prongs.append(tip)
    lib.group("Ring", [shank, seat, gem, *prongs], rot=(math.radians(28), math.radians(-8), math.radians(-30)))
    return {"fill": 0.84, "elevation": 16}


# ================================================================ 鍵

def circle_pts(cx, cy, r, n=48):
    return [(cx + r * math.cos(TAU * k / n), cy + r * math.sin(TAU * k / n)) for k in range(n)]


@item
def key():
    brass = M.metal("key_brass", (0.78, 0.5, 0.2), 0.3, grime=(0.05, 0.03, 0.012))
    # 持ち手：四つ葉形の輪。中に 4 つの穴と中央の穴
    outline = []
    for k in range(240):
        a = TAU * k / 240
        r = 0.17 + 0.035 * abs(math.cos(2 * a)) ** 0.6
        outline.append((r * math.cos(a), r * math.sin(a)))
    holes = [list(reversed(circle_pts(0.085 * math.cos(a), 0.085 * math.sin(a), 0.042, 40))) for a in (TAU * k / 4 + TAU / 8 for k in range(4))]
    holes.append(list(reversed(circle_pts(0, 0, 0.022, 24))))
    bow = lib.extrude("Bow", outline, 0.045, brass, 0.006, 2, 30, plane="XZ", holes=holes)
    shaft_prof = [(0.0, -0.17), (0.03, -0.17), (0.036, -0.2), (0.036, -0.22), (0.03, -0.23), (0.042, -0.25), (0.042, -0.27),
                  (0.03, -0.285), (0.024, -0.3), (0.024, -0.86), (0.027, -0.87), (0.027, -0.9), (0.0, -0.9)]
    shaft = lib.lathe("KeyShaft", shaft_prof, 48, brass, sharp_angle=30)
    bit = [(0.0, -0.64), (0.0, -0.86), (0.2, -0.86), (0.2, -0.81), (0.15, -0.81), (0.15, -0.77), (0.2, -0.77), (0.2, -0.7),
           (0.12, -0.7), (0.12, -0.67), (0.2, -0.67), (0.2, -0.64)]
    bit_obj = lib.extrude("Bit", bit, 0.035, brass, 0.004, 1, 30, plane="XZ")
    lib.group("Key", [bow, shaft, bit_obj], rot=(math.radians(-10), math.radians(-40), math.radians(12)))
    return {"fill": 0.86, "elevation": 10}


# ================================================================ 鉱石・結晶

def fractured_rock(name, radius, cuts, seed, mat, noise_amp=0.02, squash=(1, 1, 1)):
    """球を平面で何度も割った塊。割れ面が平らで、稜線が立つ。"""
    rnd = lib.rng(seed)
    bm = bmesh.new()
    bmesh.ops.create_icosphere(bm, subdivisions=4, radius=radius)
    for v in bm.verts:
        v.co.x *= squash[0]
        v.co.y *= squash[1]
        v.co.z *= squash[2]
    for _ in range(cuts):
        n = Vector((rnd.uniform(-1, 1), rnd.uniform(-1, 1), rnd.uniform(-1, 1))).normalized()
        d = radius * rnd.uniform(0.55, 0.85)
        geom = bm.verts[:] + bm.edges[:] + bm.faces[:]
        res = bmesh.ops.bisect_plane(bm, geom=geom, plane_co=n * d, plane_no=n, clear_outer=True)
        edges = [e for e in res["geom_cut"] if isinstance(e, bmesh.types.BMEdge)]
        if edges:
            bmesh.ops.holes_fill(bm, edges=edges, sides=0)
    bmesh.ops.triangulate(bm, faces=bm.faces)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    obj = lib.link(bpy.data.objects.new(name, me))
    lib.set_mat(obj, mat)
    mod = obj.modifiers.new("Remesh", "REMESH")
    mod.mode = "SHARP"
    mod.octree_depth = 7
    mod.use_remove_disconnected = True
    lib.apply_all(obj)
    lib.displace(obj, lambda co, nn: noise_amp * lib.fbm(co * (6.0 / radius), 4, seed=seed))
    lib.shade(obj, 35)
    return obj


@item
def ore():
    stone = M.rock("ore_rock", (0.13, 0.125, 0.12), vein=1.4, vein_color=(0.8, 0.78, 0.72), flecks=(1.0, 0.72, 0.28))
    rock = fractured_rock("Ore", 0.5, 16, 8, stone, 0.018, squash=(1.25, 0.95, 0.8))
    lib.group("OreG", [rock], rot=(math.radians(10), math.radians(-8), math.radians(25)))
    return {"fill": 0.8, "elevation": 22}


def quartz_point(name, length, radius, mat, seed):
    """六角柱と六角錐の先端。面は平らで稜線が立つ。"""
    rnd = lib.rng(seed)
    tip_h = radius * 1.6
    secs = [[(radius * math.cos(TAU * k / 6), radius * math.sin(TAU * k / 6), z) for k in range(6)] for z in (-0.1, length - tip_h)]
    obj = lib.loft(name, secs, mat, cap_start=True,
                   tip_end=(radius * rnd.uniform(-0.15, 0.15), radius * rnd.uniform(-0.15, 0.15), length))
    lib.flat(obj)
    return obj


@item
def crystal():
    mat = M.crystal("quartz", (0.45, 0.72, 1.0), 2.5)
    rnd = lib.rng(11)
    parts = []
    specs = [(1.05, 0.17, 0.05, 0.0, 0.0), (0.8, 0.13, -0.42, 0.15, 0.14), (0.72, 0.12, 0.45, -0.12, 0.12), (0.5, 0.09, -0.8, 0.05, 0.22),
             (0.46, 0.085, 0.8, 0.1, -0.12), (0.36, 0.07, 0.2, 0.45, 0.2), (0.34, 0.065, -0.25, -0.45, 0.12), (0.25, 0.05, 1.1, -0.3, 0.3)]
    for i, (ln, r, tilt_y, tilt_x, off) in enumerate(specs):
        q = quartz_point(f"Q{i}", ln, r, mat, 20 + i)
        q.rotation_euler = (tilt_x, tilt_y, rnd.uniform(0, TAU))
        q.location = (off * math.sin(tilt_y) * 1.2, off * 0.5, -0.05)
        parts.append(q)
    base = fractured_rock("Matrix", 0.34, 12, 13, M.rock("matrix_rock", (0.16, 0.15, 0.15)), 0.015, squash=(1.4, 1.0, 0.45))
    lib.xform(base, loc=(0, 0, -0.1))
    parts.append(base)
    lib.group("Crystal", parts, rot=(0, 0, math.radians(20)))
    return {"fill": 0.84, "elevation": 14}
