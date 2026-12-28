# 集中型の構成と内部契約

## 正本と責任

| 構成 | 担当と正本 | 許可しない境界 |
|---|---|---|
| ゲームサービス | 既存Zoneの戦闘・移動、Progress等の進行・資産。要求を同期検証して確定 | AI応答を待ってゲームtickを止めない。AIの説明を確定根拠にしない |
| .NET観測 | 地域・人口・戦闘・死亡・進行・通貨・所有品・取引・障害の集計投影 | 分析欠測を耐久証拠へ置換しない |
| 小型分析worker | 地域snapshotから仮説・不足・異常候補を返す | ゲーム操作、処分、中央方針の上書きをしない |
| 統括役 | 全地域の優先順位、調査要求、変更候補。判断履歴を耐久保存 | DB・シェル直接操作、秘密の取得、自己認可をしない |
| Muse | workflow・受付・preflight・資源枠・制作・独立検証・release・復旧 | 能力登録を許可と扱わず、既存pause／hold／uncertainを解除しない |
| 独立監査 | 入力・候補・試験・適用結果の検査、対象変更の拒否・停止要求 | 自作変更の自己承認をしない。モデル停止中も停止を保持 |
| SEP-21正本 | 有効版、許可Client版、scope別停止fenceとconsumer台帳 | Museや統括に別の有効化正本を作らない |
| 運営者 | 根本規則、予算・権限・公開条件、判断不能案件 | 会話や音声だけから本人認証済みと扱わない |

世界状態・出来事・判断・変更・案件の履歴は、安定IDで相互参照できる永続記録にする。統括の会話履歴は再構築可能な表示であり、状態の正本ではない。新規の物理DB／サービス分離は資源計測後に選ぶ。初期は既存.NET workerとMuseモジュールに論理境界を置き、ゲームDBと観測投影の書込権限を分ける。

## 観測と定期判断

1分の半開区間で地域集計する。発生時刻と受信時刻、source／boot／sequence、集計revision、watermark、期待producer集合、欠測理由を保持する。遅着の訂正は新revisionにし、過去の判断入力を上書きしない。

5分ごとの同一対象判断は、待機中の最新状態へ集約する。実行中の入力版は固定し、完了時に現版と鮮度を再検査する。重大事象は別の優先通知へ送り、重複はincident IDで集約する。分析queue・優先queue・履歴保持・最大payload・worker数・期限は段階0で有限値を固定し、満杯はBusy／deferredと欠測を記録する。ゼロ件を正常、期限切れを最新と表示しない。

分析の欠測許容と、処分・資産回復に必要な証拠耐久性は別契約にする。資産TXのoutbox、Zone公開前の耐久境界、連番の連続性、retention、import／quarantineの状態を照合する。検索の空結果やexport hashだけで完全性を認めない。必要producer、期間、確定位置の証明が欠けた対象には新しい変更・処分を確定しない。

## 6つの版付き契約

以下は実装する論理schema v1の必須項目。API名・物理テーブルは段階0の既存契約照合後に確定する。共通項目はschemaVersion、recordId、createdAt UTC、correlationId、causationId、producerIdentity、payloadHash、policyVersion、sourceRefs。入力型、最大長、enum、時刻・整数・範囲を両言語で検証し、未知schemaや必須値欠落を拒否する。

| 契約 | 固有必須項目 | 検証・保存責務 |
|---|---|---|
| ObservationSnapshot | region、windowStart／End、revision、metricsと単位、missing、observedAt、expiresAt、producerCoverage、watermark、evidenceRefs | .NETが確定し不変保存。AIは集計値を改変せず、訂正元IDへ参照 |
| DecisionRecord | snapshot ID／hash／版、model実版・経路・指示版、根拠、仮説、代替説明、不足情報、対応候補、hold理由 | Museが構造と参照を検証し耐久保存。根拠なし断定と操作命令への混入を拒否 |
| ChangeRequest | operationId、businessInputHash、target scope、expectedVersion、目的、allowlist能力、bounds、resourceBudget、deadline、stop／recovery条件、decisionRef | Museが受付、対象正本が実行直前に認証・期待版・scope・fenceを再検証 |
| ReleaseCandidate | code／asset／config hash、manifest、schema／catalog／client／server互換、trial証拠、review証拠、rollback／migration／compensation識別 | 制作者と別の検証者が同じ版を検査。manifest変更で旧承認を無効化 |
| ApplicationRecord | operationId、実行主体、対象before／after版、intent／receipt、確定結果、効果、復旧状態、残存不整合 | 実行サービスのreceiptを参照しMuseが追跡。受付成功と業務commitを分離 |
| AbuseCase | caseId、対象仮名ID、evidence索引とhash、rule版、例外・代替説明、期限、措置／解除／返還ID、異議と引継ぎ | SEP-19の案件正本へ統合。閲覧・保持・匿名化を権限別にする |

evidenceRefsには保存位置・権限区分・hash・対象期間・source／boot／sequence範囲・取得時刻・完全性状態を付ける。モデルへ渡す参照は不透明IDとし、ネットワークURLやファイルパスの任意取得を許さない。金額・資産数量は浮動小数の自由文で確定せず、既存正本の単位と整数精度を継承する。

## 冪等性と競合と結果不明

操作IDは対象・操作種別・正規化した業務入力hashと耐久的に結合する。同一ID・同一入力は保存結果を返し、同一ID・異なる入力はConflict。分類認可メタデータと業務入力hashを分離し、分類版更新だけで新しい付与として扱わない。

判定順は、認証とID／業務入力の一致 → 保存済みreceiptの参照 → 未確定要求の最新認可・scope分類・期待版・fence検査 → 業務変更とreceiptの同一TX確定、を基本とする。receipt返却も呼出主体の閲覧権限を検証する。Zone等で同一DB TXにできない部分は、既存耐久journal／outboxと世代付き確定境界の引渡しを受け、再起動照合を実証するまで操作を有効化しない。

同じ対象・資産・設定に影響する変更は、並べ替え不能なscope lockと期待版CASで直列化する。複数scopeは決めた順序で取得し、lease喪失した旧workerを正本の単調fenceで拒否する。Muse内のロックだけをゲーム資産TXの排他とみなさない。効果確認まで同じscopeの競合調整を止める。

operation IDの冪等性とは別に、同じ業務事実への重複を防ぐ。案件正本は同じ証拠事実をcanonical incident IDへ統合し、措置一意キーをincident／対象／措置種別／規則上の措置範囲から定める。再評価・別通報・別担当・別case ID・別operation IDでも同じ措置の重複確定を拒否する。解除後の再処分や措置変更は、旧措置との関係と新しい根拠を持つ明示遷移として検証し、単に新IDを発行して再処分しない。

確定損失には正本のcompensation entitlement IDを割り当て、元損失ID・対象・資産種別・確定上限・累積返還量・残額を保持する。資産正本の同一TXで権利残額の消費、資産返還、receiptを確定する。複数案件が同じ損失を参照しても権利IDを共通にし、別IDでの並行返還と再申請で上限を超えない。canonical対応や損失の重複関係を確定できない場合は新しい処分・返還を保留する。

intentを保存してから実行し、timeout／応答喪失はunknownとする。正本receiptと実状態を読み照合し、未実行が確証できない破壊的操作は再送しない。再照合不能ならscopeを閉鎖して人へ引き継ぐ。補償は元operationIdに結合した別IDで行い、移転済み資産を単純なDB巻戻しで消さない。

## 状態機械と認可

観測 → 調査 → 判断 → 候補作成 → 独立検証 → 段階適用 → 効果確認 → 採用／復旧。各遷移を期待状態・版のCASと監査で記録する。hold、rejected、unknown、recovery_failedは理由付き状態とし、未確認のまま次へ進めない。

独立検証の合格は対象manifestと入力版に結合する。段階適用は隔離fixture → テストアカウント／一地域 → 限定対象の順で、各段階に期限・予算・停止閾値を持たせる。対象を増やす時は新しい効果確認を要求する。恒久監査停止権を統括の設定変更で除去できない構成にする。

Museには、集計照会、証拠参照、候補制作、隔離試験、catalog適用要求、期限付き制限、確証規則の処分、解除・返還、release／復旧要求を別能力として追加する案を置く。能力ごとにサービスID、対象、上限、期限、review、preflight、receipt、停止条件を固定する。stage 1は読み取りだけ、stage 2以降も受理済み能力だけを開く。根本規則採用・予算変更・権限拡張・公開条件変更は自動能力へ含めない。

## 信頼しない入力と外部モデル

プレイヤー名・会話・通報・外部資料・素材metadataをデータ欄に限定し、system指示、tool名、パス、権限、実行引数へ展開しない。tool呼出は固定schemaとallowlistで検証する。報告書に埋め込まれた命令も権限を増やさない。

外部モデルへは必要な集計と仮名化した対象だけを送る。秘密情報・端末生データ・生会話を既定で除外し、再識別対応表はローカルの限定資格へ隔離する。仮名化を匿名化と同一視しない。必要な詳細調査は許可済みローカル証拠参照で行い、送信先変更・保持条件変更を自動fallbackで回避しない。

案件・投影・履歴・返還はSEP-11の削除handler契約を継承する。subject kind／ID、tombstone IDと単調版、受理位置、保存先復元位置、保持／削除／匿名化、未完了権利の処置、完了報告を宣言する。各保存先を単独復元しても、最新tombstoneと完了報告の照合・再適用まで利用者向け読取・更新・参加・付与を遮断する。削除ログの最新性不明も閉鎖する。遅着event・再送・rebuild・補償で個人データや参加／付与資格を再生成せず、監査保持は宣言した例外に限定する。
