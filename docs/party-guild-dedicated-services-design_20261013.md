# パーティとギルドの専用サービス設計案

作成日: 2026年10月13日。対象: SeamlessMMO。状態: 実装前の設計案。

PartyServerとGuildServerを独立した.NETサービスとして導入する。Gatewayは接続と要求中継を担当し、編成・所属の判定と更新は専用サービスへ移す。各サービスは独立したコンテナ、内部API、DB接続枠、実行予算、更新手順を持つ。初期は同じ物理ホストへ配置できるが、専用Podとして個別に再起動・更新できる構成にする。

専用サービス化の方針は今回の依頼に基づく。保存方式、配備先、受入値は以下の推奨案であり、実装・負荷試験・本番移行の完了を表さない。

## 1 現在の構成と変更対象

| 項目 | 現在の実装 | 移行後の担当 |
|---|---|---|
| パーティ編成と招待 | GatewayのPartyServiceとRedisPartyStore | PartyServer |
| ギルド所属と確定結果 | ProgressServerのGuildProgressServiceとPostgreSQL | GuildServer |
| ギルド招待 | GatewayのRedis招待ストアとremote確定処理 | GuildServerで招待から承諾まで管理 |
| ソーシャル通知とチャット | GatewayとRedisの共有通知 | 専用サービスで認可し、Gatewayへ配信 |
| 接続先とオンライン状態 | Gatewayのセッション所有権と共有presence | 既存Gatewayの所有権を維持 |
| HPとMP | Zoneの権威状態とGatewayの表示処理 | Zoneが正本、Gatewayが表示へ合成 |
| 所持品と資産確定 | 既存Progressと経済処理 | 既存担当を維持 |

根拠は[GatewayComposition](../backend/gateway/GatewayServer/GatewayComposition.cs)、[PartyService](../backend/gateway/GatewayServer/PartyService.cs)、[RedisPartyStore](../backend/gateway/GatewayServer/RedisRealtime.cs)、[RemoteGuildRuntime](../backend/gateway/GatewayServer/RemoteGuildRuntime.cs)、[GuildProgressService](../backend/gateway/ProgressServer/GuildProgressService.cs)。

[Party仕様](party-system-spec.md)と[Guild仕様](guild-system-spec.md)の古い配置・永続化の記述は、現在のRedis共有・remote Guild実装より前のものがある。人数、切断、リーダー継承等のゲーム規則と、現在の実行経路を分けて確認し、移行時に対応文書を更新する。[SEP-09](service-separation-plans_20261011/09-social-ownership.md)の所有者・revision・presence契約を具体化する位置付けとする。

## 2 サービス配置

```text
Client ── Gateway ── ZoneServer          移動と戦闘
              ├── PartyServer           編成とパーティチャット
              ├── GuildServer           所属とギルドチャット
              └── ProgressServer        進行保存と資産

PartyServer ── PostgreSQL party用schema
GuildServer ── 既存PostgreSQL guild関連表
各サービス ── Redisによる通知と表示cache ── Gateway
Gateway ── 既存のセッション所有権とpresence
```

クライアントはGatewayへ接続する。内部HTTPSのAPIをGatewayから呼び、応答を既存のクライアント表示へ変換する。Gatewayの受信ループでDBやHTTPを同期実行しない。読取、変更、チャット、通知再送にはそれぞれ有限の同時実行枠を設ける。

両サービスは初期各1 Pod。複数Pod化に備えて正本をプロセスメモリに置かず、DBの一意制約・トランザクション・担当世代で整合性を守る。1 Podでも停止時間は発生するため、初期構成に無停止や自動冗長化の保証は付けない。

H1のi3を初期配置候補とする。DBと同じLANに置き、i7のゲームtickからプロセスを分ける。ただしi3はcontrol plane、Auth、Progress、DBも担う計画のため、混合負荷で余力を測定する。CPU・メモリ・接続数の上限を付け、足りなければサービスPodの移設を判断する。H1移行完了を専用サービス開発の前提にせず、現在の検証環境でも実証できる構成にする。

## 3 PartyServerの保存と規則

Partyの編成、招待、操作結果、通知outboxはPostgreSQLの専用schemaへ保存する案を推奨する。一時的なグループでも、サービス更新やRedis喪失だけで編成を消す理由はない。Redisは通知とcacheに使い、所属の正本にしない。既存RedisからSQLへの変更は別の移行工程として検証する。

主なデータはparty、party_member、party_invite、party_command_result、party_outbox、party_authority。userIdの所属は一意制約で1件に制限する。招待は対象userごとの現在の招待IDとrevision、招待元、期限、編成revisionを持つ。

招待作成時の暗黙編成、招待承諾時の消費と加入、人数制限、脱退時のリーダー変更と解散判定を、それぞれコマンド全体の同じTXで確定する。既存Lua単位操作を単純にAPIへ置き換えるだけでは、招待を消費した後の加入失敗などを防げない。

既存規則を維持する。定員4人、1人1パーティ、招待60秒、重複招待は最後を有効にする。未所属者の招待では1人の仮編成を作ることがあり、その招待の失効・辞退時に取り残された編成を回収する。加入後の脱退・追放で1人以下になれば解散する。切断だけでは所属を削除せず、リーダーはオンラインの最古参へ委譲する。全員オフラインの場合は現在の編成を保持し、新たな自動解散期限は導入しない。

リーダーの脱退時にオフラインのメンバーしか残っていない場合は、現行実装と同じく残った最古参へ委譲する。切断時にオンラインの後継がいない場合は既存リーダーを保持する。この例外を含め、旧仕様書の「切断中のメンバーはリーダーになれない」との差を移行時に明文化する。

切断通知はGatewayの現在のsession epochと所有権を検証して処理する。旧Gatewayから遅れて届いた切断で、新しい接続の招待を消したりリーダーを変えたりしない。presenceの欠測だけを即時切断として扱わず、既存leaseと復帰処理の契約に従う。lease失効が確定した場合のリーダー再評価はPartyServerのworkerが担当する。自動委譲の処理自体にも重複排除とrevision比較を適用する。

## 4 GuildServerの保存と経済権限

GuildServerへ、作成、招待、承諾、辞退、脱退、追放、名簿読取、チャットの権限判定を移す。定員50人、1人1ギルド、1人でも維持、マスターの切断では移譲しない規則を維持する。招待の期限と切断時破棄は現行経路と照合して直接試験する。

初期は既存PostgreSQLのguild_state、guild_member、guild_command_resultを利用し、GuildServer専用DBロールと接続poolを設ける。名簿と結果だけでなく、Redis上の招待claim、未完了command、session_registration、player_progress_consumer、データ世代の検証も移行対象として棚卸しする。現在のGuild確定処理はこれらのProgress管理情報へ依存しており、クラスの移動だけでは独立しない。

招待はGuildServerが管理するDB表へ移し、承諾の権限再検証、招待消費、所属更新、receipt、outboxを同じTXで確定する。招待時の権限が承諾時まで有効とはみなさない。招待元が脱退・除名・マスター権限喪失した場合は承諾を拒否する。この明示的な再検証は現在のAcceptInvite処理より厳格化する設計判断であり、招待元の権限喪失直前後を受入ケースにする。既存Redis claim中のcommandは完了結果を照合してから移行し、保留中の招待は期限とrevisionを保って取り込む。

通常のGuild APIをProgressServerからGatewayへ提供する経路は段階的に廃止する。互換用の中継が必要な間も、Progressが旧Guild writerとして更新を続ける構成にはしない。

資産の数量や取引結果はProgress側の正本に残す。[経済分割設計](economy-partitioning-design_20260910.md)に従い、倉庫の資産確定と所属・役職変更は同じDB直列化境界を通す。初期は同一DBで共通のuser/guild lock規約と、現在所属・権限revisionをTX内で照合する契約を使う。Guildだけが所属を更新し、経済側は許可された手続きで現在所属を読み、資産TXが終わるまで競合する所属変更を直列化する。ローカルcacheやAPIで事前取得した権限だけでは引出しを認めない。

共通lock順は対象userIdを正規化してordinal昇順にしたuser lock、その後guild/party等の集約lockをID順、最後に資産行を安定した順序で取得する案を基準に、既存Progressの全競合経路と照合して固定する。対象の所属や集約を先に読んだ場合も、lock取得後に読み直して版を確認する。追加対象が判明してlock順に戻る必要がある場合は、TXを破棄して有限回数で再試行する。全userや全guildをまとめたlockは設けない。

倉庫等の実装状態は個別に確認し、未実装機能は今回追加しない。実装済みの資産経路でこの共通境界を提供できない場合は、その経路との統合を移行ゲートにする。物理DB分割は後段とし、資産と権限の分散確定を設計・実証するまで行わない。

## 5 APIと認証

| サービス | 変更API | 読取API |
|---|---|---|
| PartyServer | invite、accept、decline、leave、kick | own-snapshot、invite-candidates、command-result |
| GuildServer | create、invite、accept、decline、leave、kick | own-snapshot、invite-candidates、command-result |
| 各サービス | 認可付きchat送信 | 通知cursorと再同期 |

APIは版付き内部契約とする。変更要求はOperationId、操作種別、業務入力、actorUserId、session epoch、auth session ID、Gateway instance、routing owner token、consumer epoch/claim、対象ID、必要なexpected revisionを持つ。サービスの担当世代も検証する。userIdや権限をクライアント申告だけで認めない。

writer authorityは受付時だけでなく、mutation・receipt・outboxを確定する同じTX内で検証し、更新終了まで共有するDBロックで保護する。epoch切替は同じauthority行の排他ロックを取り、旧epochのTXが終了してから進める。authority検証用のロックを最初に取り、その後のuser・集約・資産lock順は全writerで統一する。workerによる期限掃除・リーダー委譲にも適用し、旧Podの遅延処理を新epochで確定させない。

サービスごとの資格情報とAPI許可表を用意し、GatewayはParty/Guildの許可された入口だけを呼ぶ。ネットワーク許可と認証を組み合わせ、内部APIを公開Gatewayポートから直接露出させない。既存Progress共有secretを新サービス全体へ流用しない。

初期はGuildの既存session/consumer照合を、最小DB権限または共通検証手続きで新サービスにも提供する。現在の登録・失効処理と同じuser lock規約を使い、検証から所属確定まで同じTXで有効性を守る。HTTPの事前照会だけで代替しない。Partyも同じ所有権基盤へ接続する。将来この依存を外す場合は、認証された権限委任と失効の競合順を別途設計する。

同じ操作IDと業務入力は元receiptを返し、入力が異なれば拒否する。既存Guildのsession単位の結果キーを互換移行し、期限切れ・所有者失効後の新規変更と、認証された旧結果の読取を分ける。authority epoch更新を理由に保存済み操作を再実行しない。新sessionへの結果照会を認める場合もactorと元操作の所有を照合し、別sessionの未確定要求を新規変更として再送しない。

現在のClient要求には永続OperationIdを備えないものがあるため、保証を分ける。第一段階ではGatewayから専用サービスへの再送を同じIDで重複排除する。Client再送・再接続を跨ぐ重複排除は、互換性を管理したClient契約追加後に保証する。単純にGatewayで毎回新IDを付けて、Clientも重複排除済みとは説明しない。

## 6 確定と通知

変更TXで編成・所属、receipt、outboxを同時に保存する。サービスworkerがoutboxを少なくとも1回配送する。Redis通知は更新を知るための手掛かりであり、受信だけで所属を確定しない。Gatewayはevent IDで重複を排除し、対象のauthority epochとrevisionを比較する。

Gateway再接続、通知欠落、revision飛び、定期照合時に、サービスのsnapshotから復元する。解散・追放を伝える通知には変更前の対象者を含め、削除済み所属の履歴または削除を表す版付き記録を一定期間保持する。再同期でも「未所属」が確定できるよう、user側の所属変更版も持つ。削除後に古い所属通知で復活しない。

比較する版は三つに分ける。authority epochはその機能の担当切替・復元世代、user membership versionは加入・脱退・無所属・別グループ加入を跨いで増加するuser単位の所属版、aggregate revisionは同じpartyId/guildIdの編成・権限版。別guildのaggregate revision同士を比較しない。user所属版で所属先と無所属を選び、その所属先の集約版で名簿を更新する。user所属の行は無所属でも保持する。既存Clientパケットでこれらを表現できない部分はGateway内部で順序を制御し、Clientの新契約追加時に版付きの一括snapshotへ移す。

編成とHP/MPを別の配信予算にする。HP/MPはZoneの値をGatewayが表示へ合成し、専用サービスへ毎tick書き込まない。オンライン表示はpresenceの有効期限に従い、接続ルートの正本をParty/Guildへ重複実装しない。

パーティとギルドのチャットはそれぞれ専用サービスで現在所属を検証して受理する。初期の配送保証はリアルタイムの範囲とし、履歴・オフライン配送は追加しない。追放・脱退との確定順を定め、受理時の宛先だけでなく、Gatewayの配信時にも現在の受信資格を確認する。確認不能時は配信を保留または破棄し、古い名簿を権限の代用にしない。確認待ちの上限と破棄件数を計測する。配信資格の確認が追放より先に確定した通信は送信中として扱い、既に送信済みのpacketの撤回は保証しない。追放が先に確定した新規の配信許可は拒否する。

## 7 停止時と資源制限

| 障害 | 利用者の挙動 |
|---|---|
| PartyServer停止 | 新しい招待・加入・脱退等とParty chatを停止。既存表示は更新不能と区別。移動・戦闘・通常保存は継続 |
| GuildServer停止 | Guild変更とGuild chatを停止。通常プレイは継続。現在権限を確定できないGuild依存操作は拒否 |
| 通知Redis停止 | DB確定は保持。outboxの容量内で変更を受け、Gatewayは予算付きsnapshot照合。チャット配送は利用不可 |
| PostgreSQL停止 | DB依存の変更・権限確認・保存が利用不可。同じDBを使うProgressも影響を受ける |
| 過負荷 | 有限受付枠からBusyを返し、通常保存とGatewayの中継を圧迫しない |

共有DBと同じ物理ホストを使う初期案では、それらの故障・I/O競合を完全隔離できない。Party/Guild/Progressの接続枠、lock待ち、statement timeout、CPUとメモリ、再同期頻度、outbox容量と保持期間を別々に管理する。上限到達時の拒否を明示し、メモリへ無制限に積まない。

応答timeoutは未確定として扱い、同じ操作IDでreceiptを照会する。確定したか不明な状態を失敗扱いして新IDで繰り返さない。結果保持期限を過ぎた旧IDはexpiredとして拒否するための世代または期限guardを持つ。期限切れIDを新規操作へ戻さない。DB復元で巻き戻ったreceiptや権限を使わないよう、復元時は新epochで隔離し、保持中commandを照合するまで該当機能を再開しない。

## 8 移行順と切り戻し

1. 既存Party/Guildの操作、Redis key、DB表、通知、未完了結果、失効・資産権限の依存を棚卸しする。SEP-06/07/09と既存W0契約から今回使う最小成果物を受理する。
2. 共通契約、DB権限、旧writerの禁止、Gatewayの有限非同期bridge、snapshot同期を検証環境で実装する。
3. GuildServerを先行する。既存DBでGuild変更の新規受付を停止し、実行中TX・Redis invite claim・command結果を照合する。旧Progress/Gateway writerを停止・権限失効させ、新epochと招待移送の整合を確認してからGuildServerへ切り替える。
4. PartyServerを実装・実証する。Party変更受付を止めて旧writerの完了を待ち、Redis編成・user索引・リーダー・招待と期限を整合したsnapshotで採取する。SQLへ取り込み件数と一意所属を照合し、旧Redis更新を禁止して新epochで切り替える。
5. 両移行でClientをsnapshot同期する。旧イベントを拒否し、現在のsession/route ownershipを検証してオンライン表示を再構築する。
6. 実Client・二Gateway・障害試験の受入後に、不要になった旧実装を除去する。本番反映は公開境界と移行枠を確認して別工程で行う。

shadow動作は読取・差分比較に限定し、二つの正本へ同時更新しない。旧サービスへの切り戻しにも受付停止・drain・新状態とreceiptの移送・旧writer復権を必要とする。切り戻しでもauthority epochをさらに進め、旧writerの新epoch照合と旧通知排除を確認してから受付を再開する。旧binaryが新保存形式や操作結果を扱えない場合は切り戻せないため、移行前に互換復帰版を用意する。切替後の書込みを捨てて古いRedis snapshotへ戻す方法は採らない。

## 9 受入と実装単位

| 実装単位 | 完了条件 |
|---|---|
| 契約と基盤 | 正本・API権限・session失効・lock順・予算・旧新版互換をレビュー受理 |
| Guild最小実証 | 二Gatewayで作成・招待・承諾・追放・脱退、招待claimの移行、同時所属と旧session拒否を確認 |
| Party最小実証 | 二Gatewayで招待上書き・期限・加入競合・4人上限・仮編成回収・切断時委譲・再接続を確認 |
| 通知とchat | 欠落・重複・逆順・Redis停止・追放直前後・再接続で表示と受信資格が収束 |
| 移行と復旧 | TX直後のprocess停止、応答消失、旧writer再起動、DB復元、切り戻しで二重確定と権限復活なし |
| 実Client | 異なるGateway/ZoneのClientで編成、Guild名簿、HP/MP、移動、操作中のtimeout表示を直接確認 |
| 混合負荷 | Party/Guild burstと通常保存・戦闘中継の同じ負荷traceを比較し、事前固定した回帰上限と資源上限内 |

所属変更と資産操作の競合は、実装済み経路で実DBを用いて確認する。対象人数、p95/p99、受付率、回復時間、receipt/outbox保持と容量、presence猶予、再同期周期は実証前に固定する。正式SLOはSEP-08の手順で決定し、未確定値を本番容量保証にしない。

追加プロジェクト候補はbackend/PartyServer、backend/PartyServer.Tests、backend/GuildServer、backend/GuildServer.Testsと、共有のSocial契約。GatewayのParty/Guild bridge、ProgressのGuild旧入口、DB migration、KubernetesとComposeの配備設定、Client互換契約を担当範囲として分ける。詳細ファイルとDB手続き名は実装設計で確定する。

## 10 設計レビューと残る判断

2026年10月13日、GPT-6.1 Sol mediumの別担当による独立レビューで承認。PartyのTX境界、Guild招待とsession依存、所属版の比較、経済側とのlock順、writer authority、切断時規則、切り戻し世代の指摘を反映し、修正後の本文で必須修正なしを確認した。承認範囲は実装前の設計案。実装・配備・負荷試験・本番性能の合格は含まない。

初期保存はPartyをSQL正本、Guildを既存PostgreSQL正本とする推奨案。サービスは各1 Podから始める。PartyをRedis正本のまま移す代案は変更量が少ない一方、コマンド全体の原子化、receipt/outboxと喪失後の復旧を別途保証する必要があり、今回の第一案にはしない。

実装開始前に固定する判断は、セッション照合の最小DB権限、資産側との共通TX/lock契約、結果再照会のsession互換、現行招待claimのdrain方式、Client操作ID追加の版、配備先と資源上限、正式受入値。新規サービス用のDB資格情報は秘密管理へ置き、設計書やGitへ含めない。
