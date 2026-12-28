# 敵の行動記録（担当 05・06）

## 現行の採取手順（version 2、20 本）

Unity 6000.3.21f1 で以下を一度実行する。以前の version 1 の 5 本を残し、別の空ディレクトリを使用する。
所要時間は Editor 起動・import を含め数分を見込む（再採取前の見積もり）。各 tick は非スケール時間で最低 0.05 秒待ち、
各段階は必要なイベントを観測するまで継続する。単一段階の期限 12 秒を超えると、個体・試行・段階名を示してテストを失敗させる。

~~~powershell
$repo=(Get-Location).Path
$env:ZONE_BEHAVIOR_OUTPUT='P:\Temp\cstocpp-zone-records\behavior-v2'
& 'C:\Program Files\Unity\Hub\Editor\6000.3.21f1\Editor\Unity.exe' -batchmode -nographics -projectPath "$repo\unity" -runTests -testPlatform PlayMode -testFilter EnemyBehaviorRecordingTests.Record -testResults "$env:ZONE_BEHAVIOR_OUTPUT-results.xml" -logFile "$env:ZONE_BEHAVIOR_OUTPUT-editor.log"
~~~

結果 XML で Record 成功を確認する。名前は下表の定義名と試行名をハイフンで連結した JSON。各欄が 1 本、フレーム数は可変。

|定義名|route|interrupt-chase|interrupt-attack|interrupt-return|
|---|---|---|---|---|
|Enemy01_Slime|近接命中→帰還→徘徊中に死亡|追跡中に死亡|近接予備動作中に死亡|近接命中後、帰還中に死亡|
|Enemy02_Archer|矢生成→帰還→徘徊中に死亡|追跡中に死亡|発射前に死亡|矢生成後、帰還中に死亡|
|Enemy03_Guardian|通常近接命中→帰還→徘徊中に死亡|追跡中に死亡|近接予備動作中に死亡|通常近接命中後、帰還中に死亡|
|EnemyDefault|矢生成→帰還→徘徊中に死亡|追跡中に死亡|発射前に死亡|矢生成後、帰還中に死亡|
|EnemyTrailGuardian|予告→release・命中→帰還→徘徊中に死亡|追跡中に死亡|予告中に死亡、cancel|release・命中後、帰還中に死亡|

全試行は Wander→索敵→Chase から開始する。終了条件では Unity の致死ダメージを適用し、直前の実行枝が Interrupted、DeadStop が選択済み、
被弾・死亡通知が出たことを検査する。通常近接の打点は標的の実 HP 減少で検出。矢は Editor テスト用ローダーで実 Arrow.prefab を
Instantiate し、既存の FireProjectile 経路が entity 登録と ProjectileMovement 初期化まで済ませたことを検査する。発射位置・速度・owner・damage を採取する。
この試行の矢は発射後に自走させない。Addressables 配信と飛翔・着弾の検証は範囲外。

従来のフレーム項目に加え、phase、kill、before/after（敵の位置）、input（水平移動入力 XYZ）、arrows（その tick の実生成）、
victimDamage（標的の HP 減少）を記録する。時計は delta、time、unscaled を別々に渡す。戦闘後の return 開始時だけ
位置を (0,0,3) に設定し、帰還中の歩行を観測する。各 tick の水平移動は AI が実際に設定した入力 × AppliedMoveSpeed × delta を使う
テスト用平面移動。replay も入力と位置を計算し、移動・BB・7枝の状態・通知・攻撃結果を各 tick で照合する。

~~~powershell
$repo=(Get-Location).Path
docker run --rm -v "${repo}:/src:ro" -v seamless-cpp-build:/build -v "${env:ZONE_BEHAVIOR_OUTPUT}:/capture:ro" -w /src seamless-cpp-dev:latest sh -ec 'for enemy in Enemy01_Slime Enemy02_Archer Enemy03_Guardian EnemyDefault EnemyTrailGuardian; do for scenario in route interrupt-chase interrupt-attack interrupt-return; do f="/capture/$enemy-$scenario.json"; echo "$f"; /build/zone-0506/zone/behavior_replay "$f"; done; done'
~~~

各 20 本の最終出力が実フレーム数に続く frames matched、終了コード 0 で照合成功。以下の 80 フレーム固定の記述と実測表は version 1 の履歴。

## PlayMode 採取と再生

PowerShell で、このチェックアウトのルートから実行する。空の出力先を使う。
記録はテスト用に複製した定義で採る。敵と床を固定し、プレイヤーを近距離と遠距離の間で動かす。
作業担当は Unity を起動していない。実測との照合は記録待ち。

~~~powershell
$env:ZONE_BEHAVIOR_OUTPUT = "$PWD/server-cpp/zone/tests/local-behavior-capture"
& 'C:/Program Files/Unity/Hub/Editor/6000.3.21f1/Editor/Unity.exe' -batchmode -nographics -projectPath "$PWD/unity" -runTests -testPlatform PlayMode -testFilter EnemyBehaviorRecordingTests.Record -testResults "$env:ZONE_BEHAVIOR_OUTPUT-results.xml" -logFile "$env:ZONE_BEHAVIOR_OUTPUT-editor.log"
foreach ($name in 'Enemy01_Slime','Enemy02_Archer','Enemy03_Guardian','EnemyDefault','EnemyTrailGuardian') {
    ./server-cpp/tools/dev.ps1 /build/zone-0506/zone/behavior_replay "/src/server-cpp/zone/tests/local-behavior-capture/$name.json"
    if ($LASTEXITCODE) { throw "replay failed for $name" }
}
~~~

各ファイルは JSON version=1、1 個体 80 フレーム。definition と controller を別途記録する。configured は Configure 時の scaled 秒。
move、chase、arrival、detect、deaggro、leash、range、cooldown、recovery、windup、angle は個体に渡した定義の実効値。
Enemy03 と TrailGuardian は同じグラフでコントローラーが異なる。足場、初期位置と向き、索敵候補 ID 810001、
徘徊半径 0、再抽選間隔 3 秒は固定。移動入力は更新するが、この行動比較では移動物理を進めない。
攻撃判定の投射物の生成を切り、実際の予備動作・予告通知を GatewayConnector のローカル送信前バッファで採る。

frames の各要素には frame、time、unscaled、delta、player (XYZ)、state（Wander=0、Chase=1、Attack=2、Return=3、Dead=4）、
active（資産の子添字、未選択=-1）、target、anchor、wander、search、retarget、ready、release、speed、windup と
notifications（順序付き attack / telegraph / release / cancel）が入る。replay は同じ時刻と位置を使い、各 tick 終了時の状態、
実行中の枝、通知の順序、Blackboard を比較する。時刻と座標の許容差は 1e-5。成功は 0、不一致は 1、入力異常は 2。
フレーム内で開始と終了の両方を迎えた枝はフレーム末尾の active には現れない。C++ 側では start/end イベントを別途保持する。

## ホストへの引き渡し

- 07 は zone/README.md の順序で候補 ID を渡す。11 はスケール済み時刻をスポーンと徘徊、非スケール時刻を索敵・戦闘へ渡す。AI と PlayerMovement は各 Unity Update に対応する別の更新口。
- EntityHealth は予約拒否を filter より先に処理する。commit / cancel は値イベントであり、09 はチケットの所有者と token を保ったままメインループへ完了結果を返す。拒否や不明な結果では生存中 HP を残して再利用を止める。
- 11 は health の pending_death を EnemyBrain.start_pending_death に渡し、died で finish_death を一度だけ呼ぶ。DeathReceipt が report_reward を立てた場合だけ従来の撃破報酬を渡す。08 の死亡配信は despawn より先。
- 生成要求と完了は別操作。敵の地面スナップ、登録、実体破棄はホストと場面登録担当が行う。実行中の Arrow には常設形状を登録しない。
nodes は全 7 枝の CurrentStatus を資産順に記録する（0 未開始、1 Running、2 Success、3 Failure、4 Waiting、5 Interrupted）。active が終了済みの枝を指す defer フレームも両方照合する。

## Unity 6000.3.21f1 実記録の初回照合

コーディネーターが採取した PlayMode テスト EnemyBehaviorRecordingTests.Record の 5 本を照合した。全 400 フレームが一致した。全記録で観測された行動は、固定位置での Wander 継続のみ。今回の入力で状態機械・移動・物理の差は検出されなかった。上の「記録待ち」は採取前の履歴である。

|記録|Unity frame|一致／総数|最初の差（状態・BB・ノード・通知）|終了コード|記録中の非スケール経過秒|
|---|---|---:|---|---:|---:|
|Enemy01_Slime|11–90|80/80|なし|0|0.099907|
|Enemy02_Archer|92–171|80/80|なし|0|0.039809|
|Enemy03_Guardian|173–252|80/80|なし|0|0.055549|
|EnemyDefault|254–333|80/80|なし|0|0.043556|
|EnemyTrailGuardian|335–414|80/80|なし|0|0.063297|

各 JSON の state=0、active=6、nodes=[0,0,0,0,0,0,1]、target=-1、windup=false、notifications=[] が全 80 フレームで一致した。retarget は各ファイルで 80 通り。位置を近づけたのは 9–66 サンプル目だが、初回の索敵はプレイヤーが 100 m 先にいるときに終了し、全記録が次回索敵期限（初回 unscaled + 0.25 秒）より前に終わった。captureDeltaTime=0.05 で進む scaled 時刻を、攻撃・索敵の待ち時間として数えることはできない。

~~~powershell
$repo=(Get-Location).Path
docker run --rm -v "${repo}:/src:ro" -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' -v 'P:\Temp\cstocpp-zone-pack\v1-a:/pack:ro' -w /src seamless-cpp-dev:latest sh -c 'for f in /records/behavior/*.json; do echo "$f"; /build/zone-0506/zone/behavior_replay "$f"; echo "exit=$?"; done'
~~~

出力は各ファイルとも 80 frames matched、exit=0。replay は記録の時刻・定義値・位置と固定床を使用する。今回の照合で実 pack の物理シーンを走行した証拠は得ていない。

### 次回の一括採取に含める場面

|個体|今回観測|追加場面と観測対象|
|---|---|---|
|Slime / Enemy03|静止徘徊|索敵範囲内・射程外で Chase を継続し、接近して通常近接の予備動作・命中を記録。その後に対象を遠ざけて Return → Wander。各個体で戦闘中に死亡させる別試行。|
|Archer / Default|静止徘徊|同じ追跡・帰還・死亡に加え、空にしていた projectileKey を有効にし、生成完了・発射方向・owner・命中／消滅を記録。攻撃予備動作中に対象を外し発射されない試行も行う。|
|TrailGuardian|静止徘徊|追跡・帰還・死亡に加え、固定扇形の予告開始→標的移動→release と硬直を記録。別試行で release 前に対象喪失・死亡を起こし、同一 actionId の cancel と release 不発を照合。通常近接の Enemy03 と区別する。|
|全個体の移動・中断|未観測|非ゼロの徘徊目標、anchor から離れた帰還、FallRecovery や上位枝による中断を含める。開始・更新・終了の順番とフレーム内回数にはノード実行の時系列観測が必要。|

追加案は、固定 80 tick の打ち切りから非スケール期限と実際の状態／イベントに基づく段階切替へ変更すること。各試行に実時間の上限を設け、目的の枝・通知を一度も観測しなければ採取テストを失敗させる。対象の生死、敵姿勢、物理入力・乱数列、割込み、投射物、死亡通知を記録形式と replay の両方へ追加する。今回は場面設計まで。これらをまとめて実装・静的検証した後、コーディネーターに一度の PlayMode 実行で再採取を依頼する。現行ツールの再実行は不要。

## Unity 6000.3.21f1 の v2 実記録との照合

20 本、全 526 フレーム一致。各行は `定義名-場面名.json` の再生 1 回を表す。全件の終了コードは 0。

全記録で Wander から索敵し、target が 810001 の Chase に入り、水平移動入力の Z 成分が 1 になった。下表はそこからの実測経路を示す。死亡 tick では全件で DeadStop が実行され、直前の枝の状態が Interrupted (5) になり、damaged と died が記録された。「帰還完了」は帰還後の Wander の再選択を指す。

|定義|場面|追跡以降の実測経路と攻撃結果|一致フレーム|最初の差（フレーム・内容）|
|---|---|---|---:|---|
|Enemy01_Slime|route|近接命中（HP −4） → 帰還完了 → 徘徊中に死亡|33|なし|
|Enemy01_Slime|interrupt-chase|追跡中に死亡|9|なし|
|Enemy01_Slime|interrupt-attack|近接予備動作 → 死亡（命中・矢生成なし）|11|なし|
|Enemy01_Slime|interrupt-return|近接命中（HP −4） → 帰還中に死亡|19|なし|
|Enemy02_Archer|route|矢 1 本生成 → 帰還完了 → 徘徊中に死亡|48|なし|
|Enemy02_Archer|interrupt-chase|追跡中に死亡|9|なし|
|Enemy02_Archer|interrupt-attack|発射準備 → 死亡（命中・矢生成なし）|11|なし|
|Enemy02_Archer|interrupt-return|矢 1 本生成 → 帰還中に死亡|26|なし|
|Enemy03_Guardian|route|近接命中（HP −14） → 帰還完了 → 徘徊中に死亡|62|なし|
|Enemy03_Guardian|interrupt-chase|追跡中に死亡|9|なし|
|Enemy03_Guardian|interrupt-attack|近接予備動作 → 死亡（命中・矢生成なし）|11|なし|
|Enemy03_Guardian|interrupt-return|近接命中（HP −14） → 帰還中に死亡|32|なし|
|EnemyDefault|route|矢 1 本生成 → 帰還完了 → 徘徊中に死亡|40|なし|
|EnemyDefault|interrupt-chase|追跡中に死亡|9|なし|
|EnemyDefault|interrupt-attack|発射準備 → 死亡（命中・矢生成なし）|11|なし|
|EnemyDefault|interrupt-return|矢 1 本生成 → 帰還中に死亡|22|なし|
|EnemyTrailGuardian|route|予告 → release・命中（HP −18） → 帰還完了 → 徘徊中に死亡|87|なし|
|EnemyTrailGuardian|interrupt-chase|追跡中に死亡|9|なし|
|EnemyTrailGuardian|interrupt-attack|予告中断・cancel → 死亡（命中・矢生成なし）|11|なし|
|EnemyTrailGuardian|interrupt-return|予告 → release・命中（HP −18） → 帰還中に死亡|57|なし|

矢の実生成は計 4 本。TrailGuardian の release は 2 試行、cancel は 1 試行で観測した。全件で状態、Blackboard、実行枝、通知、平面移動の入力・位置、攻撃結果の照合が通った。今回の 20 場面に未到達や差異はなく、記録ツール・状態機械の修正は不要。地形上の物理移動、矢の飛翔・着弾はこの平面試験の対象外。

実行コマンドと出力末尾（PowerShell、リポジトリ直下）。

~~~powershell
$repo=(Get-Location).Path
docker run --rm -v "${repo}:/src:ro" -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' -w /src seamless-cpp-dev:latest sh -c 'for f in /records/behavior-v2/*.json; do echo "$f"; /build/zone-0506/zone/behavior_replay "$f"; echo "exit=$?"; done'
~~~

~~~text
/records/behavior-v2/EnemyTrailGuardian-interrupt-return.json
57 frames matched
exit=0
/records/behavior-v2/EnemyTrailGuardian-route.json
87 frames matched
exit=0
~~~

