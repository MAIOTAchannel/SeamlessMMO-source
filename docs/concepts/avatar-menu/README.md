# アバター空間メニュー コンセプト（引き継ぎ）

作成: 2026-09-24　ブランチ: `feature/client-ui-seamless-wvrotg`
関連: `docs/client-ui-seamless-design_20260924.md`（T1・T2 実装済み、§2・§5.5・T6〜T8 は本コンセプトに合わせて改訂予定）

three.js と HTML で作った動くモックアップ。Tesseract が使えないクラウド環境で作成したため、HTML を 1 コマずつ撮影して動画にしている。

## 決定済みの方針（ユーザー確認済み）

| 項目 | 決定内容 |
|---|---|
| メニューの型 | Esc で継ぎ目の線が上下に開き、ワールドとは別の空間にアバターが立つ。ページごとにカメラ距離を変える（キャラクター→バッグで寄る、スキルで引く） |
| 背景 | B「霧の朝」（青灰の空 → 淡い霧色、`index.html` の `THEMES.mist`） |
| UI 配色 | Frost：白いガラス面 `rgba(246,249,252,.88)`、文字 紺 `#1B2A3D` / `#4B5C71` / `#7F8EA0`、アクセント 空色 `#1C95D4`。黒×黄は使わない |
| 画面構成 | 上部に `Q ◀ タブ ▶ E` と所持通貨。右は角丸カードではなく画面端から溶け込む面。装備枠はアバターの左右 3 つずつ。操作はボタンではなく `[F] 装備する` 等のキー表示 |
| アイテム表示 | 文字ではなくアイコン。暗い地に希少度の色がにじむ枠（灰/緑/青/紫/橙） |
| アイコンの質感 | アニメ調ではなく写実寄り・高級感。3D モデルを撮影した画像にする（2026-09-24 に Blender 製へ置き換え済み） |

## 未解決・次にやること

1. **アイコン**：three.js の `icons.js` を廃止し、`blender/` のスクリプトで Blender(Cycles) に全 19 種を作らせて `icons/*.png`（512px・背景透過）に撮影する方式にした。形は断面の頂点列を明示して作り、爪先・かかと・刃・宝石の稜線など意図した角を持たせている。靴は屈曲じわと縫い目、外套は布シミュレーション、毛皮はヘア、薬瓶は吸収と散乱を持つ液体。本番のゲーム内アイコンは、実際の装備モデルを Unity で同じ構図に撮る方針のまま。
2. スキルのノードとショートカット欄は漢字 1 文字のまま。
3. 空の装備枠（頭・装飾）の影絵は、兜・首飾りの PNG を白い影にして表示。
4. アバターは仮の簡易モデル。
5. 設計書の §2（配色）、§5.5（メニュー）、§6（アイコンは範囲外）、T6〜T8 をこのコンセプトに合わせて書き直してから Unity 実装に入る。T2 で作ったタイトル・ログイン画面（黒×琥珀）も Frost 配色へ合わせる。
6. T2 は Unity でコンパイル・実行していない。ローカルで以下を確認すること：
   - `SeamlessMMO/Scenes/Generate Frontend Scenes` を実行（StartScene / LoginScene は手で編集した YAML のため）
   - EditMode テスト（`FrontendSceneTests`、`SeamlessLoginControllerTests` を含む）
   - `-ui seamless` と Legacy の両方で StartScene → LoginScene → ゲーム

## ファイル

| ファイル | 内容 |
|---|---|
| `index.html` | メニュー全体（タイムライン、ワールド、アバター空間、UI）。`window.renderAt(t)` で任意時刻を描画。URL 引数 `?theme=mist&ui=frost`（`ui=ivory` は比較用の別案） |
| `blender/` | アイテムアイコンのモデルと撮影。`build_icons.py`（撮影・照明・カメラ）、`lib.py`（形状生成）、`materials.py`（質感）、`items*.py`（各アイテム） |
| `icons/` | 撮影済みのアイコン PNG（512px・背景透過）。`index.html` と `icontest.html` が読む |
| `render.mjs` | 静止画・動画フレームの書き出し |
| `shot.mjs` / `icontest.html` | アイコン一覧だけの確認用 |
| `media/` | 最新の動画（25 秒）・バッグ画面・アイコン一覧・配色比較 |

## 動かし方

```powershell
cd docs/concepts/avatar-menu
npm install
npx playwright install chromium
copy ..\..\..\unity\Assets\_Client\Fonts\NotoSansJP-Regular.otf .
copy ..\..\..\unity\Assets\_Client\Fonts\NotoSansJP-Bold.otf .

# 静止画（秒を指定）→ stills/
node render.mjs stills 5 11.8 16.3

# 動画 → frames/ に 750 枚 → ffmpeg で結合
node render.mjs video
ffmpeg -framerate 30 -i frames/f%05d.jpg -c:v libx264 -pix_fmt yuv420p -crf 20 AvatarSpaceMenu.mp4

# アイコン一覧 → stills/icons.png
node shot.mjs icontest.html stills/icons.png

# アイコンを撮り直す（Blender 5.1、GPU があれば自動で使う。全 19 種で約 1 分）
& "C:\Program Files\Blender Foundation\Blender 5.1\blender.exe" -b --factory-startup -P blender/build_icons.py -- --samples 256
# 一部だけ撮る
& "C:\Program Files\Blender Foundation\Blender 5.1\blender.exe" -b --factory-startup -P blender/build_icons.py -- --only boots,sword
```

`render.mjs` はソフトウェア描画（SwiftShader）の起動引数を付けている。GPU のある環境では外してよい。
