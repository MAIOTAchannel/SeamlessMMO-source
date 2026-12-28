# StarterTown 第4段階: 実ゲーム受入

第3段階の4区画接続を基点に、実クライアント2台でゲーム機能とCanonical Progressの保存を確認する。2026-10-01、通常ルート・住宅・再ログイン・DBと報酬の受入は独立レビューでapproveされた。既存の実Unity負例12件は実行元の来歴と変更影響を確認して再利用する。本番公開・負荷・長時間・広範な障害試験は後続段階である。

2026-09-30に延期したクライアント操作を、2026-10-01のユーザー指示で再開した。最新 `town4-resume14` はClient1本・Server4本すべてSucceeded/errors0、source3118・artifact1870の全hash一致を独立レビュー済み。run `25e6a4de54d44ba18c0bd8dbd07d0852` は双方56checkpoint、住宅6棟の各45点経路、freshAuth、最終Canonical DBと保存12domain、実敵死亡7件と報酬イベント7件の照合に合格した。敵XP124＋クエストXP50＝174を確認。最大authority差0.119400m、住宅最大0.118743mで既存1.5m判定を維持した。負例は異なるrunの来歴を保った12件の集計であり、最新buildの単一full negative runとは表現しない。証跡と独立レビューは `outputs/startertown-zone-stage4-20260930/client-resume-20261001/normal-final-independent-review.md`。追加の隔離Gather Busy実UDP/HTTP試験1件も成功し、同一要求の再送・正規Zone許可・状態更新・報酬確定1回を確認した。Progress HTTPはfixtureであり、実Unityの自然競合を観測した証拠とは区別する。

ウサギ戦闘後は両者のcheckpoint ackを保持し、10秒以上・各11件以上の異なる新鮮な診断でHP等値・固定Zone/Entity・位置・追加被弾/死亡ログを照合する。通常Healや敵AIは変更しない。診断とログの受入範囲は監視時間内の継続被弾確認であり、瞬間的な全packetの完全記録とは主張しない。変更と独立レビューは `outputs/startertown-zone-stage4-20260930/client-resume-20261001/` に保存する。

採取応答喪失後の保存済み要求再送を、現所有者・現admission・epoch・canonical cursor確認後の既存DB照合経路へ接続し、同epoch内のcursor後退を防止した。新規採取のZone許可と、全入力hash不一致・旧所有者・未記録の古いsequenceの拒否は維持する。独立レビューapprove後に統合し、実Gateway/HTTP/PostgreSQL/RedisのRoot試験2/2が成功した。Zoneはprotocol emulatorのため、実Unityの再接続・物理距離についても、実行元の来歴を保持した12負例とbuild14通常実走で受入を確認した。

## 固定した範囲

| 対象 | 合格条件 |
|---|---|
| 2クライアント | 別アカウントで同時接続し、相互表示・移動・区画移動後の再出現を確認。4Zoneの人数が両セッションの所有区画に一致 |
| 住宅6軒 | 通常入力で入口・室内・階段・退出を通過し、床衝突とサーバー座標を確認。個人住宅機能は対象外 |
| サービス5点 | Quest2点・Guild・Shop・Craftingの地点IDと所有区画を固定。Zoneの生存・距離・現在所有権検証後に既存メニューを開き、通常APIの操作と保存差分を確認 |
| 採取15群 | 地点別ID、素材、実位置、所有区画を共有カタログに固定。全地点の採取と遠隔・別区画・汎用ID要求の拒否を確認 |
| 敵3種 | East slime3・South rabbit3・West boar2、Core0を確認。境界帰還・追跡解除・戦闘・同一撃破の報酬一回を確認 |
| 保存 | inventory・equipment・gold・XP・quest・採取cooldownをDBとクライアント状態で照合し、freshAuth後も進行が一致 |
| 不正要求 | Gatewayで送信セッションと現在ZoneのEntityIdを照合。同Zoneの他者IDによるMove・Attack・Dodgeを拒否 |
| 重複・障害 | 同一command/event再送、同sequence異payload、commit後応答喪失、採取中切断、転送失敗後再試行で報酬重複なし |

採取cooldownは既存のアカウント・地点ごとの2秒を維持する。共通枯渇や新しいDB移行は追加しない。通常の位置保存は既存契約に存在せず、freshAuthは安全な初期スポーンへ戻る。進行復元と位置復元を混同しない。

通常切断は既存契約どおり旧所有権を保持する。切断直後の全Zone人数0は求めず、freshAuthによる旧セッション退役と新セッション発行、重複報酬なしを確認する。グローバルメニューの既存権限を維持し、地点からの利用入口をサーバーで検証する。

## 実装と証拠

専用worktreeを再利用し、BackendとUnityの担当を分離する。Gateway送信者検証・統合・実走・証拠整理は親担当が実施する。別のレビュー担当が設計、差分、検証結果を確認する。

`outputs/startertown-zone-stage4-20260930/baseline/` と `baseline-hashes.json` に既存変更の退避を保存済み。元のクライアントシーンはEditorのインストーラーで更新し、worktreeの古いシーンを直接上書きしない。

最終結果には実行したテスト、実クライアントのcheckpoint・描画画像、所有区画の人数、DB差分、source/artifact hash、独立レビューを保存する。実行できなかった項目は未検証として記録する。一般公開配備と負荷・長時間・広範な障害試験は後続工程。


