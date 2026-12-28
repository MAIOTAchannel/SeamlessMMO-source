# フレンド機能

統合メニューの「フレンド」から、オンラインの候補への申請、受信申請の承認・拒否、送信申請の取消、登録済みフレンドの解除を行う。フレンド関係と未処理申請は ProgressServer の PostgreSQL に保存する。

## 受け入れ条件

| 項目 | 確認内容 |
|---|---|
| 申請 | 自分以外の候補へ申請でき、送信者と受信者の一覧に反映される |
| 承認・拒否 | 受信者だけが処理でき、承認すると双方のフレンド一覧に表示される |
| 取消・解除 | 送信者が申請を取り消せ、登録後はどちらからでも関係を解除できる |
| 永続化 | 接続を終えて再度読み込んでも、登録済み関係と未処理申請を復元できる |
| 競合・再送 | 重複・相互同時申請で二重登録せず、古い申請の承認や同じ操作の再送を安全に処理する |
| 認証 | 操作者は Gateway の認証済み接続から取得し、古い接続所有者や第三者の操作を拒否する |
| 表示 | 一覧・操作ボタンに統合メニューから到達でき、オンライン状態を表示する |

## 更新と保存

- 通常の Remote 構成を対象とし、ProgressServer が関係の正本を持つ。
- フレンドページの表示中は5秒ごとに一覧を再取得する。別 Gateway の相手による変更やオンライン状態もこの更新で反映する。
- 申請は版番号で識別する。取消後の再申請に、古い承認・拒否・取消を適用しない。
- 送信操作は操作IDで重複処理を防ぐ。クライアント上の表示だけで承認可否を決めない。
- 登録済みフレンドは100人、受信・送信申請はそれぞれ100件を上限とする。
- スキーマV6を明示的に適用する。稼働中のDBをアプリ起動時に自動移行しない。

既存のV5環境では、Progressの接続先を設定した管理用環境で、サービスの更新手順に合わせて次の移行・確認を実行する。ここで追加したコードがV5のままのDBを利用すると、起動時のスキーマ検証で停止する。

```powershell
dotnet run --project backend/gateway/ProgressSchemaMigration -- apply --to-version 6
dotnet run --project backend/gateway/ProgressSchemaMigration -- status --expect-version 6
```

今回の作業では検証用の隔離DBに移行を適用している。既存の稼働DBへの移行・サービスの再配置は含めていない。

## 検証記録

実行結果は `artifacts/friends/` に保存する（リポジトリでは追跡せず、2026-09-22 時点の結果はコミット `f45f566b` より前の履歴に残る）。グラフィック付きUnityテストの `friend-page.png` は、合成スナップショットを実際のuGUIで描画した表示確認用画像であり、実プレイヤーの接続実績ではない。

| 検証 | 結果 | 証跡 |
|---|---|---|
| ProgressServer全回帰（実PostgreSQL含む） | 414 / 414 成功 | `progress-regression.trx` |
| Gateway関連回帰・パケット定義一致・実UDP | 58 / 58 成功 | `gateway.trx` |
| フレンド状態・表示・既存ギルド／パーティUI | 11 / 11 成功 | `unity-friends.xml` |
| Unity実UDPループバック操作・再送・更新停止 | 6 / 6 成功 | `unity-friend-actions.xml` |

Progress全回帰には、操作権限、重複・同時申請、版番号、件数制限、HTTP認証、サーバー再起動後の復元、V5→V6移行を含む。Unity操作試験は、認証済み接続を模したローカル通信でクライアントのボタンから要求パケットまでを検証する。

Gatewayの2ユーザー試験は本番GatewayのUDP受信・認証・非同期処理・応答送信を通し、オンライン状態、候補の除外、未知バージョンの拒否、保存後に応答を失った操作の同一ID再送を確認した。この試験のFriend HTTP応答は、通信障害を再現するためのモックである。実DBと実HTTPは別のProgress試験で検証している。

`*-initial.*` は修正前の診断記録。HTTP再起動試験の最終成功は、上表の `progress-regression.trx` 内の `FriendRuntimeHttpTests.AuthenticatedHttpOperationsPersistAcrossRestartAndConsumerReplacement` に含まれる。

実ゲーム画面で2人のプレイヤーを同時操作し、Unity・Gateway・Progress・PostgreSQLを一体で通す受け入れ試験は未実施。

Sol highによる独立レビューは承認済み。認証・同時実行・再送・通信境界・Unity表示状態と最終証跡を確認し、修正必須事項は残っていない。`git diff --check` も成功した。

## 運用規約

プロジェクト正本は `AGENTS_20260909-1633.md`。共通規約は Drive の [AGENTS_20260805-2049.md](https://drive.google.com/file/d/1Cyz6CawZbsxJXr8NTKHwvh0WAruQZtpQ/view) と [naming-conventions_20260711-1955.md](https://drive.google.com/file/d/1pnIDd4oEpDXScRK7evXmESPj_rgBtyH6/view) を直接確認した。ローカルキャッシュは利用していない。設計工程は利用可能な Sol high、DB・Gateway・Unity実装は Terra high に分担し、親担当がHTTP結合テスト・Unity操作テスト・表示テストと統合検証を追加した。
