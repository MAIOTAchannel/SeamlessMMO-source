# Blender tools

## house_generator.py

中世風の家（石造の 1 階 + 木組みの上階 + 切妻屋根）を生成し、Unity 用 FBX を出力します。
Blender 4.2 LTS 以降を想定しています（動作確認は 5.0.1）。

作り込み:

- 窓・扉は壁に実際に開口を空け、奥まった位置に枠・方立・無目・鉛桟・ガラスを入れる
- 1 階: 隅石、窓と扉の石の額縁、基礎、石段、扉（板張り・鉄の帯金具・取っ手）、扉上の庇、壁付けランタン
- 上階: 土台・桁・柱・窓台・まぐさ・方杖・X 字の筋交い、張り出し（ジェッティ）と根太の小口、鎧戸、花台
- 妻壁: 木組み・屋根裏の小窓
- 屋根: 瓦を 1 枚ずつ配置（行ごとに半枚ずらし、傾き・色を揺らす）、垂木の鼻、鼻隠し、破風板、棟瓦、煙突

### Blender 上で使う

1. Scripting タブで `house_generator.py` を開き、Run Script（3D カーソル位置に 1 棟できる）。
2. 以後は `Shift+A > Mesh > SMMO House` で追加し、左下の「最後の操作」パネルで幅・奥行き・階数・張り出し・屋根勾配・鎧戸や花台の有無・`Seed`（配色と細部の乱数）を調整します。

### 一括出力（コマンドライン）

```cmd
blender -b --factory-startup -P tools\blender\house_generator.py -- --batch 12 --seed 1 --out houses --preview houses\preview.png
```

- 1 棟 1 FBX。`House_<seed>_<番号>` の下に `_LOD0`（瓦 1 枚ずつ、約 2.4〜3.5 万三角形）と `_LOD1`（瓦を板で代用、約 0.4〜1 万三角形）が入ります。Unity はこの命名から LOD Group を自動で作ります。
- `--preview` を付けると、通りの両側に並べた町並み（`_street`）と 1 棟の近景（`_hero`）を Cycles で描画します。CPU 4 コアで約 6 分かかります。
- Blender の `bpy` モジュール（`pip install bpy`）からも同じ引数で実行できます。

### Unity 側の扱い

- 1 unit = 1 m。原点は家の底面中央、正面（扉）は -Y 側（Unity では -Z 側）。基礎は 0.6 m 地中に埋まるので、多少の斜面にはそのまま置けます。
- マテリアルスロット: `SMMO_Stone` / `Plaster` / `Timber` / `RoofTile` / `Glass` / `Metal` / `Paint` / `Plant` / `Lamp`。Blender 側のマテリアルはプレビュー用の手続きシェーダーなので、Unity では URP のマテリアル（Poly Haven / ambientCG のテクスチャ）に差し替えます。
- UV はワールド座標のボックス投影で、1 UV = 1 m です。テクスチャの Tiling は「1 / テクスチャが表す実寸(m)」にします（2 m 四方の石壁なら 0.5）。
- 頂点カラー `Tint` に家ごとの配色（漆喰・木材・瓦・鎧戸の色）と、石・瓦 1 つずつの明暗の揺らぎが入っています。URP Lit は頂点カラーを使わないため、Shader Graph で「テクスチャ × 頂点カラー」のシェーダーを作って使います。
- 当たり判定は MeshCollider ではなく BoxCollider を推奨します。

## check_overlaps.py

生成した家に「同じ向きの面が同一平面で重なる箇所」が無いか調べます。重なりは Cycles では黒い筋、Unity では Z ファイティング（ちらつき）になります。`house_generator.py` を変更したら実行してください。

```cmd
blender -b --factory-startup -P tools\blender\check_overlaps.py -- --seed 7 --count 8
```

外から見えない重なりは除外しますが、判定するのは軸に平行な面だけです。瓦の端など傾いた部品同士が偶然一致した数件は残ることがあります。
