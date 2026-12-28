"""外套・弓・巻物・毛皮・盾・薬草・籠手・杖・兜・首飾り。"""

import math

import bpy
from mathutils import Matrix, Vector

import lib
import materials as M
from items import item, smoothstep
from lib import TAU


def orient(obj, loc, direction, up=None):
    """物体の +Z を direction に向けて loc に置く。"""
    d = Vector(direction).normalized()
    q = Vector((0, 0, 1)).rotation_difference(d)
    obj.matrix_world = Matrix.Translation(loc) @ q.to_matrix().to_4x4()
    return obj


# ================================================================ 外套（布シミュレーションで垂らす）

def cloak(cloth_mat, lining_mat, trim_mat, metal_mat, seed, worn):
    scene = bpy.context.scene
    # 見えない肩（衝突体）
    body = lib.lathe("Body", [(0.0, 1.66), (0.06, 1.64), (0.075, 1.56), (0.17, 1.52), (0.225, 1.47), (0.235, 1.4),
                              (0.215, 1.25), (0.19, 1.05), (0.2, 0.85), (0.21, 0.6), (0.0, 0.6)], 48, None)
    body.data.transform(Matrix.Diagonal((1.0, 0.58, 1.0, 1.0)))
    body.modifiers.new("Collision", "COLLISION")
    body.collision.thickness_outer = 0.015
    body.collision.use_culling = False
    body.collision.use_normal = False
    body.hide_render = True

    # 初期形：首から裾へ広がる、前の開いた円錐
    rows, cols = 44, 72
    span = math.radians(285)
    verts, faces, uvs = [], [], []
    for i in range(rows):
        t = i / (rows - 1)
        z = 1.6 - 1.02 * t
        r = 0.085 + 0.2 * smoothstep(0.0, 0.14, t) + 0.34 * t
        for j in range(cols):
            a = math.pi / 2 - span / 2 + span * j / (cols - 1)
            # 前（-Y）が開くよう、背中（+Y）を中心に配置
            verts.append((r * math.cos(a + math.pi), r * math.sin(a), z))
    for i in range(rows - 1):
        for j in range(cols - 1):
            a, b = i * cols + j, i * cols + j + 1
            c, d = (i + 1) * cols + j + 1, (i + 1) * cols + j
            faces.append((a, b, c, d))
            uvs.append([(j / (cols - 1), 1 - i / (rows - 1)), (j / (cols - 1), 1 - (i + 1) / (rows - 1)),
                        ((j + 1) / (cols - 1), 1 - (i + 1) / (rows - 1)), ((j + 1) / (cols - 1), 1 - i / (rows - 1))])
    obj = lib.mesh_obj("Cloak", verts, faces, None, uvs=uvs)
    # 背中が +Y、開きが -Y になるよう回す
    obj.data.transform(Matrix.Rotation(-math.pi / 2, 4, "Z"))
    pin = obj.vertex_groups.new(name="pin")
    pin.add(list(range(cols)), 1.0, "REPLACE")
    cl = obj.modifiers.new("Cloth", "CLOTH")
    st = cl.settings
    st.quality = 10
    st.mass = 0.4
    st.tension_stiffness = 25
    st.compression_stiffness = 25
    st.shear_stiffness = 8
    st.bending_stiffness = 0.6 if not worn else 0.3
    st.air_damping = 1.5
    st.vertex_group_mass = "pin"
    cl.collision_settings.distance_min = 0.006
    cl.collision_settings.use_self_collision = True
    cl.collision_settings.self_distance_min = 0.004
    cl.point_cache.frame_start = 1
    cl.point_cache.frame_end = 70
    scene.frame_start = 1
    scene.frame_end = 70
    for f in range(1, 71):
        scene.frame_set(f)
    lib.apply_all(obj)
    scene.frame_set(1)
    bpy.data.objects.remove(body, do_unlink=True)

    # 裾と前立てを縁取り（面単位でマテリアルを変える）
    lib.set_mat(obj, cloth_mat, trim_mat, lining_mat, lining_mat)
    for p in obj.data.polygons:
        vi = p.index
        i, j = divmod(vi, cols - 1)
        if i >= rows - 4 or j < 2 or j >= cols - 3:
            p.material_index = 1
    if worn:
        # 裾のほつれ：縁の頂点をまばらに持ち上げ・欠けさせる
        rnd = lib.rng(seed)
        me = obj.data
        for idx in range((rows - 1) * cols, rows * cols):
            me.vertices[idx].co.z += rnd.uniform(0.0, 0.03)
    lib.solidify(obj, 0.01, -1.0, True, 2, 1, even=False)
    lib.subsurf(obj, 1)
    lib.apply_all(obj)
    lib.shade(obj, 80)

    # 立ち襟（首回りの巻き）と留め具
    collar_pts = []
    for k in range(60):
        a = math.radians(-160 + 320 * k / 59) - math.pi / 2
        collar_pts.append((0.098 * math.cos(a), 0.098 * math.sin(a) * 0.9, 1.598))
    collar = lib.sweep("Collar", collar_pts, lib.superellipse(1.0, 1.0, 2.4, 16), (0.014, 0.022), cloth_mat, up=(0, 0, 1))
    clasps = []
    for side in (-1, 1):
        a = math.radians(-160 if side < 0 else 160) - math.pi / 2
        loc = Vector((0.1 * math.cos(a) * 1.0, 0.1 * math.sin(a) * 0.85 - 0.028, 1.6))
        disc = lib.lathe(f"Clasp{side}", [(0.0, 0.0), (0.03, 0.0), (0.034, 0.004), (0.034, 0.01), (0.026, 0.016), (0.012, 0.018), (0.0, 0.02)],
                         48, metal_mat, axis="Y", sharp_angle=30)
        disc.data.transform(Matrix.Rotation(math.pi, 4, "Z"))
        lib.xform(disc, loc=loc)
        clasps.append(disc)
    chain_pts = [clasps[0].location + Vector((0.0, -0.012, -0.006)), Vector((0.0, -0.13, 1.575)), clasps[1].location + Vector((0.0, -0.012, -0.006))]
    chain_path = lib.catmull(chain_pts, 12)
    links = []
    link_len = 0.018
    path = lib.resample(chain_path, max(4, int(sum((b - a).length for a, b in zip(chain_path, chain_path[1:])) / link_len)))
    for k in range(len(path) - 1):
        a, b = path[k], path[k + 1]
        mid = (a + b) / 2
        d = (b - a).normalized()
        lnk = lib.sweep(f"Link{k}", [(0.006 * math.cos(t), 0.0, 0.011 * math.sin(t)) for t in (TAU * s / 16 for s in range(16))],
                        None, 0.0018, metal_mat, closed_path=True)
        m = Matrix.Translation(mid) @ Vector((0, 0, 1)).rotation_difference(d).to_matrix().to_4x4() @ Matrix.Rotation(k * math.pi / 2, 4, "Z")
        lnk.matrix_world = m
        links.append(lnk)
    lib.group("CloakG", [obj, collar, *clasps, *links], rot=(0, 0, math.radians(180 + 32)))
    return {"fill": 0.88, "elevation": 10}


@item
def cloakOld():
    wool = M.cloth("wool_old", (0.2, 0.18, 0.15), 260.0, 0.9, 0.95)
    lining = M.cloth("lining_old", (0.12, 0.1, 0.08), 400.0, 0.6)
    trim = M.cloth("trim_old", (0.16, 0.14, 0.11), 200.0, 0.9)
    return cloak(wool, lining, trim, M.metal("iron_clasp", (0.3, 0.29, 0.28), 0.45, grime=(0.05, 0.04, 0.03)), 3, True)


@item
def cloakNew():
    wool = M.cloth("wool_navy", (0.03, 0.05, 0.14), 300.0, 0.45, 0.85)
    lining = M.cloth("silk_red", (0.32, 0.02, 0.035), 600.0, 0.4, 0.45)
    trim = M.cloth("trim_gold", (0.62, 0.42, 0.14), 500.0, 0.5, 0.45)
    return cloak(wool, lining, trim, M.gold(), 5, False)


# ================================================================ 弓

@item
def bow():
    wood = M.wood("bow_wood", (0.36, 0.2, 0.09), (0.14, 0.07, 0.03), 0.4, ring=22.0, varnish=0.5, uv=True)
    horn = M.leather("horn", (0.025, 0.018, 0.012), 0.2, 0.8, 600.0, 0.0, (0.05, 0.035, 0.02))
    grip_mat = M.leather("bow_grip", (0.1, 0.05, 0.022), 0.5, 0.2, 300.0, 0.4)

    def limb_point(t):
        r = max(0.0, (abs(t) - 0.68) / 0.32)
        x = -0.14 * (1 - t * t) + 0.11 * r ** 2
        z = 0.86 * t - math.copysign(0.03 * r ** 2, t)
        return Vector((x, 0.0, z))

    ts = [-1 + 2 * k / 240 for k in range(241)]
    path = [limb_point(t) for t in ts]
    prof = lib.rounded_rect(1.0, 1.0, 0.32, 3)

    def size(u):
        t = abs(2 * u - 1)
        grip = 1 - smoothstep(0.1, 0.2, t)
        th = 0.018 + 0.016 * (1 - t) ** 0.8 + 0.02 * grip
        w = 0.02 + 0.03 * (1 - t) ** 0.7 + 0.004 * grip
        return (th, w)
    limb = lib.sweep("Limb", path, prof, size, wood, up=(0, 1, 0), sharp_angle=50)
    # 握りの革巻き
    grip_path = [limb_point(t) for t in [-0.13 + 0.26 * k / 40 for k in range(41)]]
    grip = lib.sweep("Grip", grip_path, prof, lambda u: (0.056, 0.064), grip_mat, up=(0, 1, 0), sharp_angle=50)
    # 両端の角の弭（ゆはず）
    tips = []
    for sgn in (-1, 1):
        t0 = sgn * 0.96
        p0, p1 = limb_point(t0), limb_point(sgn * 1.0)
        tip = lib.lathe(f"Nock{sgn}", [(0.0, 0.0), (0.014, 0.0), (0.016, 0.02), (0.012, 0.045), (0.006, 0.06), (0.0, 0.065)], 24, horn, sharp_angle=35)
        orient(tip, p0, p1 - p0)
        tips.append(tip)
    # 弦（中央に巻き補強）
    top, bot = limb_point(0.985), limb_point(-0.985)
    string = lib.sweep("String", [bot, top], None, 0.0028, M.twine("bowstring", (0.85, 0.82, 0.74)))
    mid = (top + bot) / 2
    serving = lib.sweep("Serving", [mid - Vector((0, 0, 0.09)), mid + Vector((0, 0, 0.09))], None, 0.0042, M.twine("serving", (0.12, 0.1, 0.08)))
    # 矢（弦につがえ、握りの横を抜ける）
    shaft_mat = M.wood("arrow_wood", (0.55, 0.38, 0.2), (0.3, 0.18, 0.08), 0.45, axis="X", ring=40.0, varnish=0.2)
    ay = -0.035
    nock_x = mid.x
    arrow = lib.sweep("Arrow", [Vector((nock_x - 0.005, ay, 0.02)), Vector((-0.66, ay, 0.02))], None, 0.0055, shaft_mat)
    nock = lib.lathe("ArrowNock", [(0.0, 0.0), (0.007, 0.0), (0.007, 0.018), (0.0, 0.018)], 16, horn)
    orient(nock, Vector((nock_x - 0.012, ay, 0.02)), Vector((1, 0, 0)))
    head_pts = [(0.0, 0.0), (0.035, -0.022), (0.105, 0.0), (0.035, 0.022)]
    head = lib.extrude("Broadhead", [(x, y) for x, y in head_pts], 0.004, M.metal("arrow_steel", (0.55, 0.56, 0.58), 0.25), 0.0, plane="XZ")
    head.data.transform(Matrix.Rotation(math.pi, 4, "Z"))
    lib.xform(head, loc=(-0.655, ay, 0.02))
    ferrule = lib.lathe("HeadFerrule", [(0.0, 0.0), (0.0075, 0.0), (0.006, 0.03), (0.0, 0.032)], 16, M.dark_steel())
    orient(ferrule, Vector((-0.63, ay, 0.02)), Vector((-1, 0, 0)))
    vanes = []
    feather = M.feather("fletch", (0.78, 0.74, 0.68), (0.2, 0.15, 0.12))
    for k in range(3):
        rot = TAU * k / 3 + 0.3
        verts, faces, uvs = [], [], []
        L = 0.13
        n_seg = 14
        for i in range(n_seg + 1):
            u = i / n_seg
            h = 0.028 * math.sin(math.pi * min(1.0, u * 1.25)) ** 0.8 * (1 - 0.3 * u)
            x0 = nock_x - 0.03 - u * L
            for jj, hh in enumerate((0.0, h)):
                d = 0.0055 + hh
                verts.append((x0, ay + d * math.cos(rot), 0.02 + d * math.sin(rot)))
        for i in range(n_seg):
            a, b = i * 2, i * 2 + 1
            faces.append((a, a + 2, b + 2, b))
            uvs.append([(0.5, i / n_seg), (0.5, (i + 1) / n_seg), (1.0, (i + 1) / n_seg), (1.0, i / n_seg)])
        v = lib.mesh_obj(f"Vane{k}", verts, faces, feather, uvs=uvs)
        lib.solidify(v, 0.0008, 0.0)
        vanes.append(v)
    lib.group("Bow", [limb, grip, *tips, string, serving, arrow, nock, head, ferrule, *vanes],
              rot=(0, math.radians(-42), math.radians(14)))
    return {"fill": 0.9, "elevation": 8}


# ================================================================ 巻物

@item
def scroll():
    W = 0.78
    flat = 0.5
    r0 = 0.055
    turns = 2.3
    step = 0.009
    roll_len = sum(r0 - step * a / TAU for a in [TAU * turns * k / 400 for k in range(400)]) * TAU * turns / 400
    total = flat + 2 * roll_len
    rows = 360
    cols = 48

    def sheet_point(s):
        if s < roll_len:  # 下の巻き
            d = roll_len - s
            a = 0.0
            acc = 0.0
            while acc < d and a < TAU * turns:
                r = r0 - step * a / TAU
                acc += r * 0.01
                a += 0.01
            r = r0 - step * a / TAU
            c = Vector((0.0, r0, -flat / 2))
            return c + Vector((0.0, -r * math.cos(a), -r * math.sin(a)))
        if s > roll_len + flat:
            d = s - roll_len - flat
            a = 0.0
            acc = 0.0
            while acc < d and a < TAU * turns:
                r = r0 - step * a / TAU
                acc += r * 0.01
                a += 0.01
            r = r0 - step * a / TAU
            c = Vector((0.0, r0, flat / 2))
            return c + Vector((0.0, -r * math.cos(a), r * math.sin(a)))
        return Vector((0.0, 0.0, s - roll_len - flat / 2))

    spine = [sheet_point(total * i / (rows - 1)) for i in range(rows)]
    verts, faces, uvs = [], [], []
    for i, p in enumerate(spine):
        for j in range(cols):
            x = -W / 2 + W * j / (cols - 1)
            wob = 0.004 * math.sin(i * 0.05 + j * 0.3) * (1 if abs(p.z) < flat / 2 - 0.01 else 0)
            verts.append((p.x + x, p.y + wob, p.z))
    for i in range(rows - 1):
        for j in range(cols - 1):
            a, b = i * cols + j, i * cols + j + 1
            faces.append((a, b, b + cols, a + cols))
            uvs.append([(j / (cols - 1), i / (rows - 1)), ((j + 1) / (cols - 1), i / (rows - 1)),
                        ((j + 1) / (cols - 1), (i + 1) / (rows - 1)), (j / (cols - 1), (i + 1) / (rows - 1))])
    v0 = roll_len / total
    v1 = (roll_len + flat) / total
    paper = M.parchment("scroll_paper", (0.84, 0.74, 0.55), True, box=(0.1, 0.9, v0 + 0.04, v1 - 0.12), lines=150.0)
    sheet = lib.mesh_obj("Sheet", verts, faces, paper, uvs=uvs)
    lib.solidify(sheet, 0.0025, 0.0)

    wood = M.wood("rod_wood", (0.28, 0.14, 0.06), (0.1, 0.05, 0.02), 0.35, axis="X", ring=30.0, varnish=0.6)
    parts = [sheet]
    for zc in (-flat / 2, flat / 2):
        rod = lib.lathe(f"Rod{zc}", [(0.0, -W / 2 - 0.05), (0.02, -W / 2 - 0.05), (0.02, W / 2 + 0.05), (0.0, W / 2 + 0.05)], 32, wood, axis="X")
        lib.xform(rod, loc=(0, r0, zc))
        parts.append(rod)
        for sgn in (-1, 1):
            fin = lib.lathe(f"Finial{zc}{sgn}", [(0.0, 0.0), (0.03, 0.0), (0.034, 0.008), (0.026, 0.02), (0.03, 0.035), (0.036, 0.05),
                                                 (0.028, 0.07), (0.012, 0.085), (0.0, 0.088)], 40, wood, sharp_angle=30)
            orient(fin, Vector((sgn * (W / 2 + 0.045), r0, zc)), Vector((sgn, 0, 0)))
            parts.append(fin)
    # 封蝋と紐
    wax_mat = M.wax("scroll_wax", (0.45, 0.02, 0.03))
    seal = lib.lathe("Seal", [(0.0, 0.0), (0.055, 0.0), (0.06, 0.004), (0.058, 0.01), (0.045, 0.014), (0.03, 0.012),
                              (0.02, 0.016), (0.0, 0.017)], 64, wax_mat, sharp_angle=40)
    lib.displace(seal, lambda co, n: 0.003 * lib.fbm(co * 40, 3, seed=4) + 0.004 * max(0.0, math.sin(math.atan2(co.y, co.x) * 7)) * smoothstep(0.045, 0.06, math.hypot(co.x, co.y)))
    orient(seal, Vector((0.12, -0.004, -flat / 2 + 0.05)), Vector((0, -1, 0)))
    ribbon_mat = M.cloth("ribbon", (0.5, 0.04, 0.05), 500.0, 0.5, 0.5)
    ribbons = []
    for k, dx in enumerate((-0.012, 0.014)):
        pts = [(0.12 + dx, 0.004, -flat / 2 + 0.05), (0.12 + dx * 2, -0.004, -flat / 2 - 0.02), (0.12 + dx * 3.5, -0.06, -flat / 2 - 0.07),
               (0.12 + dx * 5, -0.07, -flat / 2 - 0.16)]
        ribbons.append(lib.sweep(f"Ribbon{k}", lib.catmull(pts, 10), lib.rounded_rect(1.0, 0.12, 0.05, 2), (0.018, 0.018), ribbon_mat, up=(0, -1, 0)))
    parts += [seal, *ribbons]
    lib.group("Scroll", parts, rot=(math.radians(-12), math.radians(-28), math.radians(18)))
    return {"fill": 0.9, "elevation": 12}


# ================================================================ 毛皮

def pelt_outline(n=240, seed=2):
    bumps = [(math.radians(40), 0.22, 0.2), (math.radians(140), 0.22, 0.2), (math.radians(-40), 0.2, 0.2), (math.radians(-140), 0.2, 0.2),
             (math.radians(90), 0.14, 0.28), (math.radians(-90), 0.1, 0.18)]
    pts = []
    for k in range(n):
        a = TAU * k / n
        r = 0.42
        for c, h, w in bumps:
            d = math.atan2(math.sin(a - c), math.cos(a - c))
            r += h * math.exp(-(d / w) ** 2 * 3)
        r += 0.025 * lib.fbm(Vector((math.cos(a) * 3, math.sin(a) * 3, seed)), 3)
        pts.append((r * math.cos(a) * 1.0, r * math.sin(a) * 1.25))
    return pts


@item
def hide():
    outline = pelt_outline()
    leather_top = M.suede("pelt_skin", (0.3, 0.18, 0.1))
    under = M.suede("pelt_under", (0.62, 0.46, 0.3))
    fur_mat = M.fur("pelt_fur", (0.22, 0.12, 0.06), (0.58, 0.44, 0.3))
    pelt = lib.grid_in_outline("Pelt", outline, 0.012, leather_top)
    edge = [Vector((x, y, 0)) for x, y in outline]

    def lift(co, n):
        d = min((Vector((co.x, co.y, 0)) - e).length for e in edge[::3])
        curl = 0.07 * math.exp(-d / 0.045)
        wave = 0.03 * lib.fbm(co * 2.5, 3, seed=2) + 0.008 * lib.fbm(co * 9, 2, seed=5)
        return curl + wave
    lib.displace(pelt, lift)
    lib.set_mat(pelt, leather_top, under)
    lib.solidify(pelt, 0.01, -1.0, True, 1, 1)
    lib.apply_all(pelt)
    lib.shade(pelt, 60)
    top = pelt.vertex_groups.new(name="top")
    top_verts = set()
    for p in pelt.data.polygons:
        if p.material_index == 0:
            top_verts.update(p.vertices)
    top.add(list(top_verts), 1.0, "REPLACE")
    pelt.data.materials.append(fur_mat)
    try:
        mod = pelt.modifiers.new("Fur", "PARTICLE_SYSTEM")
        st = mod.particle_system.settings
        st.type = "HAIR"
        st.count = 14000
        st.use_advanced_hair = True
        st.normal_factor = 0.022
        st.object_align_factor = (0.0, 0.03, 0.0)
        st.hair_length = 0.045
        st.child_type = "INTERPOLATED"
        st.rendered_child_count = 14
        st.child_percent = 3
        st.clump_factor = 0.65
        st.clump_shape = 0.3
        st.roughness_1 = 0.006
        st.roughness_2 = 0.01
        st.roughness_2_size = 1.0
        st.roughness_endpoint = 0.01
        st.kink = "NO"
        st.root_radius = 1.0
        st.tip_radius = 0.0
        st.radius_scale = 0.0012
        st.material_slot = "pelt_fur"
        mod.particle_system.vertex_group_density = "top"
        mod.particle_system.seed = 3
    except Exception as e:  # noqa: BLE001
        print("[icons] fur unavailable:", e)
    lib.group("Hide", [pelt], rot=(math.radians(38), 0, math.radians(18)))
    return {"fill": 0.9, "elevation": 12}


# ================================================================ 盾

def shield_outline(n=90):
    right = []
    for k in range(n + 1):
        t = k / n
        z = 0.45 - 1.0 * t
        x = 0.42 * max(0.0, 1 - t ** 2.1) ** 0.62
        right.append((x, z))
    top = [(0.42 * (1 - 2 * k / 40), 0.45 + 0.025 * (1 - (1 - 2 * k / 40) ** 2)) for k in range(1, 40)]
    left = [(-x, z) for x, z in reversed(right[:-1])]
    return right[:-1] + [(0.0, -0.55)] + left + top


@item
def shield():
    outline = shield_outline()
    wood = M.wood("shield_wood", (0.32, 0.2, 0.1), (0.12, 0.07, 0.035), 0.6, axis="Z", ring=14.0, varnish=0.0)
    paint = M.painted("heraldry", ((0.04, 0.1, 0.32), (0.42, 0.03, 0.04)), (0.28, 0.18, 0.09), 0.02)
    steel = M.metal("rim_steel", (0.5, 0.51, 0.53), 0.3, grime=(0.04, 0.035, 0.03))

    def bend(x, z):
        return Vector((x, -0.1 + 0.1 * (x / 0.42) ** 2 - 0.02 * (1 - ((z + 0.05) / 0.5) ** 2), z))
    face = lib.grid_in_outline("ShieldFace", [(x, z) for x, z in outline], 0.012, paint)
    for v in face.data.vertices:
        v.co = bend(v.co.x, v.co.y)
    face.data.update()
    lib.set_mat(face, paint, wood)
    lib.solidify(face, 0.03, 1.0, True, 1, 1)
    lib.apply_all(face)
    lib.shade(face, 50)
    # 縁金（外形に沿った U 字の金具）
    ring = lib.resample([Vector((x, z, 0)) for x, z in outline] + [Vector((outline[0][0], outline[0][1], 0))], 240)
    rim_path = []
    for p in ring:
        q = bend(p.x * 1.0, p.y)
        rim_path.append(q + Vector((0, 0.015, 0)))
    rim = lib.sweep("Rim", rim_path, lib.rounded_rect(1.0, 1.0, 0.35, 3), (0.028, 0.05), steel, closed_path=True, up=(0, 1, 0), sharp_angle=50)
    surf = lib.Surface(face)
    # 鋲
    rivets = []
    inset = lib.resample([Vector((x * 0.9, z * 0.93 - 0.01, 0)) for x, z in outline] + [Vector((outline[0][0] * 0.9, outline[0][1] * 0.93 - 0.01, 0))], 30)
    pos, nrm = [], []
    for p in inset[:-1]:
        loc, n = surf.hit(Vector((p.x, -1.0, p.y)), Vector((0, 1, 0)))
        if loc is not None:
            pos.append(loc)
            nrm.append(n)

    def rivet():
        return lib.lathe("Rivet", [(0.0, -0.002), (0.013, -0.002), (0.012, 0.004), (0.008, 0.009), (0.0, 0.011)], 20, None, sharp_angle=60)
    rivets.append(lib.instances("Rivets", pos, nrm, rivet, steel))
    # 中央の八芒星（真鍮、稜の立った浮き彫り）
    star = []
    for k in range(16):
        a = TAU * k / 16 + math.pi / 2
        r = 0.13 if k % 2 == 0 else 0.052
        star.append((r * math.cos(a), r * math.sin(a)))
    boss_loc, boss_n = surf.hit(Vector((0.0, -1.0, 0.02)), Vector((0, 1, 0)))
    # 稜線を持つ星形を、中心の頂点からの扇で組む
    verts = [(0, 0, 0.032)] + [(x, y, 0.0) for x, y in star] + [(x * 0.92, y * 0.92, 0.006) for x, y in star]
    faces = []
    for k in range(16):
        k2 = (k + 1) % 16
        faces.append((0, 17 + k, 17 + k2))
        faces.append((17 + k, 1 + k, 1 + k2, 17 + k2))
    emblem = lib.mesh_obj("Emblem", verts, faces, M.gold(), sharp_angle=20)
    orient(emblem, boss_loc, boss_n)
    lib.group("Shield", [face, rim, *rivets, emblem], rot=(math.radians(4), math.radians(-6), math.radians(24)))
    return {"fill": 0.88, "elevation": 10}


# ================================================================ 薬草の束

def leaf_mesh(name, length, width, fold, droop, mat, seed):
    nl, nw = 16, 9
    verts, faces, uvs = [], [], []
    for i in range(nl):
        v = i / (nl - 1)
        w = width * math.sin(math.pi * min(1.0, v * 1.05)) ** 0.8 * (1 - 0.35 * v)
        for j in range(nw):
            u = j / (nw - 1)
            s = (u - 0.5) * 2
            x = s * w
            z = abs(s) * w * fold + (1 - math.cos(v * 1.4)) * droop
            serr = 0.0015 * math.sin(v * 60) * abs(s) ** 4
            verts.append((x + serr * s, v * length, z))
    for i in range(nl - 1):
        for j in range(nw - 1):
            a = i * nw + j
            faces.append((a, a + 1, a + 1 + nw, a + nw))
            uvs.append([(j / (nw - 1), i / (nl - 1)), ((j + 1) / (nw - 1), i / (nl - 1)),
                        ((j + 1) / (nw - 1), (i + 1) / (nl - 1)), (j / (nw - 1), (i + 1) / (nl - 1))])
    obj = lib.mesh_obj(name, verts, faces, mat, uvs=uvs, sharp_angle=25)
    lib.solidify(obj, 0.0008, 0.0)
    return obj


@item
def herb():
    rnd = lib.rng(9)
    leaf_mat = M.leaf("herb_leaf", (0.1, 0.26, 0.07))
    stem_mat = M.leaf("herb_stem", (0.16, 0.26, 0.08))
    parts = []
    stems = []
    for k in range(9):
        a = TAU * k / 9 + rnd.uniform(-0.3, 0.3)
        spread = rnd.uniform(0.1, 0.24)
        h = rnd.uniform(0.42, 0.62)
        pts = [Vector((0.012 * math.cos(a), 0.012 * math.sin(a), -0.22)), Vector((0.01 * math.cos(a), 0.01 * math.sin(a), 0.05)),
               Vector((spread * 0.4 * math.cos(a), spread * 0.4 * math.sin(a) * 0.5, h * 0.45)),
               Vector((spread * math.cos(a), spread * math.sin(a) * 0.5, h))]
        path = lib.catmull(pts, 10)
        stems.append(path)
        parts.append(lib.sweep(f"Stem{k}", path, None, lambda u: 0.0045 * (1 - 0.55 * u), stem_mat))
        # 葉：互生。付け根で茎に接し、外へ開く
        pts_n, tans, nrms = lib.frames_along(path)
        for i in range(6, len(path) - 1, 3):
            p = pts_n[i]
            t = tans[i]
            side = Vector((math.cos(a + i * 2.4), math.sin(a + i * 2.4), 0.0))
            out = (side - t * side.dot(t)).normalized()
            ln = rnd.uniform(0.1, 0.15) * (1 - 0.45 * (i / len(path)))
            lf = leaf_mesh(f"Leaf{k}_{i}", ln, ln * 0.3, 0.3, 0.025, leaf_mat, k * 100 + i)
            direction = (out * 0.85 + t * 0.5).normalized()
            q = Vector((0, 1, 0)).rotation_difference(direction)
            lf.matrix_world = Matrix.Translation(p) @ q.to_matrix().to_4x4()
            parts.append(lf)
    # 花（小さな白い房）
    petal_mat = M.matte("petal", (0.82, 0.8, 0.7), 0.5)
    petal_mat.node_tree.nodes["Principled BSDF"].inputs["Subsurface Weight"].default_value = 0.4
    for k in (0, 3, 5):
        tip = stems[k][-1]
        for f in range(12):
            off = Vector((rnd.uniform(-0.03, 0.03), rnd.uniform(-0.02, 0.02), rnd.uniform(-0.01, 0.015)))
            flower = []
            for p in range(5):
                pa = TAU * p / 5
                ptl = lib.uv_sphere(f"Petal{k}_{f}_{p}", 0.006, petal_mat, 8, 6, scale=(1.0, 0.6, 0.3))
                ptl.location = tip + off + Vector((math.cos(pa) * 0.006, math.sin(pa) * 0.006, 0))
                ptl.rotation_euler = (0, 0, pa)
                flower.append(ptl)
            ctr = lib.uv_sphere(f"Ctr{k}_{f}", 0.003, M.matte("pollen", (0.7, 0.55, 0.15), 0.6), 8, 6)
            ctr.location = tip + off + Vector((0, 0, 0.002))
            parts.extend(flower + [ctr])
    # 麻紐で束ねる
    tw = M.twine()
    for w in range(4):
        z = -0.03 + w * 0.012
        loop = [(0.03 * math.cos(TAU * s / 40), 0.03 * math.sin(TAU * s / 40), z + 0.002 * math.sin(TAU * s / 40)) for s in range(40)]
        parts.append(lib.sweep(f"Tie{w}", loop, None, 0.004, tw, closed_path=True))
    for k, (dx, dz) in enumerate(((0.05, -0.12), (0.075, -0.09))):
        pts = [Vector((0.03, -0.004, 0.0)), Vector((0.045, -0.01, -0.02)), Vector((dx, -0.02, dz))]
        parts.append(lib.sweep(f"TieEnd{k}", lib.catmull(pts, 8), None, 0.0038, tw))
    # 茎の切り口
    for k, path in enumerate(stems):
        cap = lib.uv_sphere(f"Cut{k}", 0.0045, M.matte("cut", (0.45, 0.5, 0.25), 0.7), 10, 6, scale=(1, 1, 0.15))
        cap.location = path[0]
        parts.append(cap)
    lib.group("Herb", parts, rot=(math.radians(8), math.radians(-38), math.radians(10)))
    return {"fill": 0.9, "elevation": 10}


# ================================================================ 籠手

def lame(name, center, axis, radius, length, arc=(200, 340), mat=None, flare=1.0, ridge=0.0, squash=1.0):
    """指や手の甲を覆う一枚の小札（弧状の板、縁は丸めて返す）。"""
    axis = Vector(axis).normalized()
    ref = Vector((0, -1, 0))
    side = ref.cross(axis).normalized()
    back = axis.cross(side).normalized()
    secs = []
    n_len = 6
    for i in range(n_len):
        v = i / (n_len - 1)
        r = radius * (1 + (flare - 1) * v)
        sec = []
        for k in range(15):
            a = math.radians(arc[0] + (arc[1] - arc[0]) * k / 14)
            rr = r * (1 + ridge * max(0.0, math.cos(a - math.radians(270))) ** 16)
            sec.append(center + axis * (v * length) + side * (math.cos(a) * rr) + back * (-math.sin(a) * rr * squash))
        secs.append(sec)
    cols = [list(s) for s in zip(*secs)]
    obj = lib.loft(name, cols, mat, closed=False, sharp_angle=60)
    lib.solidify(obj, 0.0022, 1.0)
    lib.bevel(obj, 0.0009, 2, 40)
    return obj


@item
def gauntlet():
    steel = M.metal("gauntlet_steel", (0.62, 0.63, 0.65), 0.18, scratches=1.0, grime=(0.05, 0.045, 0.04))
    brass = M.brass()
    glove = M.leather("glove", (0.09, 0.05, 0.025), 0.55, 0.1, 260.0, 0.6)
    parts = []
    # 袖口：広がる円錐の殻と、巻き返した縁
    cuff_prof = [(0.058, 0.0), (0.064, -0.04), (0.076, -0.09), (0.092, -0.14), (0.1, -0.165), (0.105, -0.176), (0.102, -0.183),
                 (0.096, -0.179), (0.094, -0.17), (0.086, -0.14), (0.071, -0.09), (0.06, -0.04), (0.055, 0.0)]
    cuff = lib.lathe("Cuff", cuff_prof, 96, steel, sharp_angle=50)
    cuff.data.transform(Matrix.Diagonal((1.0, 0.78, 1.0, 1.0)))
    band = lib.lathe("CuffBand", [(0.086, -0.142), (0.094, -0.144), (0.098, -0.152), (0.094, -0.16), (0.086, -0.162)], 96, brass, sharp_angle=40)
    band.data.transform(Matrix.Diagonal((1.0, 0.78, 1.0, 1.0)))
    band.data.transform(Matrix.Diagonal((1.03, 1.03, 1.0, 1.0)))
    parts += [cuff, band]
    for i, z in enumerate((0.0, 0.026)):
        w = lib.lathe(f"Wrist{i}", [(0.056, z - 0.002), (0.06, z), (0.061, z + 0.02), (0.058, z + 0.03), (0.054, z + 0.028)], 72, steel, sharp_angle=50)
        w.data.transform(Matrix.Diagonal((1.0, 0.72, 1.0, 1.0)))
        parts.append(w)
    # 手の芯（革手袋）
    palm = lib.lathe("Palm", [(0.0, 0.03), (0.05, 0.03), (0.056, 0.08), (0.054, 0.13), (0.048, 0.16), (0.0, 0.165)], 48, glove, sharp_angle=60)
    palm.data.transform(Matrix.Diagonal((1.0, 0.5, 1.0, 1.0)))
    parts.append(palm)
    # 手の甲の板（3 枚、下から上へ重ねる）
    for i, (z, r) in enumerate(((0.055, 0.056), (0.09, 0.057), (0.122, 0.055))):
        parts.append(lame(f"Back{i}", Vector((0, -0.002, z)), (0, 0, 1), r, 0.042, (190, 350), steel, 1.0, 0.03 if i == 2 else 0.0, 0.5))
    # 拳の板（中央に稜）
    parts.append(lame("Knuckle", Vector((0, -0.004, 0.155)), (0, 0.15, 1), 0.056, 0.028, (190, 350), brass, 0.98, 0.12, 0.55))
    # 指：4 本、各 4 枚の小札。少し内へ曲げる
    fingers = [(-0.037, 0.1, -0.16), (-0.0125, 0.118, -0.05), (0.0125, 0.112, 0.05), (0.036, 0.09, 0.15)]
    for f, (x, ln, spread) in enumerate(fingers):
        p = Vector((x, -0.004, 0.175))
        d = Vector((spread, 0.0, 1.0)).normalized()
        path = [p.copy()]
        for seg in range(4):
            d = (Matrix.Rotation(math.radians(-(4 + seg * 3)), 3, "X") @ d).normalized()
            p = p + d * (ln / 4)
            path.append(p.copy())
        parts.append(lib.sweep(f"FingerGlove{f}", lib.catmull(path, 4), None, lambda u: 0.0105 * (1 - 0.25 * u), glove))
        for seg in range(4):
            a, b = path[seg], path[seg + 1]
            last = seg == 3
            parts.append(lame(f"F{f}_{seg}", a - (b - a).normalized() * 0.003, b - a, 0.0125 * (1 - 0.05 * seg), (b - a).length + 0.004,
                              (180, 360), steel, 0.8 if last else 0.97, 0.0, 1.0))
    # 親指
    tp = Vector((0.05, 0.004, 0.06))
    td = Vector((0.75, 0.25, 0.6)).normalized()
    tpath = [tp.copy()]
    for seg in range(3):
        td = (Matrix.Rotation(math.radians(-10), 3, "Y") @ td).normalized()
        tp = tp + td * 0.03
        tpath.append(tp.copy())
    parts.append(lib.sweep("ThumbGlove", lib.catmull(tpath, 4), None, 0.012, glove))
    for seg in range(3):
        a, b = tpath[seg], tpath[seg + 1]
        parts.append(lame(f"T{seg}", a - (b - a).normalized() * 0.003, b - a, 0.0135, (b - a).length + 0.004, (180, 360), steel, 0.85 if seg == 2 else 0.97))
    lib.group("Gauntlet", parts, rot=(math.radians(12), math.radians(14), math.radians(28)))
    return {"fill": 0.88, "elevation": 10}


# ================================================================ 杖

@item
def staff():
    bark = M.bark("staff_bark", (0.2, 0.12, 0.065))
    brass = M.brass()
    ctrl = [Vector((0.02, 0.0, -1.0)), Vector((-0.02, 0.01, -0.6)), Vector((0.015, -0.01, -0.2)), Vector((-0.01, 0.01, 0.2)), Vector((0.0, 0.0, 0.5))]
    path = lib.catmull(ctrl, 60)

    def radius(u):
        knot = sum(0.35 * math.exp(-((u - c) / 0.012) ** 2) for c in (0.18, 0.41, 0.63, 0.77))
        return 0.026 * (1 + knot) * (1.08 - 0.18 * u)
    shaft = lib.sweep("Shaft", path, None, radius, bark)
    lib.displace(shaft, lambda co, n: 0.004 * lib.fbm(co * Vector((30, 30, 4)), 4, seed=3))
    parts = [shaft]
    # 真鍮の帯と、握りの革帯
    for z in (-0.33, -0.05, 0.47):
        idx = min(range(len(path)), key=lambda i: abs(path[i].z - z))
        c = path[idx]
        b = lib.lathe(f"Band{z}", [(0.029, -0.018), (0.034, -0.014), (0.036, 0.0), (0.034, 0.014), (0.029, 0.018)], 48, brass, sharp_angle=35)
        orient(b, c, path[min(idx + 1, len(path) - 1)] - path[max(idx - 1, 0)])
        parts.append(b)
    wrap = []
    for k in range(401):
        u = k / 400
        z = -0.3 + 0.24 * u
        idx = min(range(len(path)), key=lambda i: abs(path[i].z - z))
        c = path[idx]
        a = u * TAU * 11
        wrap.append(c + Vector((0.031 * math.cos(a), 0.031 * math.sin(a), 0.0)))
    parts.append(lib.sweep("Wrap", wrap, lib.rounded_rect(1.0, 0.3, 0.12, 2), (0.011, 0.011), M.leather("staff_wrap", (0.12, 0.07, 0.035), 0.55, 0.1)))
    fer = lib.lathe("Ferrule", [(0.0, -1.1), (0.012, -1.095), (0.03, -1.02), (0.031, -0.98), (0.0, -0.98)], 32, M.dark_steel(), sharp_angle=35)
    parts.append(fer)
    # 頭：枝が宝珠を抱える
    orb_c = Vector((0.0, 0.0, 0.66))
    for k in range(4):
        a = TAU * k / 4 + 0.4
        pts = [Vector((0.0, 0.0, 0.48)), Vector((0.06 * math.cos(a), 0.06 * math.sin(a), 0.54)),
               Vector((0.1 * math.cos(a + 0.3), 0.1 * math.sin(a + 0.3), 0.64)), Vector((0.08 * math.cos(a + 0.7), 0.08 * math.sin(a + 0.7), 0.74)),
               Vector((0.03 * math.cos(a + 1.1), 0.03 * math.sin(a + 1.1), 0.79))]
        br = lib.sweep(f"Branch{k}", lib.catmull(pts, 10), None, lambda u: 0.02 * (1 - 0.75 * u), bark)
        lib.displace(br, lambda co, n: 0.002 * lib.fbm(co * 40, 3, seed=k))
        parts.append(br)
    orb = lib.uv_sphere("Orb", 0.075, M.crystal("orb", (0.2, 1.0, 0.6), 9.0), 64, 32)
    lib.xform(orb, loc=orb_c)
    core = lib.uv_sphere("Core", 0.028, M.emission("orb_core", (0.15, 1.0, 0.5), 2.5), 24, 12)
    lib.xform(core, loc=orb_c)
    parts += [orb, core]
    # 羽根飾り
    cord_pts = [Vector((0.03, 0.0, 0.47)), Vector((0.07, -0.01, 0.42)), Vector((0.085, -0.015, 0.32))]
    parts.append(lib.sweep("Cord", lib.catmull(cord_pts, 8), None, 0.003, M.twine()))
    bead = lib.uv_sphere("Bead", 0.012, M.gemstone("bead", (0.1, 0.3, 0.9), 1.6, 20.0), 16, 10)
    lib.xform(bead, loc=cord_pts[-1])
    parts.append(bead)
    lib.group("Staff", parts, rot=(math.radians(6), math.radians(-40), math.radians(14)))
    return {"fill": 0.9, "elevation": 8}


# ================================================================ 兜

@item
def helm():
    steel = M.metal("helm_steel", (0.56, 0.57, 0.59), 0.24, scratches=1.2, grime=(0.04, 0.035, 0.03))
    rivet_mat = M.brass()
    # 尖頭の鉢（外壁→縁→内壁）
    prof = []
    for k in range(40):
        t = k / 39
        a = t * math.pi / 2
        r = 0.2 * math.sin(a) ** 0.9
        z = 0.34 * (1 - t) ** 1.35 * 0.95 + (0.0 if t < 1 else 0.0)
        prof.append((r, z))
    prof += [(0.203, -0.06), (0.205, -0.1), (0.2, -0.104), (0.197, -0.1), (0.194, -0.06), (0.192, 0.0)]
    inner = [(r * 0.97, z * 0.97 - 0.004) for r, z in reversed(prof[:-6])]
    bowl = lib.lathe("Bowl", prof + inner, 128, steel, sharp_angle=40)
    # 4 本の稜（鉢を四つの板に分ける筋）
    lib.displace(bowl, lambda co, n: 0.006 * max(0.0, math.cos(2 * math.atan2(co.y, co.x))) ** 30 * smoothstep(-0.02, 0.05, co.z) * max(0.0, n.dot(Vector((co.x, co.y, 0)).normalized() if (co.x or co.y) else n)))
    lib.shade(bowl, 40)
    parts = [bowl]
    surf = lib.Surface(bowl)
    # 額の帯
    brow = lib.lathe("Brow", [(0.203, -0.1), (0.212, -0.098), (0.214, -0.07), (0.212, -0.042), (0.203, -0.04)], 128, steel, sharp_angle=35)
    parts.append(brow)
    pos, nrm = [], []
    for k in range(24):
        a = TAU * k / 24
        pos.append(Vector((0.213 * math.cos(a), 0.213 * math.sin(a), -0.07)))
        nrm.append(Vector((math.cos(a), math.sin(a), 0)))

    def rivet():
        return lib.lathe("Rivet", [(0.0, -0.002), (0.009, -0.002), (0.008, 0.003), (0.005, 0.006), (0.0, 0.007)], 16, None, sharp_angle=60)
    parts.append(lib.instances("BrowRivets", pos, nrm, rivet, rivet_mat))
    # 鉢を割る帯金（前後左右）と鋲
    for k in range(4):
        a = TAU * k / 4
        d = Vector((math.cos(a), math.sin(a), 0))
        path, nrms = [], []
        for i in range(40):
            t = i / 39
            el = t * math.radians(88)
            origin = Vector((0, 0, -0.04)) + (d * math.cos(el) + Vector((0, 0, 1)) * math.sin(el)) * 1.0
            loc, n = surf.hit(origin, Vector((0, 0, -0.04)) - origin)
            if loc is not None:
                path.append(loc + n * 0.003)
                nrms.append(n)
        strip = lib.sweep(f"Strap{k}", path, lib.rounded_rect(1.0, 0.25, 0.1, 2), (0.034, 0.034), steel, up=None, sharp_angle=50)
        parts.append(strip)
        rp = [path[i] + nrms[i] * 0.004 for i in range(3, len(path) - 4, 6)]
        rn = [nrms[i] for i in range(3, len(path) - 4, 6)]
        parts.append(lib.instances(f"StrapRivets{k}", rp, rn, rivet, rivet_mat))
    # 鼻当て
    nasal = []
    for i in range(30):
        t = i / 29
        z = -0.05 - 0.14 * t
        w = 0.022 + 0.008 * t
        y = -0.212 - 0.012 * t - 0.01 * t * t
        nasal.append([(-w, y, z), (-w * 0.7, y - 0.006, z), (0.0, y - 0.008, z), (w * 0.7, y - 0.006, z), (w, y, z)])
    nose = lib.loft("Nasal", [list(s) for s in zip(*nasal)], steel, closed=False, sharp_angle=30)
    lib.solidify(nose, 0.004, 1.0)
    lib.bevel(nose, 0.0012, 2, 30)
    parts.append(nose)
    liner = lib.lathe("Liner", [(0.19, -0.098), (0.186, -0.11), (0.18, -0.09), (0.188, -0.06)], 96, M.leather("liner", (0.08, 0.045, 0.02), 0.6, 0.1))
    parts.append(liner)
    lib.group("Helm", parts, rot=(math.radians(6), 0, math.radians(-30)))
    return {"fill": 0.86, "elevation": 12}


# ================================================================ 首飾り

@item
def amulet():
    gold = M.gold()
    parts = []
    rx, rz = 0.15, 0.2
    oval = [Vector((rx * math.cos(TAU * k / 120), 0.0, rz * math.sin(TAU * k / 120))) for k in range(120)]
    frame = lib.sweep("Frame", oval, lib.rounded_rect(1.0, 1.0, 0.3, 3), (0.028, 0.03), gold, closed_path=True, up=(0, 1, 0), sharp_angle=40)
    parts.append(frame)
    back = lib.extrude("Back", [(p.x * 0.98, p.z * 0.98) for p in oval], 0.012, gold, 0.002, 1, 30, plane="XZ")
    lib.xform(back, loc=(0, 0.012, 0))
    parts.append(back)
    bezel = lib.sweep("Bezel", [Vector((p.x * 0.86, -0.012, p.z * 0.86)) for p in oval], None, 0.006, gold, closed_path=True)
    parts.append(bezel)
    gem = lib.uv_sphere("Cabochon", 1.0, M.gemstone("sapphire", (0.08, 0.2, 0.95), 1.76, 16.0), 64, 32, scale=(rx * 0.84, 0.07, rz * 0.84))
    for v in gem.data.vertices:
        if v.co.y > 0:
            v.co.y *= 0.1
    lib.xform(gem, loc=(0, -0.004, 0))
    parts.append(gem)
    # 粒金の飾り
    pos, nrm = [], []
    for k in range(28):
        a = TAU * k / 28
        pos.append(Vector(((rx + 0.03) * math.cos(a), -0.004, (rz + 0.03) * math.sin(a))))
        nrm.append(Vector((0, -1, 0)))
    parts.append(lib.instances("Granules", pos, nrm, lambda: lib.uv_sphere("G", 0.009, None, 12, 8), gold))
    # 吊り環と鎖
    bail = lib.sweep("Bail", [Vector((0.02 * math.cos(t), 0.0, rz + 0.07 + 0.03 * math.sin(t))) for t in (TAU * k / 32 for k in range(32))],
                     None, 0.008, gold, closed_path=True)
    bail.data.transform(Matrix.Rotation(math.pi / 2, 4, "Z"))
    parts.append(bail)
    for side in (-1, 1):
        ctrl = [Vector((0.0, 0.0, rz + 0.1)), Vector((side * 0.08, 0.01, rz + 0.2)), Vector((side * 0.16, 0.02, rz + 0.38))]
        path = lib.resample(lib.catmull(ctrl, 16), 16)
        for k in range(len(path) - 1):
            a, b = path[k], path[k + 1]
            d = (b - a).normalized()
            lnk = lib.sweep(f"Link{side}_{k}", [(0.007 * math.cos(t), 0.0, 0.012 * math.sin(t)) for t in (TAU * s / 16 for s in range(16))],
                            None, 0.0022, gold, closed_path=True)
            lnk.matrix_world = Matrix.Translation((a + b) / 2) @ Vector((0, 0, 1)).rotation_difference(d).to_matrix().to_4x4() @ Matrix.Rotation(k * math.pi / 2, 4, "Z")
            parts.append(lnk)
    lib.group("Amulet", parts, rot=(math.radians(10), 0, math.radians(-16)))
    return {"fill": 0.86, "elevation": 10}
