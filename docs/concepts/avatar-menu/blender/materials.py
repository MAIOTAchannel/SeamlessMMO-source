"""写実寄りのマテリアル群（Cycles 前提）。

どれも「ベース色の揺らぎ・粗さの揺らぎ・細かい凹凸・くぼみの汚れ・角の擦れ」を持たせ、
単色の CG らしさを消す。
"""

from lib import NodeBuilder

_cache = {}


def cached(fn):
    def wrap(*args, **kw):
        key = (fn.__name__, args, tuple(sorted(kw.items())))
        mat = _cache.get(key)
        if mat is None or mat.name not in __import__("bpy").data.materials:
            mat = fn(*args, **kw)
            _cache[key] = mat
        return mat
    return wrap


def reset():
    _cache.clear()


def _grime(b, base, dirt, amount=0.6, distance=0.03):
    """くぼみ（AO）に汚れ色を混ぜる。"""
    ao = b.ao(distance)
    mask = b.math("POWER", b.math("SUBTRACT", 1.0, ao, clamp=True), 0.7)
    mask = b.math("MULTIPLY", mask, amount, clamp=True)
    return b.mix(mask, base, dirt)


@cached
def metal(name="steel", color=(0.62, 0.63, 0.65), rough=0.22, scratches=1.0, grime=(0.08, 0.075, 0.07),
          aniso=0.0, patina=None):
    b = NodeBuilder(name)
    co = b.coord("Object")
    # 細かい線傷（一方向に引き延ばしたノイズ）と、まだらな曇り
    streak = b.noise(b.mapping(co, scale=(4, 4, 220)), scale=6.0, detail=2.0)
    smudge = b.noise(co, scale=7.0, detail=5.0)
    scratch = b.maprange(streak, 0.58, 0.72, 0.0, scratches)
    r = b.maprange(smudge, 0.3, 0.7, rough * 0.7, rough * 1.4)
    r = b.math("ADD", r, b.math("MULTIPLY", scratch, 0.18))
    col = b.mix(b.maprange(smudge, 0.35, 0.65, 0.0, 0.25), color, tuple(c * 0.82 for c in color))
    if patina is not None:
        pmask = b.maprange(b.noise(co, scale=14.0, detail=6.0, rough=0.7), 0.52, 0.62, 0.0, 1.0)
        ao = b.ao(0.02)
        pmask = b.math("MAXIMUM", b.math("MULTIPLY", pmask, 0.55), b.maprange(ao, 0.9, 0.5, 0.0, 0.9))
        col = b.mix(pmask, col, patina)
        r = b.mixf(pmask, r, 0.8)
        metallic = b.mixf(pmask, 1.0, 0.0)
    else:
        metallic = 1.0
    col = _grime(b, col, grime, 0.75, 0.025)
    nrm = b.bump(b.math("ADD", b.math("MULTIPLY", streak, 0.3), smudge), strength=0.04, distance=0.002, normal=b.edge(0.0025))
    p = b.principled(base=col, metal=metallic, rough=r, normal=nrm, aniso=aniso)
    return b.output(p)


def steel():
    return metal("steel", (0.60, 0.61, 0.63), 0.2)


def dark_steel():
    return metal("darksteel", (0.22, 0.225, 0.23), 0.35, grime=(0.02, 0.02, 0.02))


def gold():
    return metal("gold", (1.0, 0.68, 0.24), 0.18, scratches=0.6, grime=(0.18, 0.11, 0.04))


def brass():
    return metal("brass", (0.86, 0.56, 0.2), 0.3, grime=(0.1, 0.07, 0.03), patina=(0.18, 0.30, 0.22))


def bronze():
    return metal("bronze", (0.55, 0.33, 0.17), 0.32, grime=(0.06, 0.04, 0.02), patina=(0.16, 0.30, 0.24))


@cached
def leather(name="leather", color=(0.16, 0.075, 0.035), rough=0.42, coat=0.35, grain=180.0, crease=1.0,
            wear=(0.36, 0.2, 0.1)):
    b = NodeBuilder(name)
    co = b.coord("Object")
    cells = b.voronoi(co, scale=grain, feature="SMOOTH_F1", out="Distance")
    fine = b.noise(co, scale=grain * 0.5, detail=3.0)
    folds = b.wave(b.mapping(co, scale=(1, 1, 1)), scale=9.0, distortion=12.0, detail=6.0)
    fold_mask = b.noise(co, scale=3.0, detail=2.0)
    fold = b.math("MULTIPLY", folds, b.maprange(fold_mask, 0.45, 0.7, 0.0, crease))
    height = b.math("ADD", b.math("MULTIPLY", cells, 0.6), b.math("MULTIPLY", fold, 0.5))
    height = b.math("ADD", height, b.math("MULTIPLY", fine, 0.2))
    blotch = b.noise(co, scale=6.0, detail=6.0, rough=0.6)
    col = b.mix(b.maprange(blotch, 0.35, 0.7, 0.0, 1.0), tuple(c * 0.7 for c in color), color)
    # 角の擦れ（明るく色が抜ける）とくぼみの汚れ
    ao_edge = b.ao(0.015, inside=True)
    wear_mask = b.maprange(ao_edge, 0.75, 0.35, 0.0, 0.8)
    wear_mask = b.math("MULTIPLY", wear_mask, b.maprange(b.noise(co, scale=30.0), 0.4, 0.6, 0.3, 1.0), clamp=True)
    col = b.mix(wear_mask, col, wear)
    col = _grime(b, col, tuple(c * 0.35 for c in color), 0.7, 0.02)
    r = b.maprange(blotch, 0.3, 0.7, rough * 0.8, rough * 1.25)
    r = b.mixf(wear_mask, r, rough * 1.4)
    nrm = b.bump(height, strength=0.12, distance=0.002, normal=b.edge(0.0015))
    p = b.principled(base=col, rough=r, normal=nrm, coat=coat, coat_rough=0.3, sheen=0.15, sheen_rough=0.4)
    return b.output(p)


@cached
def suede(name="suede", color=(0.42, 0.26, 0.14)):
    b = NodeBuilder(name)
    co = b.coord("Object")
    blotch = b.noise(co, scale=5.0, detail=8.0, rough=0.65)
    fine = b.noise(co, scale=400.0, detail=2.0)
    col = b.mix(b.maprange(blotch, 0.3, 0.7, 0.0, 1.0), tuple(c * 0.72 for c in color), color)
    col = _grime(b, col, tuple(c * 0.4 for c in color), 0.6, 0.03)
    nrm = b.bump(b.math("ADD", fine, b.math("MULTIPLY", blotch, 2.0)), strength=0.08, distance=0.003)
    p = b.principled(base=col, rough=0.85, normal=nrm, sheen=0.6, sheen_rough=0.5)
    return b.output(p)


@cached
def wood(name="wood", color=(0.33, 0.19, 0.09), dark=(0.16, 0.08, 0.035), rough=0.45, axis="Z", ring=18.0,
         varnish=0.3, uv=False):
    b = NodeBuilder(name)
    co = b.coord("UV" if uv else "Object")
    stretch = {"X": (1, 30, 30), "Y": (30, 1, 30), "Z": (30, 30, 1)}[axis] if not uv else (40, 1, 1)
    grain_co = b.mapping(co, scale=stretch)
    grain = b.noise(grain_co, scale=ring, detail=8.0, rough=0.6, distortion=1.5)
    rings = b.wave(grain_co, scale=ring * 0.3, distortion=6.0, detail=4.0, kind="RINGS" if not uv else "BANDS")
    mixv = b.math("ADD", b.math("MULTIPLY", grain, 0.6), b.math("MULTIPLY", rings, 0.4))
    col = b.ramp(mixv, [(0.25, dark), (0.55, color), (0.8, tuple(min(1, c * 1.25) for c in color))])
    col = _grime(b, col, tuple(c * 0.4 for c in dark), 0.6, 0.02)
    r = b.maprange(mixv, 0.3, 0.8, rough * 1.3, rough * 0.8)
    nrm = b.bump(mixv, strength=0.06, distance=0.002, normal=b.edge(0.0015))
    p = b.principled(base=col, rough=r, normal=nrm, coat=varnish, coat_rough=0.25)
    return b.output(p)


@cached
def bark(name="bark", color=(0.2, 0.13, 0.08)):
    b = NodeBuilder(name)
    co = b.coord("UV")
    st = b.mapping(co, scale=(3, 40, 1))
    cracks = b.voronoi(st, scale=3.0, feature="DISTANCE_TO_EDGE", metric="EUCLIDEAN")
    fib = b.noise(b.mapping(co, scale=(2, 120, 1)), scale=4.0, detail=6.0)
    crack_mask = b.maprange(cracks, 0.0, 0.08, 1.0, 0.0)
    col = b.mix(b.maprange(fib, 0.3, 0.7, 0.0, 1.0), tuple(c * 0.6 for c in color), color)
    col = b.mix(crack_mask, col, (0.03, 0.02, 0.012))
    height = b.math("SUBTRACT", b.math("MULTIPLY", fib, 0.4), b.math("MULTIPLY", crack_mask, 0.8))
    nrm = b.bump(height, strength=0.35, distance=0.004)
    p = b.principled(base=col, rough=0.7, normal=nrm, coat=0.15, coat_rough=0.4)
    return b.output(p)


@cached
def glass(name="glass", tint=(0.93, 0.97, 0.95), rough=0.02, ior=1.47):
    b = NodeBuilder(name)
    co = b.coord("Object")
    wob = b.noise(co, scale=3.0, detail=2.0)
    nrm = b.bump(wob, strength=0.03, distance=0.01)
    r = b.maprange(b.noise(co, scale=12.0), 0.4, 0.7, rough, rough + 0.05)
    p = b.principled(base=tint, trans=1.0, rough=r, ior=ior, normal=nrm)
    return b.output(p)


@cached
def liquid(name="liquid", color=(0.8, 0.05, 0.06), density=18.0, glow=0.0):
    b = NodeBuilder(name)
    p = b.principled(base=(1, 1, 1), trans=1.0, rough=0.0, ior=1.34)
    absorb = b.node("ShaderNodeVolumeAbsorption", Color=color, Density=density)
    # 光を少し散らして、背景が暗くても液の色が立つようにする
    scatter = b.node("ShaderNodeVolumeScatter", Color=color, Density=density * 0.35)
    vol = b.node("ShaderNodeAddShader")
    b.link(absorb.outputs[0], vol.inputs[0])
    b.link(scatter.outputs[0], vol.inputs[1])
    if glow > 0:
        emit = b.node("ShaderNodeEmission", Color=color, Strength=glow)
        add = b.node("ShaderNodeAddShader")
        b.link(vol.outputs[0], add.inputs[0])
        b.link(emit.outputs[0], add.inputs[1])
        return b.output(p, add)
    return b.output(p, vol)


@cached
def gemstone(name="ruby", color=(0.85, 0.03, 0.08), ior=1.77, density=10.0):
    b = NodeBuilder(name)
    p = b.principled(base=(1, 1, 1), trans=1.0, rough=0.0, ior=ior)
    vol = b.node("ShaderNodeVolumeAbsorption", Color=color, Density=density)
    return b.output(p, vol)


@cached
def crystal(name="crystal", color=(0.55, 0.8, 1.0), density=3.0):
    b = NodeBuilder(name)
    co = b.coord("Object")
    cloud = b.noise(co, scale=6.0, detail=6.0)
    r = b.maprange(cloud, 0.5, 0.75, 0.0, 0.12)
    p = b.principled(base=(1, 1, 1), trans=1.0, rough=r, ior=1.55)
    absorb = b.node("ShaderNodeVolumeAbsorption", Color=color, Density=density)
    scatter = b.node("ShaderNodeVolumeScatter", Color=(0.9, 0.95, 1.0), Density=b.maprange(cloud, 0.45, 0.8, 0.0, 6.0))
    add = b.node("ShaderNodeAddShader")
    b.link(absorb.outputs[0], add.inputs[0])
    b.link(scatter.outputs[0], add.inputs[1])
    return b.output(p, add)


@cached
def rock(name="rock", color=(0.24, 0.23, 0.22), vein=None, vein_color=(0.85, 0.83, 0.78), flecks=None):
    b = NodeBuilder(name)
    co = b.coord("Object")
    big = b.noise(co, scale=4.0, detail=8.0, rough=0.65)
    grains = b.voronoi(co, scale=90.0, out="Distance")
    col = b.ramp(big, [(0.3, tuple(c * 0.6 for c in color)), (0.55, color), (0.75, tuple(min(1, c * 1.35) for c in color))])
    col = b.mix(b.maprange(grains, 0.0, 0.25, 0.25, 0.0), col, tuple(min(1, c * 1.6) for c in color))
    metal_mask = None
    if vein is not None:
        # 割れ目に沿った不規則な石英脈（歪ませたノイズの等高線）
        v = b.noise(b.mapping(co, rot=(0.6, 0.3, 0.9)), scale=vein, detail=4.0, rough=0.6, distortion=2.5)
        vmask = b.maprange(b.math("ABSOLUTE", b.math("SUBTRACT", v, 0.5)), 0.035, 0.012, 0.0, 1.0)
        col = b.mix(vmask, col, vein_color)
    if flecks is not None:
        f = b.voronoi(co, scale=55.0, out="Distance")
        fn = b.noise(co, scale=5.0, detail=3.0)
        metal_mask = b.math("MULTIPLY", b.maprange(f, 0.22, 0.1, 0.0, 1.0), b.maprange(fn, 0.45, 0.6, 0.0, 1.0), clamp=True)
        if vein is not None:
            metal_mask = b.math("MAXIMUM", metal_mask, b.math("MULTIPLY", vmask, b.maprange(fn, 0.5, 0.56, 0.0, 1.0)))
        col = b.mix(metal_mask, col, flecks)
    col = _grime(b, col, (0.04, 0.035, 0.03), 0.8, 0.05)
    height = b.math("ADD", b.math("MULTIPLY", big, 0.6), b.math("MULTIPLY", grains, 0.5))
    nrm = b.bump(height, strength=0.25, distance=0.004, normal=b.edge(0.003))
    rough = b.maprange(big, 0.3, 0.7, 0.9, 0.7)
    if metal_mask is not None:
        rough = b.mixf(metal_mask, rough, 0.25)
        metallic = metal_mask
    else:
        metallic = 0.0
    p = b.principled(base=col, rough=rough, metal=metallic, normal=nrm)
    return b.output(p)


@cached
def cloth(name="wool", color=(0.08, 0.13, 0.28), weave=320.0, fuzz=0.8, rough=0.85):
    b = NodeBuilder(name)
    co = b.coord("UV")
    warp = b.wave(b.mapping(co, scale=(1, 1, 1)), scale=weave, distortion=0.4, detail=0.0, direction="X")
    weft = b.wave(b.mapping(co, scale=(1, 1, 1)), scale=weave, distortion=0.4, detail=0.0, direction="Y")
    checker = b.node("ShaderNodeTexChecker", Scale=weave * 0.5)
    b.link(co, checker.inputs["Vector"])
    over = b.mixf(checker.outputs["Fac"], warp, weft)
    ob = b.coord("Object")
    blotch = b.noise(ob, scale=4.0, detail=6.0, rough=0.6)
    col = b.mix(b.maprange(blotch, 0.3, 0.7, 0.0, 1.0), tuple(c * 0.72 for c in color), color)
    col = b.mix(b.math("MULTIPLY", over, 0.18), col, tuple(c * 0.55 for c in color))
    col = _grime(b, col, tuple(c * 0.35 for c in color), 0.6, 0.04)
    nrm = b.bump(over, strength=0.25, distance=0.0015)
    p = b.principled(base=col, rough=rough, normal=nrm, sheen=fuzz, sheen_rough=0.35,
                     sheen_tint=tuple(min(1, c * 2.2 + 0.25) for c in color))
    return b.output(p)


@cached
def parchment(name="parchment", color=(0.83, 0.74, 0.55), ink=True, box=(0.12, 0.88, 0.2, 0.78), lines=26.0):
    b = NodeBuilder(name)
    uv = b.coord("UV")
    ob = b.coord("Object")
    blotch = b.noise(ob, scale=6.0, detail=8.0, rough=0.65)
    fibers = b.noise(b.mapping(ob, scale=(30, 30, 30)), scale=10.0, detail=4.0)
    col = b.ramp(blotch, [(0.3, (color[0] * 0.78, color[1] * 0.7, color[2] * 0.55)), (0.6, color),
                          (0.8, tuple(min(1, c * 1.06) for c in color))])
    # 縁の焼け（UV の端ほど濃く）
    sep = b.node("ShaderNodeSeparateXYZ")
    b.link(uv, sep.inputs[0])
    u, v = sep.outputs[0], sep.outputs[1]
    du = b.math("MINIMUM", u, b.math("SUBTRACT", 1.0, u))
    dv = b.math("MINIMUM", v, b.math("SUBTRACT", 1.0, v))
    d = b.math("MINIMUM", du, dv)
    burn = b.maprange(b.math("ADD", d, b.math("MULTIPLY", blotch, 0.06)), 0.03, 0.09, 1.0, 0.0)
    col = b.mix(burn, col, (0.36, 0.22, 0.1))
    if ink:
        # 文字列らしい模様：行の帯 × 単語の切れ目 × 筆跡の揺らぎ
        rows = b.math("GREATER_THAN", b.math("FRACT", b.math("MULTIPLY", v, lines)), 0.62)
        body = b.math("MULTIPLY", b.math("GREATER_THAN", u, box[0]), b.math("LESS_THAN", u, box[1]))
        body = b.math("MULTIPLY", body, b.math("GREATER_THAN", v, box[2]))
        body = b.math("MULTIPLY", body, b.math("LESS_THAN", v, box[3]))
        words = b.noise(b.mapping(uv, scale=(28, 3, 1)), scale=4.0, detail=1.0)
        strokes = b.noise(b.mapping(uv, scale=(420, 40, 1)), scale=3.0, detail=2.0)
        m = b.math("MULTIPLY", rows, body)
        m = b.math("MULTIPLY", m, b.math("GREATER_THAN", words, 0.44))
        m = b.math("MULTIPLY", m, b.maprange(strokes, 0.45, 0.6, 0.0, 1.0), clamp=True)
        col = b.mix(b.math("MULTIPLY", m, 0.85), col, (0.09, 0.06, 0.04))
    col = _grime(b, col, (0.3, 0.2, 0.1), 0.5, 0.03)
    nrm = b.bump(b.math("ADD", fibers, blotch), strength=0.06, distance=0.002)
    p = b.principled(base=col, rough=0.78, normal=nrm, sss=0.15, sss_radius=(0.5, 0.35, 0.2), sss_scale=0.01)
    return b.output(p)


@cached
def wax(name="wax", color=(0.5, 0.03, 0.04)):
    b = NodeBuilder(name)
    co = b.coord("Object")
    n = b.noise(co, scale=40.0, detail=4.0)
    nrm = b.bump(n, strength=0.05, distance=0.002)
    p = b.principled(base=color, rough=0.3, sss=0.6, sss_radius=(1.0, 0.2, 0.1), sss_scale=0.02, normal=nrm, coat=0.3)
    return b.output(p)


@cached
def cork(name="cork"):
    b = NodeBuilder(name)
    co = b.coord("Object")
    pores = b.voronoi(co, scale=160.0, out="Distance")
    blot = b.noise(co, scale=40.0, detail=6.0)
    col = b.ramp(blot, [(0.3, (0.3, 0.19, 0.1)), (0.7, (0.6, 0.43, 0.26))])
    col = b.mix(b.maprange(pores, 0.05, 0.0, 0.0, 0.8), col, (0.12, 0.07, 0.03))
    nrm = b.bump(b.math("ADD", pores, blot), strength=0.4, distance=0.002)
    return b.output(b.principled(base=col, rough=0.9, normal=nrm))


@cached
def twine(name="twine", color=(0.62, 0.5, 0.32)):
    b = NodeBuilder(name)
    uv = b.coord("UV")
    fib = b.noise(b.mapping(uv, scale=(3, 200, 1)), scale=6.0, detail=6.0)
    ply = b.wave(uv, scale=40.0, distortion=0.5, detail=1.0, direction="Y")
    col = b.mix(b.maprange(fib, 0.3, 0.7, 0.0, 1.0), tuple(c * 0.6 for c in color), color)
    nrm = b.bump(b.math("ADD", fib, ply), strength=0.5, distance=0.001)
    return b.output(b.principled(base=col, rough=0.9, normal=nrm, sheen=0.6))


@cached
def leaf(name="leaf", color=(0.12, 0.3, 0.08)):
    b = NodeBuilder(name)
    uv = b.coord("UV")
    sep = b.node("ShaderNodeSeparateXYZ")
    b.link(uv, sep.inputs[0])
    u, v = sep.outputs[0], sep.outputs[1]
    mid = b.maprange(b.math("ABSOLUTE", b.math("SUBTRACT", u, 0.5)), 0.0, 0.04, 1.0, 0.0)
    side = b.math("ABSOLUTE", b.math("SINE", b.math("MULTIPLY", b.math("ADD", v, b.math("MULTIPLY", b.math("ABSOLUTE", b.math("SUBTRACT", u, 0.5)), 0.6)), 44.0)))
    veins = b.math("MAXIMUM", mid, b.maprange(side, 0.93, 1.0, 0.0, 0.5))
    ob = b.coord("Object")
    blot = b.noise(ob, scale=20.0, detail=6.0)
    col = b.mix(b.maprange(blot, 0.3, 0.7, 0.0, 1.0), tuple(c * 0.7 for c in color), color)
    col = b.mix(b.math("MULTIPLY", veins, 0.5), col, (0.35, 0.5, 0.2))
    nrm = b.bump(b.math("SUBTRACT", 0.0, veins), strength=0.25, distance=0.001)
    p = b.principled(base=col, rough=0.42, normal=nrm, sss=0.25, sss_radius=(0.3, 1.0, 0.2), sss_scale=0.004, coat=0.2)
    return b.output(p)


@cached
def painted(name="paint", colors=((0.05, 0.12, 0.35), (0.45, 0.04, 0.05)), under=(0.3, 0.19, 0.1),
            split_z=0.0):
    """四分割の紋章塗り。剥がれた所から下地（木）が見える。"""
    b = NodeBuilder(name)
    ob = b.coord("Object")
    sep = b.node("ShaderNodeSeparateXYZ")
    b.link(ob, sep.inputs[0])
    qx = b.math("GREATER_THAN", sep.outputs[0], 0.0)
    qz = b.math("GREATER_THAN", sep.outputs[2], split_z)
    q = b.math("ABSOLUTE", b.math("SUBTRACT", qx, qz))
    col = b.mix(q, colors[0], colors[1])
    blot = b.noise(ob, scale=8.0, detail=6.0)
    col = b.mix(b.maprange(blot, 0.3, 0.7, 0.0, 0.35), col, tuple(c * 0.6 for c in colors[0]))
    chips = b.noise(ob, scale=26.0, detail=8.0, rough=0.7)
    scr = b.noise(b.mapping(ob, scale=(1, 1, 30), rot=(0, 0.5, 0)), scale=12.0, detail=2.0)
    ao = b.ao(0.02, inside=True)
    edge_wear = b.maprange(ao, 0.8, 0.4, 0.0, 1.0)
    chip = b.math("MAXIMUM", b.maprange(chips, 0.66, 0.7, 0.0, 1.0), b.maprange(scr, 0.7, 0.74, 0.0, 1.0))
    chip = b.math("MAXIMUM", chip, b.math("MULTIPLY", edge_wear, b.maprange(chips, 0.45, 0.55, 0.0, 1.0)), clamp=True)
    col = b.mix(chip, col, under)
    col = _grime(b, col, (0.03, 0.025, 0.02), 0.7, 0.03)
    r = b.mixf(chip, 0.45, 0.8)
    nrm = b.bump(b.math("SUBTRACT", 0.0, chip), strength=0.2, distance=0.002, normal=b.edge(0.002))
    return b.output(b.principled(base=col, rough=r, normal=nrm, coat=0.2, coat_rough=0.5))


@cached
def fur(name="fur", color=(0.3, 0.18, 0.09), tip=(0.62, 0.48, 0.32)):
    """獣毛。メラニン量で色を決め、背筋は濃く、毛先はまばらに明るくする。"""
    b = NodeBuilder(name)
    info = b.node("ShaderNodeHairInfo")
    ob = b.coord("Object")
    sep = b.node("ShaderNodeSeparateXYZ")
    b.link(ob, sep.inputs[0])
    blot = b.noise(ob, scale=5.0, detail=4.0)
    stripe = b.maprange(b.math("ABSOLUTE", sep.outputs[0]), 0.05, 0.22, 1.0, 0.0)
    rand_tip = b.maprange(info.outputs["Random"], 0.0, 1.0, 0.2, 1.0)
    tip_mask = b.math("MULTIPLY", b.maprange(info.outputs["Intercept"], 0.55, 1.0, 0.0, 1.0), rand_tip)
    mel = b.maprange(blot, 0.3, 0.7, 0.72, 0.84)
    mel = b.mixf(stripe, mel, 0.95)
    mel = b.mixf(tip_mask, mel, 0.5)
    h = b.node("ShaderNodeBsdfHairPrincipled", _parametrization="MELANIN")
    b.link(mel, h.inputs["Melanin"])
    h.inputs["Melanin Redness"].default_value = 0.75
    h.inputs["Random Color"].default_value = 0.15
    h.inputs["Roughness"].default_value = 0.4
    h.inputs["Radial Roughness"].default_value = 0.6
    h.inputs["Coat"].default_value = 0.25
    return b.output(h)


@cached
def emission(name="glow", color=(0.6, 1.0, 0.85), strength=8.0):
    b = NodeBuilder(name)
    return b.output(b.node("ShaderNodeEmission", Color=color, Strength=strength))


@cached
def matte(name="matte", color=(0.02, 0.018, 0.016), rough=0.8):
    b = NodeBuilder(name)
    return b.output(b.principled(base=color, rough=rough))


@cached
def stitch(name="thread", color=(0.72, 0.62, 0.42)):
    b = NodeBuilder(name)
    return b.output(b.principled(base=color, rough=0.75, sheen=0.5))


@cached
def feather(name="feather", color=(0.88, 0.85, 0.8), bar=(0.25, 0.2, 0.17)):
    b = NodeBuilder(name)
    uv = b.coord("UV")
    sep = b.node("ShaderNodeSeparateXYZ")
    b.link(uv, sep.inputs[0])
    u, v = sep.outputs[0], sep.outputs[1]
    barbs = b.math("SINE", b.math("MULTIPLY", b.math("ADD", v, b.math("MULTIPLY", b.math("ABSOLUTE", b.math("SUBTRACT", u, 0.5)), 0.8)), 420.0))
    bars = b.math("GREATER_THAN", b.math("SINE", b.math("MULTIPLY", v, 30.0)), 0.55)
    col = b.mix(bars, color, bar)
    rach = b.maprange(b.math("ABSOLUTE", b.math("SUBTRACT", u, 0.5)), 0.0, 0.03, 1.0, 0.0)
    col = b.mix(rach, col, (0.92, 0.9, 0.85))
    nrm = b.bump(barbs, strength=0.3, distance=0.0005)
    return b.output(b.principled(base=col, rough=0.6, normal=nrm, sheen=0.8, sss=0.2, sss_scale=0.002))
