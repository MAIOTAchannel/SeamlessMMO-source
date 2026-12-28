"""アイテムアイコンを Blender(Cycles) で撮影して PNG に書き出す。

使い方（docs/concepts/avatar-menu で）:
  blender -b --factory-startup -P blender/build_icons.py -- [--only sword,boots] [--size 512] [--samples 256] [--out icons]

各アイテムは items.py の ITEMS に登録した関数で組み立てる。背景は透過。
"""

import math
import os
import sys
import time

import bpy
from mathutils import Vector

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import lib  # noqa: E402
import materials  # noqa: E402
import items  # noqa: E402


def parse_args():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    opts = {"only": None, "size": 512, "samples": 256, "out": os.path.join(HERE, "..", "icons"), "cpu": False}
    i = 0
    while i < len(argv):
        k = argv[i]
        if k == "--only":
            opts["only"] = argv[i + 1].split(",")
            i += 2
        elif k in ("--size", "--samples"):
            opts[k[2:]] = int(argv[i + 1])
            i += 2
        elif k == "--out":
            opts["out"] = argv[i + 1]
            i += 2
        elif k == "--cpu":
            opts["cpu"] = True
            i += 1
        else:
            raise SystemExit(f"unknown option {k}")
    return opts


def setup_render(size, samples, cpu):
    scene = bpy.context.scene
    try:
        scene.render.engine = "CYCLES"
    except TypeError as e:
        raise SystemExit(str(e))
    cy = scene.cycles
    cy.samples = samples
    cy.use_adaptive_sampling = True
    cy.adaptive_threshold = 0.01
    cy.use_denoising = True
    cy.max_bounces = 16
    cy.transmission_bounces = 16
    cy.glossy_bounces = 8
    cy.volume_bounces = 2
    cy.transparent_max_bounces = 16
    cy.caustics_reflective = False
    cy.caustics_refractive = False
    cy.blur_glossy = 0.5
    scene.render.film_transparent = True
    cy.film_transparent_glass = True
    scene.render.resolution_x = size
    scene.render.resolution_y = size
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.render.image_settings.color_depth = "8"
    vs = scene.view_settings
    vs.view_transform = "AgX"
    for want in ("AgX - Medium High Contrast", "Medium High Contrast", "AgX - Base Contrast"):
        try:
            vs.look = want
            break
        except TypeError:
            continue
    vs.exposure = 0.0

    device = "CPU"
    if not cpu:
        prefs = bpy.context.preferences.addons["cycles"].preferences
        for kind in ("HIP", "OPTIX", "CUDA", "ONEAPI", "METAL"):
            try:
                prefs.compute_device_type = kind
            except TypeError:
                continue
            prefs.get_devices()
            gpus = [d for d in prefs.devices if d.type == kind]
            if gpus:
                for d in prefs.devices:
                    d.use = d.type == kind
                cy.device = "GPU"
                device = f"GPU({kind}: {gpus[0].name})"
                break
    print(f"[icons] device = {device}")


def setup_world():
    world = bpy.data.worlds.new("IconWorld")
    bpy.context.scene.world = world
    nt = world.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputWorld")
    bg = nt.nodes.new("ShaderNodeBackground")
    env = nt.nodes.new("ShaderNodeTexEnvironment")
    mapping = nt.nodes.new("ShaderNodeMapping")
    coord = nt.nodes.new("ShaderNodeTexCoord")
    hdr = os.path.join(bpy.utils.system_resource("DATAFILES"), "studiolights", "world", "interior.exr")
    env.image = bpy.data.images.load(hdr, check_existing=True)
    mapping.inputs["Rotation"].default_value = (0, 0, math.radians(200))
    nt.links.new(coord.outputs["Generated"], mapping.inputs["Vector"])
    nt.links.new(mapping.outputs["Vector"], env.inputs["Vector"])
    nt.links.new(env.outputs["Color"], bg.inputs["Color"])
    bg.inputs["Strength"].default_value = 0.4
    nt.links.new(bg.outputs[0], out.inputs["Surface"])


def area_light(name, loc, target, power, color, size):
    data = bpy.data.lights.new(name, "AREA")
    data.energy = power
    data.color = color
    data.shape = "DISK"
    data.size = size
    obj = lib.link(bpy.data.objects.new(name, data))
    obj.location = loc
    direction = Vector(target) - Vector(loc)
    obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    return obj


def setup_lights():
    # 左上前からの暖色キー、右後ろからの寒色リム、正面下からの弱い起こし
    area_light("Key", (-3.2, -4.0, 4.2), (0, 0, 0), 330, (1.0, 0.93, 0.84), 3.0)
    area_light("Rim", (3.6, 3.2, 2.2), (0, 0, 0), 520, (0.78, 0.87, 1.0), 2.0)
    area_light("Kick", (-3.5, 2.5, -1.0), (0, 0, 0), 120, (0.9, 0.95, 1.0), 2.0)
    area_light("Fill", (1.5, -5.0, -0.6), (0, 0, 0), 50, (1.0, 0.97, 0.93), 4.0)


def visible_points():
    dg = bpy.context.evaluated_depsgraph_get()
    pts = []
    for obj in bpy.context.scene.objects:
        if obj.type != "MESH" or obj.hide_render:
            continue
        ev = obj.evaluated_get(dg)
        me = ev.to_mesh()
        mw = obj.matrix_world
        pts.extend(mw @ v.co for v in me.vertices)
        ev.to_mesh_clear()
    return pts


def setup_camera(fill=0.86, elevation=8.0, lens=85.0):
    cam_data = bpy.data.cameras.new("Cam")
    cam_data.lens = lens
    cam_data.sensor_width = 36
    cam = lib.link(bpy.data.objects.new("Cam", cam_data))
    bpy.context.scene.camera = cam

    pts = visible_points()
    lo = Vector((min(p.x for p in pts), min(p.y for p in pts), min(p.z for p in pts)))
    hi = Vector((max(p.x for p in pts), max(p.y for p in pts), max(p.z for p in pts)))
    center = (lo + hi) / 2
    el = math.radians(elevation)
    back = Vector((0, -math.cos(el), math.sin(el)))  # 物体からカメラへの向き
    right = Vector((1, 0, 0))
    up = back.cross(right).normalized() * -1
    up = right.cross(back).normalized()
    half = math.tan(math.atan(18 / lens)) * fill

    for _ in range(3):
        # カメラ座標での投影範囲から距離と中心を決め直す
        dist = 0.0
        xs, ys = [], []
        for p in pts:
            d = p - center
            depth = d.dot(back)
            x, y = d.dot(right), d.dot(up)
            dist = max(dist, abs(x) / half + depth, abs(y) / half + depth)
        for p in pts:
            d = p - center
            depth = dist - d.dot(back)
            xs.append(d.dot(right) / depth)
            ys.append(d.dot(up) / depth)
        cx = (min(xs) + max(xs)) / 2
        cy_ = (min(ys) + max(ys)) / 2
        center = center + right * (cx * dist) + up * (cy_ * dist)
    cam.location = center + back * dist
    cam.rotation_euler = (-back).to_track_quat("-Z", "Y").to_euler()
    return cam


def render_item(name, build, out_dir):
    lib.clear_scene()
    materials.reset()
    for w in list(bpy.data.worlds):
        bpy.data.worlds.remove(w)
    t0 = time.time()
    view = build() or {}
    setup_world()
    setup_lights()
    setup_camera(fill=view.get("fill", 0.86), elevation=view.get("elevation", 8.0), lens=view.get("lens", 85.0))
    path = os.path.join(out_dir, f"{name}.png")
    bpy.context.scene.render.filepath = path
    bpy.ops.render.render(write_still=True)
    print(f"[icons] {name}: {time.time() - t0:.1f}s -> {path}")


def main():
    opts = parse_args()
    out_dir = os.path.abspath(opts["out"])
    os.makedirs(out_dir, exist_ok=True)
    setup_render(opts["size"], opts["samples"], opts["cpu"])
    names = opts["only"] or list(items.ITEMS)
    for name in names:
        render_item(name, items.ITEMS[name], out_dir)


main()
