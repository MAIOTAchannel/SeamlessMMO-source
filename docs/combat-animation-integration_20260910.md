# 戦闘アニメーションの差し替え

## 完了範囲

1. 通常攻撃を Quaternius UAL2 Standard の `Sword_Regular_A` と `Sword_Regular_A_Rec` に変更。Humanoid の Motion Node は実階層の `Armature/root`。Root Motion と Foot IK は無効。
2. 右手に剣を取り付け、刃の向き・位置を修正。見た目用の剣には衝突判定を持たせない。
3. 攻撃は等速、復帰は 1.6 倍。入力時は 0.075 秒、攻撃から復帰・復帰から移動は各 0.10 秒でブレンド。受理済み連続攻撃は旧動作と混ぜながら新しい攻撃の時計を即時開始する。短い剣の軌跡は打点周辺だけ表示する。
4. 本体の受理パケット、移動表示、死亡・復活、サーバーの通常攻撃判定へ統合。既存の通信形式・スキル効果は維持。

## 回避・死亡の修正

初回検証では回避の浮遊と死亡時の棒立ちを見逃していたため、両項目を修正して再検証した。

- 回避は旧 Quaternius 素材の Roll、死亡は同じ配布 FBX に含まれていた Death を使用する。死亡クリップは約 2.292 秒で倒れ、その最終姿勢を保持する。
- `GroundedCombatMotionBuilder.BuildGroundedClips` は UnityChanSSU の全スキン表面を 120 Hz で測り、接地高さだけを Humanoid `RootT.y` カーブへ焼き込む。配布素材の骨回転と再生時間は維持する。実行時のメッシュ計算や同期エンティティの位置補正は追加していない。
- 生成した `GroundedRoll.anim` と `Death.anim` は現在の UnityChanSSU 専用。アバターを変更するときは再生成・表示確認が必要。
- 死亡中は攻撃・回避を受け付けず、剣の軌跡を止める。同じ ID の HP が正値へ戻れば死亡保持を解除する。死亡中の再初期化と HP 0 の初期同期にも対応する。
- 実モデルの全表面を 120 Hz で測る接地テスト、シリアライズした死亡通知から同 ID の HP 復活までのテスト、死亡中の再初期化テストを追加した。
- 最終 GPU 映像の接地誤差は回避 -2.44〜+1.04 cm、死亡 -2.76〜+3.87 cm。死亡終端は 3.5 秒まで同一姿勢を保持する。薄い衣装やモデル体格による数 cm の誤差は残る。

## 打点とキャンセル

通常攻撃の判定は受理後 0.25 秒。従来の 0.30 秒クールダウンは維持する。位置は打点時点の攻撃者位置、方向は受理時の方向を使う。表示側はモデルだけを受理方向へ向け、ネットワーク同期するエンティティの位置・回転は変更しない。

未着弾の攻撃は回避・死亡・登録解除・システム停止で取り消す。打点でも実体の同一性、生存、セッション、prewarm 状態を確認する。フレーム遅延時に同一人物の次の攻撃を受理しても、前の攻撃を上書きしない。

非致死の被弾では従来どおり HP 表示を更新し、攻撃を中断しない。スキルの即時効果は今回の通常攻撃の遅延判定とは別経路。

## 検証

- 実 UnityChan と本体 Presenter を使った単発・復帰・連打・方向・回避・死亡・再初期化・剣 Collider / Trail のテスト。
- 実 ServerCombatSystem の受理処理、範囲判定、HP 適用を含む結合テスト。早すぎる命中、二重命中、死亡、prewarm、ID 再利用、打点時の移動を確認。
- 関連スキル・通信パケットの回帰テストを含め、修正後の専用 worktree では 64 件成功。
- `CombatAnimationValidationCli.RenderRuntimeAnimationValidation` は本体と同じ再生コードで、単発、0.30 秒間隔の連打、移動中の攻撃と復帰、打点前の回避・死亡を GPU 描画する。出力先は Unity プロジェクト内の `OutputCombatAnimationValidation`。
- 30 fps の映像で打点は最初の後続フレーム（0.2667 秒等）に観測される。サーバーの 0.25 秒判定はテストで別途確認する。
- オフライン描画では接地状態と時間を明示し、Trail の頂点を直近 0.075 秒の剣先履歴から再構成する。実ゲームの TrailRenderer は通常の実時間更新を使用する。

修正後の専用 worktree と本体の最終テストは、ともに **64 件成功・失敗 0・スキップ 0**。今回の修正 13 ファイルは専用 worktree と SHA-256 が一致する。回避・死亡・復活の実装・テスト・最終 GPU 映像は独立レビューで承認済み。

最新の検証記録は `P:/UnityProjects/SeamlessMMO-combat-animation-integration/verification/main-motion-fix-tests.xml`、映像は同 worktree の `unity/OutputCombatAnimationValidation/combat-runtime.mp4`。これは通常攻撃経路の自動結合テストと本体コードによる戦闘条件の再現確認であり、実ネットワークでの複数クライアント操作試験は別途記録する。

素材の出典・CC0 表記と元 FBX の SHA-256 は `unity/Assets/_Shared/ThirdParty/Quaternius/UAL2/NOTICE.md` に記録した。シーン、Packages、既存の並行作業の差分は取り込み対象に含めていない。

## 実ネットワーク・2 クライアント検証

`verification/network/run-002` で、今回のコードから作った実 Unity クライアント 2 プロセスと実 Unity ZoneServer、実 .NET Auth / ZoneManager / Gateway を接続して成功した。専用の一時アカウント・動的ポートを使用し、検証後に起動したプロセスを終了した。

- 両クライアントの自分の ID と相手のスポーン ID が相互に一致。
- 攻撃側 `16777234` の受理後、観測側 `16777233` で Attack の再生、剣の Trail、Dodge の再生、4.000 m の移動を確認。
- 両クライアントは 35 秒の検証を完了し、終了コード 0。タイムアウトなし。
- この通信確認は描画なしの Development Player。通常の Player サブターゲットを使い、通信・Animator・Transform の実コードを実行する。検証専用ビルド時だけ shader variant を除去しており、通常配布用の実行ファイルではない。見た目は別の GPU 映像で検証した。
- 死亡・復活の姿勢は前述の実モデルテストと GPU 映像で確認した。通信ログには NPC による死亡とサーバーの復活も記録されたが、2 クライアントで死亡・復活姿勢まで自動判定したとは扱わない。

証拠は `P:/UnityProjects/SeamlessMMO-combat-animation-integration/verification/network/run-002/summary.json` と同フォルダの `actor.jsonl` / `observer.jsonl`。検証ヘルパー・専用ビルド・ログは専用 worktree に置き、本体へは取り込んでいない。
