# 比較試験

リポジトリのルートで Python 3、PowerShell、Docker Desktop が利用できる状態で実行する。
run.py は `-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress` で構成する。

```powershell
python server-cpp/progress/tests/compare/run.py
python server-cpp/progress/tests/compare/run.py foundation pending
```

既定の foundation はヘルス、認証、本文上限、経路エラーを比較する。pending は差の検出確認用で、業務 API が 501 の間は終了コード 1 を期待する。異なる本文と主要ヘッダをケース名とともに表示する。DB は試験ごとに PostgreSQL 16 を2コンテナ起動し、C# のマイグレーションで V6 にする。fixture で移行完了を記録してから両サービスを起動する。サービス停止後にユーザーテーブルを列挙し、行順に依存しないよう JSONB 表現をソートして比較する。exclusions.json の値は列を除く理由。既定では移行時に DB の時計で設定するタイムスタンプのみ除く。

ケースは cases/<名前>.json に配列として追加する。実装ごとの応答からキャプチャした値は同じ側の後続要求に使う。並列ブロック内の要求は、それ以前のブロックで確定した変数を参照する。通常の本文は JSON 値、不正な JSON を送るケースは文字列で指定する。

```json
[
  {"name":"開始","method":"POST","path":"/api/progress/session","headers":{"X-Progress-Secret":"compare"},"body":{"UserId":"test","SessionId":"one"},"capture":{"epoch":"SessionEpoch"}},
  {"parallel":[
    {"name":"確認A","path":"/health","headers":{"X-Progress-Secret":"compare"}},
    {"name":"確認B","path":"/health","headers":{"X-Progress-Secret":"compare"}}
  ]}
]
```

文字列内で `${epoch}` と書くと置換される。ID、GUID、時刻などを比較対象から除く場合はケースの意味と列の由来を先に確認する。レスポンス本文はキー順とエスケープの差も検出するためバイト列を UTF-8 として比較する。

入力の `body` にある値全体が変数なら、その JSON 型を維持する。例として `{"Sequence":"${seq}"}` の seq が数値なら数値で送る。ヘッダとパスへの埋め込みは常に文字列。並列ブロック内では同一変数名への書き込みを避ける。

各サーバーの起動前に、空 DB と V1 DB で終了78、不正な Quest パスで終了134を確認する。カタログ例外の試験は E2E と同様に子プロセスで実行し、親が観測した終了コードを見る。

群別実行は環境変数で指定する。trade では PROGRESS_COMPARE_CPP_BUILD=/build/progress-trade、PROGRESS_COMPARE_REF_BUILD=/build/progress-trade-ref とする。PROGRESS_COMPARE_WORKDIR はホスト側のコマンド作業ディレクトリ、PROGRESS_COMPARE_LOG は標準出力の保存先。PROGRESS_COMPARE_REF_DB_NAME、REF_DB_PORT、REF_LISTEN、REF_PORT（いずれも PROGRESS_COMPARE_ 接頭辞）で参照側の DB コンテナ名、DB 公開ポート、アプリ内部ポート、アプリ公開ポートを指定できる。CPP 側も同じ。DB は既定で非公開、アプリ公開ポートは既定で動的に割り当てる。

各要求の例 `"generated":{"Response.Player.Stacks.0.StackId":"stack"}` はドット区切りの応答パスを指定する。同じ名前空間の値は初出時に両側の対応を確定し、再出現時に検査する。capture には実値が入る。generated-columns.json にテーブル名と列ごとの名前空間を設定すると、各行を応答の対応表で置換した後に並べ替えて比較する。未登録値は差になる。
テーブル列の照合は PROGRESS_COMPARE_GENERATED_COLUMNS=generated-columns.json で有効にする。既定では従来のテーブル比較を使用する。

SQL fixture は `{"name":"age delivery","sql":"UPDATE trade_proof.progress_outbox SET delivered_at=now()-interval '2 days' WHERE event_id=${eventId}::uuid"}` の形式で、起動した2個の DB コンテナで各1回実行する。SQL 内のプレースホルダーは引用符なしで記述する。各側の capture 値を SQL リテラル化し、コマンドタグ（影響行数）と結果行を厳密比較する。応答の生成値は capture 名で参照でき、全名前空間を通した初出番号（0始まり）が分かる場合は `${generated:stack:0}` でも指定できる。意図的なエラーには `"sqlstate":"23505"` のように期待コードを指定する。SQL はローカルの信頼できる fixture に限る。

`{"switch":"ref"}` または `{"switch":"cpp"}` は両アプリを SIGTERM で順次停止し、同じ DB で起動し直す。基準側は常に C#、比較側は指定した実装になる。C#→C++ は最初に ref、その後 cpp を指定する。C++→C# は前半を既定の C++ で処理し、その後 ref にする。基準側も同じ回数再起動し、サービス世代を揃える。各 switch 後に必要な世代を再取得する。SQL と switch は並列ブロックの前後に置く。並列ブロックの生成値は、全要求を投入してから要求列に記載した順に照合する。

fixture の SELECT が1行につき1個の JSON オブジェクトを返す場合、`"generated":{"event":"event"}` で SQL の結果も対応づけできる。各行に、両側で一致する一意な `key` を含め、SQL で同じ順にソートする。キーの重複、件数差、片側の NULL、対応の食い違い、他のフィールドの差は失敗になる。trade では台帳と JSONB に残る参照も generated-columns.json で指定し、配列要素には `*` を使う。input_hash の期待値は要求値から各 DB の SHA-256 で算出し、保存値に対応を与える前に照合する。決済試験は PROGRESS_COMPARE_GENERATED_COLUMNS=generated-columns.json で実行する。
並行試験で再送が契約に含まれる場合は retryOnce に status と body の完全な期待値を指定できる。ステータスと JSON 本文がバイト一致した側だけを1回再送し、最初の本文・対象側を RETRY として記録する。最終応答には通常の比較を適用する。
PROGRESS_COMPARE_MODE=IsolatedProof で両側とも空の試験 DB に Proof スキーマを作る。Canonical 用の起動異常試験・移行は既定モードで実行する。Proof の登録・再送・失効と全表は PROGRESS_COMPARE_GENERATED_COLUMNS=generated-columns-proof.json を指定して trade-proof-session で照合する。
withLock は sql、任意の blocked（1要求）、whileHeld（要求配列）を持つ。両 DB の専用トランザクションで sql を実行し、blocked がある場合は両側の要求がその DB セッションによりブロックされていることを pg_blocking_pids で確かめる。whileHeld の応答を照合し、両トランザクションの ROLLBACK 後に blocked の応答を照合する。ロック取得には8秒、HTTP には15秒、放置トランザクションには45秒の期限を設定する。
blocked に要求配列を与えた場合、各要求を順に送って、pg_blocking_pids の待機列が1接続ずつ増えることを両 DB で確認する。これにより同じ競合を二つの合法な取得順で再現できる。

決済の要求列は `trade-open trade-settlement` の順に実行する。前半がセッション済み2人のデータを作り、取引を開始してオファーを記録する。後半が同じ ID で承諾・並行再送・資産と全表の照合を行う。C#→C++ は `trade-switch-ref trade-open trade-switch-cpp trade-settlement`、C++→C# は `trade-open trade-switch-ref trade-settlement`。競合する取り消しと決済は `trade-race-accept-first` と `trade-race-cancel-first` を別々の空 DB で試す。
同じ検証済みバイナリを固定して複数の独立した DB で要求列を流すときは、ビルド成功後に PROGRESS_COMPARE_PREBUILT=1 を指定する。CPP_BUILD と REF_BUILD はそのビルドの出力先に合わせる。

要求列は従来の配列に加えて `{"serverEnv":{"PROGRESS_ISOLATED_REWARD_PROOF_MODE":"true"},"steps":[...]}` も受け付ける。報酬の proof 試験は PROGRESS_COMPARE_MODE=IsolatedProof と組み合わせる。全ケースで有効にするには PROGRESS_COMPARE_REWARD_PROOF=true を指定する。既定は無効。serverEnv は両サーバーへ同じ文字列を渡す。DB 接続・実行モード・サービス認証は基盤が管理する。秘密は `{"fromEnv":"ホストの環境変数名"}` で参照できる。値は一時 env ファイルで渡し、コマンドや起動失敗ログには出力しない。連続したケースで設定が変わると両実装を同じ DB 上で再起動する。

HTTP ステップの `"headers":{"Content-Type":null}` は本文を送っても Content-Type を省略する。ヘッダー名の大文字小文字は問わない。ほかのヘッダーも null で省略でき、空文字列は空の値として送る。Content-Length は HTTP クライアントが本文に合わせる。UTF-16 や BOM など、バイト列を指定する要求は通常の body の代わりに `"bodyHex":"7b007d00"` と書く。

withLock の whileHeld には通常の HTTP、SQL fixture、`{"blocked":{HTTP 要求}}` を記載順に置ける。blocked は両側で実際の DB ロック待ちを確認して次に進む。SQL fixture は保持用トランザクションとは別の接続で実行・コミットし、両側の結果を比較する。保持側の終了方法を `"finish":"COMMIT"` にすると、全ステップ成功時にロック取得用 SQL の更新も確定する。既定は ROLLBACK。例として `{"withLock":{"sql":"SELECT * FROM trade_proof.player_root WHERE user_id='a' FOR UPDATE","whileHeld":[{"blocked":{"method":"POST","path":"/api/progress/command","headers":{"X-Progress-Secret":"compare"},"body":{"UserId":"a","SessionEpoch":1,"Command":{"Operation":"GetPlayer"}}}},{"sql":"UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1"}],"finish":"ROLLBACK"}}` のように指定できる。行待ちが必要な場合は、実際にロックと競合する読み書きの要求を使う。
