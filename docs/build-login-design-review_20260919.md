# ビルド・ログイン経路の設計レビュー（2026-09-19）

## 調査範囲

基点は `cd8b520b`。制御パネル、Unity のビルド入口、認証、Gateway セッション確立、既存 CI/E2E を確認した。元 checkout の未コミット変更（Editor フォルダ移動、シーン等）を保持するため、修正と試験は `codex/build-login-reliability-20260919` の専用 worktree で行う。

ユーザーが経験した直近のエラーメッセージは未取得。以下はコードから確認した欠陥と今回の再現結果であり、過去の全障害が同一原因だったとは断定しない。

## 問題点と修正方針

| 優先度 | 問題 | 根拠・影響 | 修正方針 |
|---|---|---|---|
| 高 | 標準起動構成とクライアントの通信仕様が不一致 | `Client.cs` は通常 `SessionHello2Packet` を送信。`GatewayServer.OnSessionHello2` は Remote 以外を `ProtocolMismatch` で拒否するが、制御パネルの既定は Legacy。認証成功後に接続を拒否される組み合わせになっている。 | 通常起動を Remote に統一。Legacy は実証用として明示し、通常クライアントとの組み合わせを開始前に拒否する。v1 を通常クライアントへ復活させない。 |
| 高 | 起動成功と利用準備完了が混同されている | 制御パネルの一括・個別起動に、依存サービスの待機失敗後も続行し `ok: true` を返す経路がある。 | 依存サービスが応答しなければ失敗箇所を返して後続起動を止める。ポート応答をゲームへの参加成功とは扱わない。 |
| 高 | 認証待ちにアプリケーション側の期限がない | `AuthClient` の RPC は期限・キャンセル未指定。`Client.StartSessionAsync` の Gateway 用10秒期限は認証終了後にしか始まらない。 | 認証操作全体に有限の期限を設け、登録・再ログインでも予算を共有する。期限切れを利用者キャンセルと区別し、再試行可能な失敗を返す。 |
| 高 | ビルド対象の準備順序が逆 | `BuildSet` は Addressables を生成してから `Build` 内でターゲットを切り替える。制御パネルのバッチ起動にもターゲット指定がない。 | Addressables と出力の変更前に対象を確定・検証。バッチはターゲットを起動引数で指定する。 |
| 中 | ビルド鮮度の判定が成果物と入力の対応を証明しない | exe と成功 stamp の時刻で判断し、設定・一部アセットの変更、削除、必要 Zone 成果物の不足を見落とし得る。 | 入力一覧のスナップショットと必要成果物の存在を確認し、ビルド中の変更を成功 stamp で隠さない。 |
| 中 | 従来のスモーク試験が通常クライアントの接続契約を代表していない | `TestCluster` は Legacy Gateway、`TestGameClient` は v1 が既定。これらの成功だけでは通常 Unity の v2 ログインを保証できない。 | Unity の AuthClient 実ソースを使う認証試験と、v2 Remote セッション・Zone 参加に絞った試験を追加する。 |

Unity の公式 API は、バッチ中の `SwitchActiveBuildTarget` をサポートせず、起動時の `-buildTarget` 指定を求めている。
[Unity 6 API](https://docs.unity3d.com/cn/6000.0/ScriptReference/EditorUserBuildSettings.SwitchActiveBuildTarget.html)

## 基準試験

- `.NET` 全ソリューション Release ビルド: 成功、125警告、0エラー。
- `AuthToGatewayE2ETests`: 33件成功。Legacy 経路の結果であり、Unity 本体の成功とは区別する。
- `AdventureTrailRemoteE2ETests`: 1件失敗。v2 セッション確立・Zone 参加・採取・合成までは進み、装備の結果待ちで失敗した。この既存の冒険操作問題はログイン修正の対象に混ぜない。
- 起動中の Unity は CLI 一覧に現れたが、`recompile_status` は30秒でタイムアウト。現在の Unity コンパイル・実ビルド成功の証拠にはならない。

## 残る設計上の課題

バックエンド CI は通常の pull request をトリガーとしておらず、Unity CI はライセンス未設定時に実行を省略する。このレビューだけでは実際のリポジトリの Secrets・保護ルールの設定までは確認していない。マージ前の必須検証と「未実行」の扱いを明示する必要がある。

通常起動、Legacy 実証、Remote E2E、実 Unity の受入は異なる経路である。ビルド成功、プロセス起動、認証成功、セッション確立、Zone 参加をそれぞれ別の結果として記録し、途中段階の成功を全体の成功に置き換えない。

## 修正後の検証とレビュー

Luna が認証、Unity ビルド入口、制御パネルを分担して実装した。認証とビルド入口は Sol が要件・差分・結果ファイルを独立レビューし承認、制御パネルは親担当が差分をレビューした。

| 検証 | 結果 | 証拠（専用 worktree 内） |
|---|---|---|
| Unity の AuthClient 実ソースによる認証、応答なしの期限切れ後の再試行、キャンセル、v2 Remote Zone 参加、Legacy 拒否 | 6/6 成功 | `outputs/build-login-verification/unity-auth-session.trx` |
| Unity EditMode（シーン選択・ターゲット事前検証） | 6/6 成功、コンパイル成功 | `artifacts/test-results/unity-build-tests.xml` |
| Windows Client 実ビルド | 成功、約1147 MB | `artifacts/test-results/unity-client-build.log` |
| Windows Dedicated Server 実ビルド | AdventureTrailVillage / AdventureTrailGrassland とも成功、各約215 MB | `artifacts/test-results/unity-server-build.log` |
| 制御パネルの構文検査・回帰試験 | 構文検査成功、5/5 成功 | `node --check tools/control-panel/server.js` / `node --test tools/control-panel/launch-reliability.test.js` |

制御パネルは Client と Server を別プロセスでビルドし、起動時に target/subtarget を明示する。入力の内容 SHA-256 と必要成果物を確認し、同内容の再保存では鮮度を無効化しない。品質・グラフィックス設定を含む ProjectSettings 全体も入力として確認する。元 checkout での再検証では同サイズの高速な変更を時刻キャッシュが見逃す問題も再現したため、キャッシュは画面の一覧表示だけに限定した。ビルド省略の判定とビルド前後の検証では必ず内容を読み直す回帰試験を追加し、反映後に5件すべての試験を3回連続で確認した。制御パネル用の PR/push CI を追加したが、リモート CI 自体はこの作業では実行していない。

検証は基点 `cd8b520b` に今回の修正を加えた専用 worktree で実施。元 checkout の作業中シーンを含む再ビルド、ビルド済み Unity クライアントの画面操作によるログイン、GUI での異なるターゲットへの切替は未検証。ソース修正の反映時には既存のメニュー名・Editor フォルダ移動・シーン変更を保持し、検証用ビルドで既存の成果物を上書きしない。
