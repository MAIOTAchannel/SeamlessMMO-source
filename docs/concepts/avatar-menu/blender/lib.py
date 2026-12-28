"""アイコン用モデルの共通処理（形状生成・マテリアル・仕上げ）。

形状は「意図した角」を持てるよう、断面をすべて明示的な頂点列で与える。
なめらかにしたい所は頂点を増やし、角にしたい所は頂点を重ねて辺を立てる。
"""

import math
import random

import bmesh
import bpy
from mathutils import Matrix, Vector, noise
from mathutils.bvhtree import BVHTree

TAU = math.tau


# ---------------------------------------------------------------- シーン操作

def clear_scene():
    for obj in list(bpy.data.objects):
        bpy.data.objects.remove(obj, do_unlink=True)
    for coll in (bpy.data.meshes, bpy.data.materials, bpy.data.curves, bpy.data.images,
                 bpy.data.node_groups, bpy.data.lights, bpy.data.cameras):
        for block in list(coll):
            if block.users == 0:
                coll.remove(block)


def link(obj):
    bpy.context.scene.collection.objects.link(obj)
    return obj


def mesh_obj(name, verts, faces, mat=None, smooth=True, sharp_angle=None, uvs=None):
    """頂点と面から物体を作る。uvs は面ごとの UV 列（faces と同じ形）。"""
    me = bpy.data.meshes.new(name)
    me.from_pydata([tuple(v) for v in verts], [], [tuple(f) for f in faces])
    if uvs is not None:
        layer = me.uv_layers.new(name="UVMap")
        loop = 0
        for face_uv in uvs:
            for uv in face_uv:
                layer.data[loop].uv = uv
                loop += 1
    me.validate()
    obj = link(bpy.data.objects.new(name, me))
    if mat is not None:
        set_mat(obj, mat)
    if smooth:
        shade(obj, sharp_angle)
    return obj


def shade(obj, sharp_angle=None):
    """面をなめらか表示にし、sharp_angle(度)を超える折れ目だけ角として残す。"""
    me = obj.data
    bm = bmesh.new()
    bm.from_mesh(me)
    limit = math.radians(sharp_angle) if sharp_angle is not None else None
    for f in bm.faces:
        f.smooth = True
    for e in bm.edges:
        if len(e.link_faces) != 2:
            e.smooth = True
            continue
        e.smooth = not (limit is not None and e.calc_face_angle(0.0) > limit)
    bm.to_mesh(me)
    bm.free()


def flat(obj):
    for p in obj.data.polygons:
        p.use_smooth = False


def set_mat(obj, *mats):
    obj.data.materials.clear()
    for m in mats:
        obj.data.materials.append(m)
    return obj


def bevel(obj, width, segments=2, angle=30.0, harden=True):
    mod = obj.modifiers.new("Bevel", "BEVEL")
    mod.width = width
    mod.segments = segments
    mod.limit_method = "ANGLE"
    mod.angle_limit = math.radians(angle)
    mod.harden_normals = harden
    mod.miter_outer = "MITER_ARC"
    return mod


def solidify(obj, thickness, offset=-1.0, rim=True, mat_offset=0, rim_offset=0, even=True):
    mod = obj.modifiers.new("Solidify", "SOLIDIFY")
    mod.thickness = thickness
    mod.offset = offset
    mod.use_rim = rim
    mod.material_offset = mat_offset
    mod.material_offset_rim = rim_offset
    mod.use_even_offset = even
    mod.use_quality_normals = True
    return mod


def subsurf(obj, levels=1):
    mod = obj.modifiers.new("Subsurf", "SUBSURF")
    mod.levels = levels
    mod.render_levels = levels
    return mod


def apply_all(obj):
    """評価済みの形で置き換える（以降の加工やレイキャスト用）。"""
    dg = bpy.context.evaluated_depsgraph_get()
    ev = obj.evaluated_get(dg)
    me = bpy.data.meshes.new_from_object(ev, preserve_all_data_layers=True, depsgraph=dg)
    obj.modifiers.clear()
    old = obj.data
    obj.data = me
    if old.users == 0:
        bpy.data.meshes.remove(old)
    return obj


def boolean(obj, other, op="UNION", remove=True):
    mod = obj.modifiers.new("Bool", "BOOLEAN")
    mod.operation = op
    mod.solver = "EXACT"
    mod.object = other
    apply_all(obj)
    if remove:
        bpy.data.objects.remove(other, do_unlink=True)
    return obj


def join(objs, name):
    """同じ見た目の部品を一つにまとめる（マテリアルは保持）。"""
    objs = [o for o in objs if o is not None]
    for o in objs:
        if o.modifiers:
            apply_all(o)
    base = objs[0]
    with bpy.context.temp_override(active_object=base, selected_editable_objects=objs, object=base):
        bpy.ops.object.join()
    base.name = name
    return base


def group(name, children, loc=(0, 0, 0), rot=(0, 0, 0), scale=1.0):
    """空オブジェクトの下に部品を束ね、まとめて回転・移動できるようにする。"""
    root = link(bpy.data.objects.new(name, None))
    bpy.context.view_layer.update()
    for c in children:
        if c is None:
            continue
        mw = c.matrix_world.copy()
        c.parent = root
        c.matrix_parent_inverse = Matrix.Identity(4)
        c.matrix_world = mw
    root.location = loc
    root.rotation_euler = rot
    root.scale = (scale, scale, scale) if isinstance(scale, (int, float)) else scale
    return root


def xform(obj, loc=None, rot=None, scale=None):
    if loc is not None:
        obj.location = loc
    if rot is not None:
        obj.rotation_euler = rot
    if scale is not None:
        obj.scale = (scale, scale, scale) if isinstance(scale, (int, float)) else scale
    return obj


def bake_transform(obj):
    """回転・拡大を頂点へ焼き込む（子にしないメッシュ向け）。"""
    obj.data.transform(obj.matrix_basis)
    obj.matrix_basis = Matrix.Identity(4)
    return obj


# ---------------------------------------------------------------- 形状生成

def loft(name, sections, mat=None, closed=True, cap_start=False, cap_end=False,
         sharp_angle=None, uv_scale=(1.0, 1.0), tip_start=None, tip_end=None):
    """同じ頂点数の断面列を順につなぐ。

    sections: [[Vector,...], ...]。tip_start/tip_end は先端を 1 点に閉じる座標。
    UV は u=断面内の位置、v=断面の並び方向（累積長）。
    """
    n = len(sections[0])
    verts = []
    for sec in sections:
        verts.extend(Vector(p) for p in sec)
    faces, uvs = [], []

    # v 方向の累積長（断面中心間の距離）
    centers = [sum((Vector(p) for p in sec), Vector()) / n for sec in sections]
    acc = [0.0]
    for a, b in zip(centers, centers[1:]):
        acc.append(acc[-1] + (b - a).length)
    # u 方向の累積長（最初の断面の周長）
    ring = [Vector(p) for p in sections[len(sections) // 2]]
    ulen = [0.0]
    for k in range(1, n + (1 if closed else 0)):
        ulen.append(ulen[-1] + (ring[k % n] - ring[k - 1]).length)
    su, sv = uv_scale

    cols = n if closed else n - 1
    for i in range(len(sections) - 1):
        for j in range(cols):
            j2 = (j + 1) % n
            a, b = i * n + j, i * n + j2
            c, d = (i + 1) * n + j2, (i + 1) * n + j
            faces.append((a, b, c, d))
            uvs.append([(ulen[j] * su, acc[i] * sv), (ulen[j + 1] * su, acc[i] * sv),
                        (ulen[j + 1] * su, acc[i + 1] * sv), (ulen[j] * su, acc[i + 1] * sv)])

    def cap(ring_start, reverse, tip):
        idx = list(range(ring_start, ring_start + n))
        if tip is not None:
            t = len(verts)
            verts.append(Vector(tip))
            for j in range(cols):
                a, b = idx[j], idx[(j + 1) % n]
                faces.append((b, a, t) if not reverse else (a, b, t))
                uvs.append([(0, 0), (0, 0), (0, 0)])
        else:
            faces.append(tuple(reversed(idx)) if not reverse else tuple(idx))
            uvs.append([(0, 0)] * n)

    if cap_start or tip_start is not None:
        cap(0, False, tip_start)
    if cap_end or tip_end is not None:
        cap((len(sections) - 1) * n, True, tip_end)
    return mesh_obj(name, verts, faces, mat, sharp_angle=sharp_angle, uvs=uvs)


def lathe(name, profile, segments=64, mat=None, axis="Z", sharp_angle=40.0,
          close_bottom=False, close_top=False, arc=TAU, start=0.0):
    """(半径, 高さ) の列を軸まわりに回した回転体。半径 0 の点は軸上に 1 点で置く。"""
    closed = abs(arc - TAU) < 1e-6
    count = segments if closed else segments + 1
    sections = []
    for k in range(count):
        a = start + arc * k / segments
        ca, sa = math.cos(a), math.sin(a)
        sections.append([(r * ca, r * sa, z) for r, z in profile])
    # loft の断面方向と回転方向を入れ替えて使う: 各断面 = 回転角ごとの輪郭
    ring_sections = [[sections[k][i] for k in range(count)] for i in range(len(profile))]
    obj = loft(name, ring_sections, mat, closed=closed, sharp_angle=sharp_angle,
               tip_start=(0, 0, profile[0][1]) if close_bottom else None,
               tip_end=(0, 0, profile[-1][1]) if close_top else None)
    _merge_axis(obj)
    if axis == "X":
        obj.data.transform(Matrix.Rotation(math.pi / 2, 4, "Y"))
    elif axis == "Y":
        obj.data.transform(Matrix.Rotation(-math.pi / 2, 4, "X"))
    shade(obj, sharp_angle)
    return obj


def _merge_axis(obj):
    bm = bmesh.new()
    bm.from_mesh(obj.data)
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-6)
    bm.to_mesh(obj.data)
    bm.free()


def frames_along(path):
    """経路に沿ったねじれの少ない座標系（接線, 法線, 従法線）。"""
    pts = [Vector(p) for p in path]
    tangents = []
    for i in range(len(pts)):
        a = pts[max(i - 1, 0)]
        b = pts[min(i + 1, len(pts) - 1)]
        tangents.append((b - a).normalized())
    t0 = tangents[0]
    ref = Vector((0, 0, 1)) if abs(t0.z) < 0.9 else Vector((1, 0, 0))
    n0 = t0.cross(ref).normalized()
    normals = [n0]
    for i in range(1, len(pts)):
        prev_t, t = tangents[i - 1], tangents[i]
        n = normals[-1]
        axis = prev_t.cross(t)
        if axis.length > 1e-8:
            ang = prev_t.angle(t)
            n = Matrix.Rotation(ang, 3, axis.normalized()) @ n
        n = (n - t * n.dot(t)).normalized()
        normals.append(n)
    return pts, tangents, normals


def sweep(name, path, profile=None, radius=0.01, mat=None, closed_path=False,
          cap=True, sharp_angle=None, twist=0.0, up=None, uv_scale=(1.0, 1.0)):
    """経路に断面を沿わせる。

    profile: 2D 断面 [(x, y), ...]（省略時は円 12 分割）。
    radius: 数値、または t(0..1) を受けて数値か (sx, sy) を返す関数。
    up: 断面の y 方向を向けたい方向（平たい断面の向きをそろえる用）。
    """
    if profile is None:
        profile = [(math.cos(a), math.sin(a)) for a in (TAU * k / 12 for k in range(12))]
    pts, tangents, normals = frames_along(path)
    if up is not None:
        up = Vector(up)
        normals = []
        for t in tangents:
            n = (up - t * up.dot(t))
            if n.length < 1e-6:
                n = t.orthogonal()
            normals.append(n.normalized())
    count = len(pts)
    sections = []
    for i, (p, t, n) in enumerate(zip(pts, tangents, normals)):
        u = i / max(count - 1, 1)
        r = radius(u) if callable(radius) else radius
        sx, sy = (r, r) if isinstance(r, (int, float)) else r
        b = t.cross(n)
        rot = twist * u
        ca, sa = math.cos(rot), math.sin(rot)
        sec = []
        for x, y in profile:
            xr, yr = x * ca - y * sa, x * sa + y * ca
            sec.append(p + b * (xr * sx) + n * (yr * sy))
        sections.append(sec)
    if closed_path:
        sections.append(sections[0])
    return loft(name, sections, mat, closed=True, cap_start=cap and not closed_path,
                cap_end=cap and not closed_path, sharp_angle=sharp_angle, uv_scale=uv_scale)


def extrude(name, outline, depth, mat=None, bevel_width=0.0, segments=2, angle=30.0,
            plane="XZ", center=True, holes=()):
    """2D 輪郭を押し出した板。plane は輪郭を置く面（XZ なら厚みは Y 方向）。"""
    bm = bmesh.new()
    loops = [outline] + list(holes)
    edges = []
    for loop_pts in loops:
        vs = [bm.verts.new((x, y, 0.0)) for x, y in loop_pts]
        for a, b in zip(vs, vs[1:] + vs[:1]):
            edges.append(bm.edges.new((a, b)))
    bmesh.ops.triangle_fill(bm, use_beauty=True, use_dissolve=True, edges=edges)
    faces = list(bm.faces)
    for f in faces:
        if f.normal.z < 0:
            f.normal_flip()
    ext = bmesh.ops.extrude_face_region(bm, geom=faces)
    moved = [g for g in ext["geom"] if isinstance(g, bmesh.types.BMVert)]
    bmesh.ops.translate(bm, verts=moved, vec=(0, 0, depth))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    obj = link(bpy.data.objects.new(name, me))
    if center:
        me.transform(Matrix.Translation((0, 0, -depth / 2)))
    if plane == "XZ":
        me.transform(Matrix.Rotation(math.pi / 2, 4, "X"))
    elif plane == "YZ":
        me.transform(Matrix.Rotation(math.pi / 2, 4, "X"))
        me.transform(Matrix.Rotation(math.pi / 2, 4, "Z"))
    if mat is not None:
        set_mat(obj, mat)
    shade(obj, angle)
    if bevel_width > 0:
        bevel(obj, bevel_width, segments, angle)
    return obj


def grid_in_outline(name, outline, step, mat=None):
    """平面輪郭の内側を細かい四角で埋めた板（後から変形させる布・皮用）。"""
    xs = [p[0] for p in outline]
    ys = [p[1] for p in outline]
    x0, x1, y0, y1 = min(xs), max(xs), min(ys), max(ys)
    nx = int((x1 - x0) / step) + 2
    ny = int((y1 - y0) / step) + 2

    def inside(x, y):
        c = False
        j = len(outline) - 1
        for i in range(len(outline)):
            xi, yi = outline[i]
            xj, yj = outline[j]
            if (yi > y) != (yj > y) and x < (xj - xi) * (y - yi) / (yj - yi + 1e-12) + xi:
                c = not c
            j = i
        return c

    idx = {}
    verts = []
    for i in range(nx):
        for j in range(ny):
            x, y = x0 + i * step, y0 + j * step
            if inside(x, y):
                idx[(i, j)] = len(verts)
                verts.append((x, y, 0.0))
    faces = []
    for i in range(nx - 1):
        for j in range(ny - 1):
            q = [(i, j), (i + 1, j), (i + 1, j + 1), (i, j + 1)]
            if all(k in idx for k in q):
                faces.append([idx[k] for k in q])
    uvs = [[((verts[v][0] - x0) / (x1 - x0), (verts[v][1] - y0) / (y1 - y0)) for v in f] for f in faces]
    return mesh_obj(name, verts, faces, mat, uvs=uvs)


def convex_hull(name, points, mat=None):
    bm = bmesh.new()
    for p in points:
        bm.verts.new(p)
    bmesh.ops.convex_hull(bm, input=bm.verts)
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    obj = link(bpy.data.objects.new(name, me))
    if mat is not None:
        set_mat(obj, mat)
    flat(obj)
    return obj


def uv_sphere(name, radius, mat=None, seg=32, rings=16, scale=(1, 1, 1)):
    sections = []
    for i in range(1, rings):
        th = math.pi * i / rings
        z = -math.cos(th) * radius * scale[2]
        r = math.sin(th) * radius
        sections.append([(r * math.cos(a) * scale[0], r * math.sin(a) * scale[1], z)
                         for a in (TAU * k / seg for k in range(seg))])
    return loft(name, sections, mat, tip_start=(0, 0, -radius * scale[2]), tip_end=(0, 0, radius * scale[2]))


def displace(obj, func):
    """頂点ごとに func(co, normal) -> 変位量 を法線方向へ加える。"""
    me = obj.data
    me.update()
    normals = [v.normal.copy() for v in me.vertices]
    for v, n in zip(me.vertices, normals):
        v.co += n * func(v.co.copy(), n)
    me.update()


def fbm(p, octaves=4, lac=2.0, gain=0.5, seed=0.0):
    p = Vector(p) + Vector((seed * 17.3, seed * 5.1, seed * 9.7))
    amp, total = 1.0, 0.0
    for _ in range(octaves):
        total += amp * noise.noise(p)
        p *= lac
        amp *= gain
    return total


class Surface:
    """完成形メッシュへのレイキャスト（縫い目・鋲を表面に沿わせる用）。"""

    def __init__(self, obj):
        dg = bpy.context.evaluated_depsgraph_get()
        ev = obj.evaluated_get(dg)
        me = ev.to_mesh()
        mw = obj.matrix_world
        verts = [mw @ v.co for v in me.vertices]
        polys = [tuple(p.vertices) for p in me.polygons]
        ev.to_mesh_clear()
        self.tree = BVHTree.FromPolygons(verts, polys)

    def hit(self, origin, direction):
        loc, normal, _, _ = self.tree.ray_cast(Vector(origin), Vector(direction).normalized())
        return loc, normal

    def nearest(self, p):
        loc, normal, _, _ = self.tree.find_nearest(Vector(p))
        return loc, normal


def stitches(name, points, normals, mat, length=0.006, radius=0.0012, gap=0.5, lift=0.0004):
    """点列に沿って縫い目の粒（細長い楕円体）を並べる。"""
    verts, faces = [], []
    seg, rings = 6, 4
    pts = [Vector(p) for p in points]
    for i in range(len(pts) - 1):
        a, b = pts[i], pts[i + 1]
        d = b - a
        if d.length < 1e-6:
            continue
        n = Vector(normals[i]).normalized()
        t = d.normalized()
        s = n.cross(t).normalized()
        n = t.cross(s).normalized()
        c = a + d * 0.5 + n * lift
        half = min(length, d.length * (1 - gap)) / 2
        base = len(verts)
        ring_idx = []
        for r in range(1, rings):
            th = math.pi * r / rings
            z = -math.cos(th) * half
            rr = math.sin(th) * radius
            ring_idx.append(len(verts))
            for k in range(seg):
                a2 = TAU * k / seg
                verts.append(c + t * z + s * (math.cos(a2) * rr) + n * (math.sin(a2) * rr * 0.7))
        tip0 = len(verts)
        verts.append(c - t * half)
        tip1 = len(verts)
        verts.append(c + t * half)
        for r in range(len(ring_idx) - 1):
            for k in range(seg):
                k2 = (k + 1) % seg
                faces.append((ring_idx[r] + k, ring_idx[r] + k2, ring_idx[r + 1] + k2, ring_idx[r + 1] + k))
        for k in range(seg):
            k2 = (k + 1) % seg
            faces.append((ring_idx[0] + k2, ring_idx[0] + k, tip0))
            faces.append((ring_idx[-1] + k, ring_idx[-1] + k2, tip1))
        _ = base
    return mesh_obj(name, verts, faces, mat)


def instances(name, positions, normals, maker, mat=None):
    """maker() が返す部品を各位置・法線向きに複製して 1 物体にまとめる。"""
    parts = []
    for p, n in zip(positions, normals):
        o = maker()
        rot = Vector((0, 0, 1)).rotation_difference(Vector(n).normalized())
        o.matrix_world = Matrix.Translation(p) @ rot.to_matrix().to_4x4()
        bake_world(o)
        parts.append(o)
    obj = join(parts, name)
    if mat is not None:
        set_mat(obj, mat)
    return obj


def bake_world(obj):
    obj.data.transform(obj.matrix_world)
    obj.matrix_world = Matrix.Identity(4)
    return obj


def resample(points, count):
    """折れ線を等間隔の count 点に置き直す。"""
    pts = [Vector(p) for p in points]
    acc = [0.0]
    for a, b in zip(pts, pts[1:]):
        acc.append(acc[-1] + (b - a).length)
    total = acc[-1]
    out = []
    j = 0
    for k in range(count):
        s = total * k / (count - 1)
        while j < len(acc) - 2 and acc[j + 1] < s:
            j += 1
        seg = acc[j + 1] - acc[j]
        f = 0 if seg < 1e-9 else (s - acc[j]) / seg
        out.append(pts[j].lerp(pts[j + 1], f))
    return out


def catmull(points, per=8):
    """制御点をなめらかにつなぐ（Catmull-Rom）。"""
    pts = [Vector(p) for p in points]
    ext = [pts[0] * 2 - pts[1]] + pts + [pts[-1] * 2 - pts[-2]]
    out = []
    for i in range(1, len(ext) - 2):
        p0, p1, p2, p3 = ext[i - 1], ext[i], ext[i + 1], ext[i + 2]
        for k in range(per):
            t = k / per
            t2, t3 = t * t, t * t * t
            out.append(0.5 * ((2 * p1) + (-p0 + p2) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 + (-p0 + 3 * p1 - 3 * p2 + p3) * t3))
    out.append(pts[-1])
    return out


def superellipse(rx, ry, n, count, start=0.0):
    pts = []
    for k in range(count):
        a = start + TAU * k / count
        c, s = math.cos(a), math.sin(a)
        x = rx * math.copysign(abs(c) ** (2 / n), c)
        y = ry * math.copysign(abs(s) ** (2 / n), s)
        pts.append((x, y))
    return pts


def rounded_rect(w, h, r, per_corner=4):
    """角丸長方形（r=0 で直角）。中心原点、反時計回り。"""
    pts = []
    corners = [(w / 2 - r, h / 2 - r, 0), (-w / 2 + r, h / 2 - r, 90), (-w / 2 + r, -h / 2 + r, 180), (w / 2 - r, -h / 2 + r, 270)]
    for cx, cy, a0 in corners:
        for k in range(per_corner + 1):
            a = math.radians(a0 + 90 * k / per_corner)
            pts.append((cx + r * math.cos(a), cy + r * math.sin(a)))
    return pts


# ---------------------------------------------------------------- マテリアル

class NodeBuilder:
    """ノードを短く組むための小道具。"""

    def __init__(self, name):
        self.mat = bpy.data.materials.new(name)
        self.mat.use_nodes = True
        self.nt = self.mat.node_tree
        self.nt.nodes.clear()
        self.x = 0
        self.out = self.node("ShaderNodeOutputMaterial")

    def node(self, kind, **inputs):
        n = self.nt.nodes.new(kind)
        n.location = (self.x, 0)
        self.x -= 200
        for k, v in inputs.items():
            if k.startswith("_"):
                setattr(n, k[1:], v)
            else:
                self.set(n, k, v)
        return n

    def set(self, n, key, value):
        sock = n.inputs[key]
        if hasattr(value, "bl_idname") or isinstance(value, bpy.types.NodeSocket):
            src = value if isinstance(value, bpy.types.NodeSocket) else value.outputs[0]
            self.nt.links.new(src, sock)
        else:
            if isinstance(value, (tuple, list)) and len(value) == 3 and len(sock.default_value) == 4:
                value = (*value, 1.0)
            sock.default_value = value

    def link(self, a, b):
        self.nt.links.new(a, b)

    # よく使う組み合わせ
    def coord(self, kind="Object"):
        return self.node("ShaderNodeTexCoord").outputs[kind]

    def mapping(self, vec, scale=(1, 1, 1), loc=(0, 0, 0), rot=(0, 0, 0)):
        m = self.node("ShaderNodeMapping")
        self.link(vec, m.inputs["Vector"])
        m.inputs["Scale"].default_value = scale
        m.inputs["Location"].default_value = loc
        m.inputs["Rotation"].default_value = rot
        return m.outputs["Vector"]

    def noise(self, vec, scale=5.0, detail=6.0, rough=0.55, distortion=0.0, out="Fac"):
        n = self.node("ShaderNodeTexNoise", Scale=scale, Detail=detail, Roughness=rough, Distortion=distortion)
        self.link(vec, n.inputs["Vector"])
        return n.outputs[out]

    def voronoi(self, vec, scale=20.0, feature="F1", metric="EUCLIDEAN", out="Distance", rand=1.0):
        n = self.node("ShaderNodeTexVoronoi", Scale=scale, _feature=feature, _distance=metric)
        n.inputs["Randomness"].default_value = rand
        self.link(vec, n.inputs["Vector"])
        return n.outputs[out]

    def wave(self, vec, scale=5.0, distortion=4.0, detail=3.0, kind="BANDS", direction="X", profile="SIN"):
        n = self.node("ShaderNodeTexWave", Scale=scale, Distortion=distortion, Detail=detail,
                      _wave_type=kind, _bands_direction=direction, _wave_profile=profile)
        self.link(vec, n.inputs["Vector"])
        return n.outputs["Fac"]

    def ramp(self, fac, stops):
        r = self.node("ShaderNodeValToRGB")
        self.link(fac, r.inputs["Fac"])
        els = r.color_ramp.elements
        while len(els) > 1:
            els.remove(els[-1])
        els[0].position, els[0].color = stops[0][0], (*stops[0][1], 1.0) if len(stops[0][1]) == 3 else stops[0][1]
        for pos, col in stops[1:]:
            e = els.new(pos)
            e.color = (*col, 1.0) if len(col) == 3 else col
        return r.outputs["Color"]

    def math(self, op, a, b=0.0, clamp=False):
        n = self.node("ShaderNodeMath", _operation=op, _use_clamp=clamp)
        for i, v in enumerate((a, b)):
            if isinstance(v, bpy.types.NodeSocket):
                self.link(v, n.inputs[i])
            else:
                n.inputs[i].default_value = v
        return n.outputs[0]

    def mix(self, fac, a, b, blend="MIX"):
        n = self.node("ShaderNodeMix", _data_type="RGBA", _blend_type=blend)
        for key, v in (("Factor", fac), ("A", a), ("B", b)):
            sock = n.inputs[key] if key == "Factor" else n.inputs[6 if key == "A" else 7]
            if isinstance(v, bpy.types.NodeSocket):
                self.link(v, sock)
            else:
                sock.default_value = (*v, 1.0) if isinstance(v, tuple) and len(v) == 3 else v
        return n.outputs[2]

    def mixf(self, fac, a, b):
        n = self.node("ShaderNodeMix", _data_type="FLOAT")
        for sock, v in ((n.inputs[0], fac), (n.inputs[2], a), (n.inputs[3], b)):
            if isinstance(v, bpy.types.NodeSocket):
                self.link(v, sock)
            else:
                sock.default_value = v
        return n.outputs[0]

    def maprange(self, v, a, b, c=0.0, d=1.0):
        n = self.node("ShaderNodeMapRange")
        self.link(v, n.inputs["Value"])
        n.inputs["From Min"].default_value = a
        n.inputs["From Max"].default_value = b
        n.inputs["To Min"].default_value = c
        n.inputs["To Max"].default_value = d
        return n.outputs["Result"]

    def ao(self, distance=0.05, inside=False):
        n = self.node("ShaderNodeAmbientOcclusion", _inside=inside, _samples=16)
        n.inputs["Distance"].default_value = distance
        return n.outputs["AO"]

    def edge(self, radius=0.004):
        """Bevel ノード: 鋭い辺のハイライトだけを丸めて見せる法線。"""
        n = self.node("ShaderNodeBevel", _samples=8)
        n.inputs["Radius"].default_value = radius
        return n.outputs["Normal"]

    def bump(self, height, strength=0.3, distance=0.02, normal=None):
        n = self.node("ShaderNodeBump", Strength=strength, Distance=distance)
        self.link(height, n.inputs["Height"])
        if normal is not None:
            self.link(normal, n.inputs["Normal"])
        return n.outputs["Normal"]

    def principled(self, **kw):
        p = self.node("ShaderNodeBsdfPrincipled")
        names = {"base": "Base Color", "metal": "Metallic", "rough": "Roughness", "ior": "IOR",
                 "normal": "Normal", "coat": "Coat Weight", "coat_rough": "Coat Roughness",
                 "sheen": "Sheen Weight", "sheen_tint": "Sheen Tint", "sheen_rough": "Sheen Roughness",
                 "trans": "Transmission Weight", "sss": "Subsurface Weight", "sss_radius": "Subsurface Radius",
                 "sss_scale": "Subsurface Scale", "emit": "Emission Color", "emit_str": "Emission Strength",
                 "spec": "Specular IOR Level", "aniso": "Anisotropic", "aniso_rot": "Anisotropic Rotation",
                 "alpha": "Alpha", "coat_normal": "Coat Normal", "tangent": "Tangent"}
        for k, v in kw.items():
            self.set(p, names[k], v)
        return p

    def output(self, surface, volume=None):
        self.link(surface.outputs[0] if not isinstance(surface, bpy.types.NodeSocket) else surface, self.out.inputs["Surface"])
        if volume is not None:
            self.link(volume.outputs[0] if not isinstance(volume, bpy.types.NodeSocket) else volume, self.out.inputs["Volume"])
        return self.mat


def rng(seed):
    return random.Random(seed)
