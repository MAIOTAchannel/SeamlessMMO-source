# W0 配備照合とfixture条件の固定

2026年10月11日。対象はSEP-05/06/08の後続準備。承認済み24計画と前工程W0文書を保持し、新規フォルダに記録する。

| 成果物 | 内容 |
|---|---|
| [採用台帳](adoption-ledger.md) | 識別済みlocal配備のF01〜F11とnormal15操作候補。process/設定/schema存在、利用未確認、source対応不明を分離 |
| [fixture・評価仕様](fixture-and-evaluation.md) | M01管理保存/relay、M02 canonical Buy/Sellとfriend read、M04 Redis ownerとpubsubの専用診断構成、oracle、有限上限、統計/無効条件 |
| [機械可読manifest](../../outputs/service-separation-w0-preflight-20261011/fixture-manifest.json) | ローカル診断用の凍結条件。実行前に消費入力/環境を埋めて照合する |
| [独立レビュー](review.md) | 設計条件の受理範囲、指摘対応、残る実行gate |
| [検査結果](../../outputs/service-separation-w0-preflight-20261011/verification.json) | 元文書/既存変更のhash、参照、JSONの構造・条件整合を検査 |

## 配備照合で観測したこと

ローカルのAuth、Gateway、Progress、ZoneManager、West/East/South ZoneServerの7 roleをPID/listenerと照合した。Gateway/Progress/3Zoneの5 metrics endpointで応答を観測。識別したPostgreSQL/Redisコンテナの稼働と、read-only metadata queryで43表の存在を確認した。起動スクリプトのremote/Canonical/Redis registry設定は、許可した非秘密値だけを保存した。

これはゲーム利用成功ではない。配布DLL/EXEのon-disk hashは採取したが、現在のdirty source・build入力・実ロード内容の同一性は未証明。Housingは指定launcherに設定がなく、継承env/専用DBが未知なので未採用とは断定しない。分析collector、Gateway Redis各用途、管理機能のeffective採用、他PC/k3s/cloudは未確認。台帳の全体受理は保留し、専用診断fixtureの設計受理と分ける。

## 固定する評価の範囲

5%改善、5%遅延回帰上限、受付率1pp回帰上限は、専用ローカル診断の工学的評価目標であり、実測値・正式SLO・本番容量ではない。noise/arrival不足/欠測/外部host負荷でfixture無効になる条件も先に固定し、測定後に閾値を緩めない。詳細な統計量・信頼水準・scenario別probe/guardはmanifestを正とする。

setup・校正・改善評価のgateを別々に扱う。設計受理が得られても、未作成runner/ownership guard/計測追加/normal Gateway adapter、限定05/06契約の受理、入力build閉包を満たすまで実行不可。改善評価はさらに校正の成立・同じtraceの事前固定が必要。既存の稼働環境へ故障注入/負荷を向けない。

校正を完走すると、最大66 runs/fixture、run timeout210秒に加えて準備余裕を含め270分/fixtureが上限。改善評価は20 runs/fixtureで90分上限。これは今後の実行予算であり、今回実行した時間ではない。既存サービス/Editorを無断停止して静穏窓を作らず、帰属できないhost負荷では無効にして別環境を選ぶ。

## 証跡と実施範囲

証跡は[outputs](../../outputs/service-separation-w0-preflight-20261011/initial-state.json)内のlocal-processes/listeners/launcher-settings-sanitized/runtime-observation/host-preflight/docker-context。起動コマンド全文・環境全文・秘密値・DB行・Redis key名/値・生metricラベル値は保存していない。`/api/zones`はSweepが状態を変えるので実行しなかった。

実施したのはローカルprocess/listener照合、Docker inspectの非秘密投影、metrics GET、PostgreSQL read-only schema metadata、Redis INFO keyspace summary、host資源snapshot、文書/manifest作成と検査。新しいサービス起動/停止、ゲームコード/設定変更、build/test、負荷、障害注入、基準線、改善性能、実Client、公開/配備、コミットは未実施。

## 次の最小工程

FX-I01のmanifest validator/所有guard/固定入力・resource samplerと、FX-I02のnormal構成adapterを専用差分として実装する。M02のcanonical Buy/Sell・friend readを最初の校正対象にする。採用台帳のunknownを非採用扱いして閉鎖せず、対象経路のeffective設定・消費build・receipt oracleを実証時に照合する。M01のLegacy診断・M04の直Redis診断の結果をnormalゲーム経路やlive採用機能の合格へ転用しない。
