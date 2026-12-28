# Stage 5 DB・HTTP 基盤の実装分割

2026-09-11、今回に限りユーザーが承認した Sol 代行プランナーの決定。Gateway / Zone の接続完了を示す文書ではない。

## 実装ゲート

1. 5A: SchemaVersion 2 の明示 migration、descriptor、inspector、CLI、実 PostgreSQL 試験。
2. 5B: Progress の session / consumer / Prepared cancel と HTTP 契約、実 DB 試験。
3. 5C: Gateway の有限 HTTP client 契約。handler / cache 接続は後続。

各段階を Terra 実装・Sol 独立レビューで承認してから次へ進む。

## SchemaVersion 2

v1 の定義と pin `c0f69ebeb9a6d008024299e96189401d68333b81c9c12e4736f9d694755f404b` を保持する。version / fingerprint / object manifest / FullSql / UpgradeFromPreviousSql を descriptor として明示的に検査へ渡す。fresh v2 と v1 upgrade は同じ ALTER 順序を使い、列番号を含む実 catalog 定義を一致させる。実行 SQL の改行正規化は維持し、fingerprint 側を正規化しない。

- `session_registration.auth_session_id uuid NULL` を追加する。旧行は NULL のまま。非 NULL 時は `session_id='auth-v3:'||auth_session_id::text`、`unique(user_id,auth_session_id)`、`unique(user_id,session_epoch)`、正の epoch を要求する。current Auth は root の current epoch と registration の join で特定する。
- `player_progress_consumer` は既存計画の列を使用する。UUID は非 zero、数値 fence は正、Gateway instance は 1..128 文字かつ UTF-8 512 bytes 以下。`(user_id,auth_session_id,session_epoch)` を registration 側の同じ 3 列 unique に FK 参照する。consumer row を cleanup/reset しない。
- placement に nullable `close_reason` を追加する。旧 Closed は `Sealed`、Prepared/Active は NULL。Closed のときに限り final sequence と reason が非 NULL、reason は `Sealed|PreparedCanceled`。

CLI の既存 `apply` は empty への v1 作成と v1 strict no-op を維持する。明示 `apply --to-version 2` のみ、exact v1 かつ下記 preflight を満たす DB を upgrade し、exact v2 は strict no-op にする。empty への fresh v2 は提供しない。引数なしの `status` も v1 互換の判定を維持し、`status --expect-version 1|2` で明示した version/pin を機械判定する。downgrade / repair / adopt はなく、旧 v1 binary は v2 を拒否する。これにより Stage 4C は v1 のまま完了できる。

既存 v1 upgrade は cutover exclusive session lock 下で PG16、exact v1、Ready / Completed / batch hash 一致を要求する。Prepared / Active があれば拒否し、自動 close / cancel しない。単一 TX で ALTER / Closed backfill / v2 定義検査 / schema state 更新 / checked generation +1 を行う。asset、epoch、cutover、batch は変えない。失敗は全 rollback、commit 結果不明の再実行は exact v2 no-op へ収束する。

## Session / consumer

Canonical の NormalSessionRequest は protocol 2、旧 SessionId は空、AuthSessionId / ConsumerClaimId は非 zero の canonical UUID D 文字列。GatewayInstanceId と正の RoutingOwnerFencingToken を必須とする。proof は protocol 1 と旧 SessionId を維持し、v2 field は空/0。response に ConsumerEpoch を追加する。Canonical の Trade session 登録は非記録・無変更の `NormalSessionRequired` に固定し、Normal 登録が返した epoch で Trade 操作を行う。proof v1 だけ従来の Trade 登録を維持する。

runtime shared cutover lock、user lock、generation / Ready、root / registration の順に確認する。同じ current Auth は open placement があっても epoch を維持して resume。過去 epoch の Auth は SessionExpired。未知 Auth は Prepared / Active があれば PlacementDrainRequired として全状態を維持し、なければ checked epoch +1 と registration を作る。

同 TX で consumer を claim し snapshot を返す。初回 consumer epoch は 1、大きい routing token だけが checked consumer epoch +1。同 token は Auth / session / gateway / claim の全一致のみ同 epoch の再送。小さい token または同 token の別 tuple は ConsumerSuperseded。consumer 拒否時は新 registration / gameplay epoch も rollback する。

Read / Ack は current registration と consumer の user / session epoch / auth / consumer epoch / claim / gateway / routing token 全一致を要求する。Ack の revision fence と更新も同 TX。新 claim の snapshot は、直前に旧 Gateway が ACK 済みの revision も含む。Redis は権限判定に使わず、低い token を DB で拒否する。remote mode の in-memory ownership store を拒否し、counter 巻戻りは明示復旧まで入場を止める。

## Prepared cancel

protocol 2 と full consumer tuple、PlacementId / ZoneId を要求する。同 user / session / placement / zone の Prepared かつ event result 0 のみを Closed / sequence 0 / PreparedCanceled にする。同じ Closed reason / sequence 0 の再送だけ Ok。Active / Sealed / foreign / mismatch は拒否し、event / result / outbox / player revision を変更しない。

## 必須検証

- fresh v2 と v1 upgrade の同一定義、strict no-op、partial/mismatch 拒否、open placement 拒否、Closed backfill、generation +1/overflow、failure rollback、commit 不明からの再実行。
- 同 Auth resume、新 Auth の drain、legacy NULL Auth を resume しないこと、registration と claim の atomicity、token 新旧 / 同値再送 / 遅着 claim / overflow、Read/Ack の全 tuple、claim 前 ACK を含む snapshot。
- Prepared cancel の許可・拒否・同一再送と副作用ゼロ。
- HTTP client の version / UUID / size / tuple 検査、finite timeout / queue、raw token 非送信、暗黙再試行なし。
