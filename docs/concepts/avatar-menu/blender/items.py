"""各アイテムのモデル。関数は部品を組み立て、撮影の指定（dict）を返す。

座標: Z が上、カメラは -Y 側から +Y を向く。画面の右が +X。
"""

import math

from mathutils import Matrix, Vector

import lib
import materials as M
from lib import TAU

ITEMS = {}


def item(fn):
    ITEMS[fn.__name__] = fn
    return fn


def smoothstep(a, b, x):
    t = min(1.0, max(0.0, (x - a) / (b - a)))
    return t * t * (3 - 2 * t)


# ================================================================ 剣

def blade_section(w, t, fuller, n_fuller=5):
    """刃の断面（X=幅, Y=厚み）。刃先の二段研ぎと樋（溝）を持つ。"""
    b = min(0.011, w * 0.28)
    top = [(-w / 2, 0.0), (-w / 2 + b, t * 0.62)]
    f = w * 0.2
    for k in range(n_fuller):
        s = -1 + 2 * k / (n_fuller - 1)
        depth = t * (1 - fuller * 0.55 * (1 - s * s))
        top.append((s * f, depth))
    top += [(w / 2 - b, t * 0.62), (w / 2, 0.0)]
    bottom = [(x, -y) for x, y in reversed(top[1:-1])]
    return top + bottom


@item
def sword():
    steel = M.metal("blade", (0.62, 0.63, 0.65), 0.16, scratches=1.2)
    L = 1.05
    sections = []
    count = 90
    for i in range(count):
        u = i / (count - 1)
        z = u * L
        if u < 0.78:
            w = 0.074 - 0.018 * (u / 0.78)
        else:
            k = (u - 0.78) / 0.22
            w = 0.056 * (1 - k) ** 0.85 + 0.0008
        t = 0.0105 - 0.005 * u
        fuller = smoothstep(0.02, 0.06, u) * (1 - smoothstep(0.5, 0.62, u))
        sections.append([(x, y, z) for x, y in blade_section(w, t, fuller)])
    blade = lib.loft("Blade", sections, steel, cap_start=True, tip_end=(0, 0, L + 0.012), sharp_angle=22)

    brass = M.brass()
    # 鍔：両端がわずかに刃側へ反り、先端が四角く広がる
    guard_secs = []
    for i in range(41):
        s = -1 + 2 * i / 40
        flare = smoothstep(0.78, 1.0, abs(s))
        w = 0.026 + 0.012 * flare
        h = 0.03 + 0.01 * flare
        z = 0.012 * s * s
        guard_secs.append([(s * 0.21, y * 1.0, z + x) for y, x in lib.rounded_rect(w, h, 0.004, 2)])
    guard = lib.loft("Guard", guard_secs, brass, cap_start=True, cap_end=True, sharp_angle=35)
    lib.bevel(guard, 0.002, 2, 30)

    # 握り：革紐を斜めに巻いた木芯と、上下の口金
    grip_core = lib.lathe("GripCore", [(0.0, -0.3), (0.028, -0.3), (0.032, -0.16), (0.029, -0.02), (0.0, -0.02)],
                          48, M.leather("grip_leather", (0.12, 0.06, 0.03)))
    leather = M.leather("cord", (0.16, 0.08, 0.035), rough=0.5, grain=260.0)
    turns, pts = 11, []
    for k in range(401):
        u = k / 400
        z = -0.035 - u * 0.25
        r = 0.0305 + 0.003 * math.sin(math.pi * u) + 0.0015
        a = u * turns * TAU
        pts.append((r * math.cos(a), r * math.sin(a), z))
    cord = lib.sweep("Cord", pts, lib.rounded_rect(1.0, 0.45, 0.2, 3), lambda u: (0.0105, 0.0105),
                     leather, up=None, sharp_angle=60)
    ferrules = [lib.lathe(f"Ferrule{i}", [(0.0, z0), (0.034, z0), (0.036, z0 + 0.004), (0.036, z0 + 0.014),
                                         (0.033, z0 + 0.018), (0.0, z0 + 0.018)], 48, brass, sharp_angle=30)
                for i, z0 in enumerate((-0.036, -0.318))]
    # 車輪形の柄頭：面取りした円盤と中央の突起（軸は Y）
    pommel = lib.lathe("Pommel", [(0.0, -0.022), (0.03, -0.022), (0.034, -0.017), (0.056, -0.012), (0.06, -0.006),
                                  (0.06, 0.006), (0.056, 0.012), (0.034, 0.017), (0.03, 0.022), (0.0, 0.022)],
                       64, brass, axis="Y", sharp_angle=25)
    lib.xform(pommel, loc=(0, 0, -0.37))
    boss = lib.lathe("Boss", [(0.0, -0.027), (0.018, -0.027), (0.02, -0.022), (0.0, -0.018)], 48, brass, axis="Y", sharp_angle=25)
    boss2 = lib.lathe("Boss2", [(0.0, 0.018), (0.02, 0.022), (0.018, 0.027), (0.0, 0.027)], 48, brass, axis="Y", sharp_angle=25)
    for o in (boss, boss2):
        lib.xform(o, loc=(0, 0, -0.37))
    peen = lib.lathe("Peen", [(0.0, -0.44), (0.012, -0.44), (0.014, -0.43), (0.01, -0.425), (0.0, -0.425)], 24, M.steel(), sharp_angle=30)
    lib.group("Sword", [blade, guard, grip_core, cord, *ferrules, pommel, boss, boss2, peen],
              rot=(math.radians(8), math.radians(-45), math.radians(18)))
    return {"fill": 0.9}


# ================================================================ 靴

FOOT_L = 0.30
SHAFT_TOP = 0.33


def foot_half_width(x):
    """靴底の半幅。かかとは平らな弧、爪先は角の立った四角寄り（超楕円）。"""
    if x < 0.07:  # かかと
        k = (0.07 - x) / 0.07
        return 0.036 * (1 - k ** 3.2) ** (1 / 3.2)
    if x < 0.2:  # 土踏まず〜母指球
        k = (x - 0.07) / 0.13
        return 0.036 + (0.05 - 0.036) * smoothstep(0.35, 1.0, k) - 0.004 * math.sin(math.pi * k)
    k = (x - 0.2) / (FOOT_L - 0.2)
    return 0.05 * (1 - k ** 3.6) ** (1 / 3.6) + 0.0005


def foot_center(x):
    return 0.006 * smoothstep(0.12, FOOT_L, x)


def sole_outline(offset=0.0, n=120):
    """靴底の外形（XY）。反時計回り。"""
    xs = [FOOT_L * (1 - math.cos(math.pi * k / n)) / 2 for k in range(n + 1)]
    right = [(x, foot_center(x) - foot_half_width(x) - offset) for x in xs]
    left = [(x, foot_center(x) + foot_half_width(x) + offset) for x in reversed(xs)]
    pts = right + left[1:-1]
    # 両端の尖りを外へ少し押し出して、外形オフセットの一貫性を保つ
    out = []
    for x, y in pts:
        if x < 1e-6:
            x -= offset
        elif x > FOOT_L - 1e-6:
            x += offset
        out.append((x, y))
    return out


def upper_height(x):
    """甲の高さ（靴底上面から）。爪先は低く平ら、甲に向かって上がる。"""
    return 0.05 + 0.17 * (1 - smoothstep(0.09, 0.265, x)) ** 1.3


@item
def boots():
    leather = M.leather("boot_leather", (0.07, 0.03, 0.013), rough=0.32, coat=0.55, crease=1.2,
                        wear=(0.3, 0.15, 0.065))
    sole_mat = M.leather("sole", (0.05, 0.03, 0.02), rough=0.55, coat=0.1, grain=90.0, crease=0.0,
                         wear=(0.28, 0.17, 0.09))
    lining = M.matte("lining", (0.06, 0.035, 0.02), 0.9)
    thread = M.stitch("thread", (0.62, 0.5, 0.3))
    brass = M.brass()

    parts = []
    # 靴底（本底＋ウェルト）。縁は小さく面取りして角を立てる
    outsole = lib.extrude("Outsole", sole_outline(0.004), 0.014, sole_mat, 0.0015, 1, 30, plane="XY", center=False)
    welt = lib.extrude("Welt", sole_outline(0.005), 0.006, sole_mat, 0.001, 1, 30, plane="XY", center=False)
    lib.xform(welt, loc=(0, 0, 0.014))
    parts += [outsole, welt]
    # かかと：積み革のブロック。前面（ヒールブレスト）は垂直の平面
    heel_pts = [p for p in sole_outline(0.004) if p[0] <= 0.078]
    heel_pts = [(0.078, heel_pts[0][1])] + heel_pts + [(0.078, heel_pts[-1][1])]
    heel = lib.extrude("Heel", heel_pts, 0.034, M.wood("heelstack", (0.2, 0.1, 0.05), (0.07, 0.035, 0.018), axis="X", ring=40.0), 0.0015, 1, 30, plane="XY", center=False)
    lib.xform(heel, loc=(0, 0, -0.034))
    parts.append(heel)

    # 甲（前足部）：底辺は角、側面はほぼ垂直、上面は緩い丸み。爪先は平たく四角い
    base_z = 0.02
    secs = []
    xs = [0.004 + (FOOT_L - 0.012) * k / 130 for k in range(131)]
    for x in xs:
        hw = foot_half_width(x) - 0.001
        h = upper_height(x)
        c = foot_center(x)
        # 爪先は横から見て四分の一の超楕円で下りる（壁にも団子にもしない）
        toe = min(1.0, max(0.0, (x - (FOOT_L - 0.07)) / 0.066))
        h *= (1 - toe ** 2.6) ** (1 / 2.2) * 0.85 + 0.15 * (1 - toe)
        hw *= 1 - 0.1 * toe ** 2
        prof = []
        m = 44
        for k in range(m):
            a = math.pi * k / (m - 1)
            ca, sa = math.cos(a), math.sin(a)
            # 側面は直線的に立ち上がり、上側だけ丸める（超楕円の指数で角を作る）
            px = math.copysign(abs(ca) ** 0.6, ca)
            pz = math.copysign(abs(sa) ** 0.95, sa)
            bulge = 1 + 0.06 * math.sin(a) ** 2
            prof.append((x, c - px * hw * bulge, base_z + pz * h))
        secs.append(prof)
    vamp = lib.loft("Vamp", secs, leather, cap_start=True, cap_end=True, sharp_angle=50)

    # 筒：断面は後ろが平らな超楕円（かかとのカップが角張る）。上端は内側へ折り返して厚みを見せる
    shaft_secs = []
    zs = [base_z + (SHAFT_TOP - base_z) * k / 90 for k in range(91)]
    ring_n = 112

    def shaft_ring(z, inset=0.0):
        t = (z - base_z) / (SHAFT_TOP - base_z)
        cx = 0.058 + 0.008 * smoothstep(0.1, 0.5, t)
        rx = 0.062 - 0.006 * smoothstep(0.1, 0.35, t) + 0.004 * smoothstep(0.7, 1.0, t) - inset
        ry = 0.037 + 0.003 * smoothstep(0.2, 1.0, t) + 0.006 * smoothstep(0.75, 1.0, t) - inset
        pts = []
        for k in range(ring_n):
            a = TAU * k / ring_n
            ca, sa = math.cos(a), math.sin(a)
            back = ca < 0
            n = 3.4 if back else 2.3
            front = 0.05 * (1 - smoothstep(base_z, base_z + 0.14, z)) ** 1.5 if ca > 0 else 0.0
            x = (rx + front) * math.copysign(abs(ca) ** (2 / n), ca)
            y = ry * math.copysign(abs(sa) ** (2 / n), sa)
            pts.append((cx + x, y, z))
        return pts

    for z in zs:
        shaft_secs.append(shaft_ring(z))
    top = SHAFT_TOP
    shaft_secs.append(shaft_ring(top + 0.003, 0.0015))
    shaft_secs.append(shaft_ring(top + 0.003, 0.0045))
    shaft_secs.append(shaft_ring(top - 0.004, 0.0055))
    shaft_secs.append(shaft_ring(top - 0.06, 0.0055))
    shaft = lib.loft("Shaft", shaft_secs, leather, cap_start=True, cap_end=True, sharp_angle=50)
    lib.set_mat(shaft, leather, lining)
    # 上端の内側（最後の 3 段）を裏地に
    last = len(shaft_secs)
    inner_from = (last - 3) * ring_n
    for p in shaft.data.polygons:
        if min(p.vertices) >= inner_from:
            p.material_index = 1
    lib.boolean(shaft, vamp, "UNION")

    # 屈曲じわ（母指球の上と足首の前）と、革のわずかな歪み
    def wrinkle(co, n):
        warp = lib.fbm(co * 18.0, 3) * 0.35
        vamp_mask = smoothstep(0.13, 0.17, co.x) * (1 - smoothstep(0.2, 0.235, co.x)) * smoothstep(0.05, 0.08, co.z)
        vamp_w = math.sin(TAU * (co.x * (55 + 25 * lib.fbm(co * 6.0, 2)) + warp)) * vamp_mask * max(0.0, n.z)
        ankle_mask = smoothstep(0.08, 0.12, co.z) * (1 - smoothstep(0.2, 0.25, co.z)) * max(0.0, n.x)
        ankle_w = math.sin(TAU * (co.z * 60 + warp + co.y * 8)) * ankle_mask
        return 0.0006 * vamp_w + 0.0008 * ankle_w + 0.0005 * lib.fbm(co * 35.0, 3)
    lib.displace(shaft, wrinkle)
    lib.shade(shaft, 50)
    upper = shaft
    parts.append(upper)

    surf = lib.Surface(upper)

    # ウェルトの縫い目
    outline = lib.resample(sole_outline(0.0035) + [sole_outline(0.0035)[0]], 150)
    wpts = [Vector((p.x, p.y, 0.0205)) for p in outline]
    parts.append(lib.stitches("WeltStitch", wpts, [Vector((0, 0, 1))] * len(wpts), thread, 0.0035, 0.0009, 0.35))

    # 爪先革の縫い目（甲を横切る線）：表面にレイを当てて沿わせる
    def seam(curve2d, from_dir, count, name, length=0.004):
        pts, nrm = [], []
        for x, y, z in lib.resample(curve2d, count):
            origin = Vector((x, y, z)) - Vector(from_dir) * 0.3
            loc, n = surf.hit(origin, from_dir)
            if loc is not None:
                pts.append(loc)
                nrm.append(n)
        return lib.stitches(name, pts, nrm, thread, length, 0.0008, 0.3)

    cap_curve = [(0.225 + 0.02 * (1 - (s / 1.0) ** 2), s * 0.06, 0.2) for s in [-1 + 2 * k / 20 for k in range(21)]]
    parts.append(seam(cap_curve, (0, 0, -1), 46, "CapSeam"))
    cap_curve2 = [(x - 0.006, y, z) for x, y, z in cap_curve]
    parts.append(seam(cap_curve2, (0, 0, -1), 46, "CapSeam2"))
    # かかと側面の縫い目（外側・内側）
    for side in (-1, 1):
        heel_curve = [(0.1 - 0.035 * smoothstep(0.0, 1.0, t), side * 0.2, base_z + 0.012 + 0.2 * t) for t in [k / 20 for k in range(21)]]
        parts.append(seam(heel_curve, (0, -side, 0), 40, f"HeelSeam{side}"))
    # 筒上端の縫い目
    rim = [(p[0], p[1], top - 0.012) for p in shaft_ring(top - 0.012)]
    rim_pts, rim_n = [], []
    for p in lib.resample(rim + [rim[0]], 110):
        loc, n = surf.nearest(p)
        rim_pts.append(loc)
        rim_n.append(n)
    parts.append(lib.stitches("RimStitch", rim_pts, rim_n, thread, 0.004, 0.0008, 0.35))

    # 紐穴（真鍮のハトメ）と靴紐の交差
    eyelets, eye_n = [], []
    rows = 7
    for i in range(rows):
        z = 0.14 + i * (SHAFT_TOP - 0.035 - 0.14) / (rows - 1)
        for side in (-1, 1):
            origin = (0.3, side * 0.013, z)
            loc, n = surf.hit(origin, (-1, 0, 0))
            if loc is not None:
                eyelets.append(loc)
                eye_n.append(n)

    def eyelet():
        return lib.lathe("Eyelet", [(0.0028, -0.0006), (0.0042, 0.0), (0.0046, 0.0008), (0.004, 0.0014), (0.0028, 0.0012)],
                         20, None, sharp_angle=40)
    parts.append(lib.instances("Eyelets", eyelets, eye_n, eyelet, brass))
    lace_mat = M.leather("lace", (0.06, 0.035, 0.02), rough=0.6, coat=0.0, grain=400.0, crease=0.0)
    lace_pts = []
    pairs = [(eyelets[2 * i], eyelets[2 * i + 1], eye_n[2 * i]) for i in range(len(eyelets) // 2)]
    for i, (a, bpt, n) in enumerate(pairs):
        lace_pts.append((a if i % 2 == 0 else bpt) + n * 0.0015)
        lace_pts.append((bpt if i % 2 == 0 else a) + n * 0.0035)
    lace_path = lib.catmull(lace_pts, 6)
    parts.append(lib.sweep("Lace", lace_path, lib.rounded_rect(1.0, 0.5, 0.24, 3), (0.0028, 0.0028), lace_mat, sharp_angle=70))
    # 余った紐の端（結び目からだらりと下がる）
    end = pairs[-1][1]
    for side, sway in ((-1, 0.02), (1, -0.015)):
        dangle = [end + Vector((0.004, side * 0.004, 0.002)), end + Vector((0.02, side * 0.018, 0.0)),
                  end + Vector((0.03, side * 0.03 + sway, -0.04)), end + Vector((0.032, side * 0.034 + sway, -0.085))]
        path = lib.catmull(dangle, 8)
        parts.append(lib.sweep(f"LaceEnd{side}", path, lib.rounded_rect(1.0, 0.5, 0.24, 3), (0.0028, 0.0028), lace_mat, sharp_angle=70))
        parts.append(lib.lathe(f"Aglet{side}", [(0.0, 0.0), (0.0024, 0.0), (0.0024, 0.012), (0.0, 0.013)], 12, M.dark_steel()))
        a = parts[-1]
        tip = path[-1]
        d = (path[-1] - path[-4]).normalized()
        a.matrix_world = Matrix.Translation(tip) @ Vector((0, 0, 1)).rotation_difference(d).to_matrix().to_4x4()

    # かかとの引き手（ループ）
    tab_path = lib.catmull([(0.002, 0.0, top - 0.03), (-0.002, 0.0, top - 0.005), (-0.004, 0.0, top + 0.012),
                            (0.0, 0.0, top + 0.024), (0.006, 0.0, top + 0.018), (0.008, 0.0, top + 0.0), (0.008, 0.0, top - 0.02)], 8)
    tab_off = shaft_ring(top)[ring_n // 2]
    tab_path = [Vector(p) + Vector((tab_off[0] + 0.001, 0, 0)) for p in tab_path]
    parts.append(lib.sweep("PullTab", tab_path, lib.rounded_rect(1.0, 0.22, 0.08, 2), (0.009, 0.009), leather, up=(0, 1, 0), sharp_angle=60))

    lib.group("Boot", parts, rot=(0, 0, math.radians(-32)))
    return {"fill": 0.88, "elevation": 14}


import items_b  # noqa: E402,F401
import items_c  # noqa: E402,F401
