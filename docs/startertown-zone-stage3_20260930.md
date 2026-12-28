# StarterTown 第3段階 — 接続受入記録（2026-09-30）

4つの Dedicated Server と Remote Gateway / ZoneManager / Canonical Progress を接続し、実 Unity クライアントで受入確認した。第3段階の範囲は接続・所有者切替であり、一般公開の本番配備は行っていない。

- StarterTown / West / East / South は固定 ID 21 / 22 / 23 / 24、町の scene basename は StarterTownCore。全ゾーンで同じクライアント StarterTown を表示する。
- 全5辺の往復（10方向）、三叉点4経路、同一セッションでの再訪を49点・29チェックポイントで確認した。各地点は現在の1台のみ1人、他3台0人。
- 同じビルドの別受入試験で、Town→East→Town 後の同一アカウント再ログインを確認した。新セッション発行と旧セッション退役を確認。
- 通常の切断は既存 Remote protocol に従い所有権を保持し、次の認証で置換する。明示ログアウトで全台0にする挙動は未検証。
- Unity 16/16、関連 .NET 23/23、Node 50成功・1skip。クライアント1本とサーバー4本のビルド成功。908個のソース/メタと1870個の出力ファイルのハッシュを検証した。

証跡は [受入JSON](../outputs/startertown-zone-stage3-20260929/stage3-acceptance.json) と [詳細記録](../outputs/startertown-zone-stage3-20260929/README.md)。全境界試験と再ログイン試験は別 run で、同じソース・ビルドを使用している。以前の失敗結果も保存し、full runner の走行後ログ読み取り失敗を走行成功と区別している。

復元は Unity Editor で `StarterTownZoneStage3Installer.RestoreStage3()` を実行する。初回の変更前バックアップを `outputs/startertown-zone-stage3-installation-backup` に保持している。Stage3 有効中は Stage2 生成の再実行を拒否する。

第4段階には2実クライアントでの住宅・サービス・採取・敵・保存、任意経路の反復安定性、切断/転送失敗時のゲーム状態を残す。長距離直線で別試行に停止が発生しており、一般的な街中移動の安定性は未確認。本番配備・負荷・障害試験も未実施。