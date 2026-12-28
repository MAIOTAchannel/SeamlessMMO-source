# ゲームプレイのパーティクル

最終確認: 2026-12-04（develop 6876b29f）

クライアントの表示専用です。命中・回復・採集の成否、HP、移動、報酬などのサーバー判定は変更しません。

## 発生条件

| 場面 | 表示 |
| --- | --- |
| 受理済み攻撃 | 振り抜き時の短い軌跡。確定ダメージとは別の演出 |
| 正の確定ダメージ | 攻撃者側の対象表面に火花。通信には接触座標がないため Collider からの表示上の推定位置 |
| 防御・回復・死亡 | 受信した確定通知に応じた色と動き |
| 採集成功 | 操作開始時に記録した採集対象。失敗・期限切れ・転送後の古い対象では表示しない |
| 歩行・着地 | 接地面の位置。静止・空中・死亡・座標転送では足煙を出さない |
| レベル上昇 | 初回状態受信を基準とし、その後のローカルキャラクターの上昇だけを表示 |
| 環境 | SceneProfile に明示した配置物の局所位置。シーンのロード／アンロードに追従 |

## 調整

設定画面のグラフィックスにある「パーティクル品質」で、新規演出を「なし・低・高」に切り替えます。既存の攻撃予兆はこの装飾設定で消しません。

`unity/Assets/_Client/Resources/GameplayParticles/GameplayParticleSceneProfile.asset` の各項目で、シーン名、ルートからの正確なパス、局所位置、種類、倍率、発生間隔を調整できます。存在しないパスでは発生しません。シーンごとの環境配置はこのアセットで追加します。

見た目の数値は `GameplayParticleCatalog.cs` に集約しています。外部素材を必要としない URP シェーダーを Resources に保存し、ビルドに含まれるようにしています。

新規演出は最大48系統・1500粒、距離による間引きとフレーム当たりの発生制限を使用します。これらは負荷の上限であり、実機でのフレームレートを保証する値ではありません。既存のアセットに含まれる ParticleSystem は別管理です。

## 過去の環境配置と確認記録

以下は2026-09-28の記録を保持したもの（未確認: 今回は当時の画像・XML・Transform検査を再実行していない）。当時の未コミット状態は現在の作業ツリーを表さない。

StarterMeadowA の火鉢・水辺・植生、StarterTownB の噴水・煙突を対象に、Unity Editor の実際の Transform／Renderer を確認して配置データを作成しました。StarterMeadowA は63設定、StarterTownB は7設定で、70設定すべての参照先が存在し、有効であることを確認しました。既存の煙と重複する煙突には追加しません。音響・パーティクルの環境プロファイルは、対応するシーンと記録済みのパスが存在する場合だけ有効です。配置元の `.unity` シーンは別の未コミットのアート作業であり、この統合には含めません。

実行したテスト、画像、配置点の検査結果は `outputs/gameplay-particles-20260928/` に保存しています。Editor での表示確認と、実サーバーへ接続した複数クライアントの確認は区別して記録します。


## 検証結果（2026-09-28）

- Unity 6000.3.16f1 のルートプロジェクトでコンパイルを確認。
- パーティクル16件、canonical採集UI 7件、設定15件、攻撃アニメーション12件、計50件のEditModeテストが成功。
- 17種類を専用PreviewSceneで描画し、2シーンの配置前後を確認。画像はEditorでの再現表示であり、実サーバー接続のE2Eではありません。
- 実装担当とは別のGPT Solレビュー工程で承認。

実サーバー接続の2クライアント同時確認、Playerビルド、実機のFPS・GC・GPU負荷測定は未実施です。環境プロファイルを新規配置したのは上記2シーンです。他シーンの既存アセット内パーティクルの一括最適化は行っていません。カスタムシェーダーの輪郭は滑らかですが、深度交差をぼかすSoft Particles方式ではありません。

パーティクルと音響の実装は `develop` に統合しています。共有ワークスペースの既存変更を保持し、分離worktreeにはルート側の音響依存コードがすべて含まれていなかったため、コンパイル確認の対象はルートプロジェクトです。

## 現在の統合検証（2026-09-28）

`develop` 統合後、Unity 6000.3.16f1 の CLI で EditMode テスト90件中90件が成功しました。破棄済み `ClientSettingsService` の fake-null 回帰テストを含みます。結果 XML は `outputs/gameplay-audiovisual-integration-20260928/editmode-results.xml` に保存しています。新たな実サーバー接続の複数クライアント確認および Player ビルドは実施していません。

## 現行コードとの照合

- 実装は `unity/Assets/_Client/Scripts/System/GameplayParticle{Runtime,Catalog,EntityEmitter,WorldRuntime,SceneProfile}.cs`。Runtimeの上限は48系統・1500粒・1フレーム180粒、距離定数はnear 20／far 45／environment 35。
- WorldRuntimeは0.15秒tick、カメラから35以内、1tick最大5発生。Resourcesの明示profileを使い、batchmodeではbootstrapしない。
- 表示専用Shaderは `unity/Assets/_Client/Resources/GameplayParticles/GameplayParticleSoftDisc.shader`。Frostの採集表示は `unity/Assets/_Client/Scripts/FrostUI/Hud/FrostGatherPromptPresenter.cs` にある。演出通知の接続元は `System/ClientCombatSystem.cs` 等。
- 関連テストは `unity/Assets/Tests/EditMode/GameplayParticleRuntimeTests.cs`、`GameplayParticleCorrelationTests.cs`、`GameplayParticleIntegrationTests.cs`。今回の実行結果はない。

実サーバーとの通知互換、Frost設定画面の実表示、配置70件の現在の参照先、Player・実機負荷は（未確認: 静的照合のみで再測定していない）。
