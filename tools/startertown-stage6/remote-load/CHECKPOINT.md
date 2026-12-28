# 2026-10-01 preparation checkpoint

追記: 同scope再開後にrunnerとcontrolled fixtureを実装した。以下は最初の一時checkpoint履歴であり、現行の利用方法・残scopeはREADME.md、最終検証はoutputs/startertown-zone-stage6-20261001/remote-load-validationを参照する。実サーバー未接続、親担当独立review待ち。

親担当からStage5独立review枠確保のため、安全な区切りで一度返す依頼を受領した。既存ファイル未編集、新規ファイルのみ。実接続・実Auth・SSH・Unity・Docker・30分観測・障害試験なし。

実装済み: 設計、net10プロジェクト、製品sourceリンク、env/四Zone manifest validator、full/command batch count検証、v2 admission/binding ACK/framed owner/movement受信、immutable SetCharacterClass command追跡、専用ランダムアカウント、制限付き四endpoint metrics collector。これらは接続未実証であり準備コード。

Programはlive runner未実装の明示拒否のみ。引数なしはhelp、--self-testだけローカルcontractsを検証、それ以外exit2。実接続試験前に独立レビューを要する。

続行項目:
- Program orchestration: TLS既定GrpcChannel、8Auth/8owner待ち、四Zone active_players各2のpreflight、全8ready後だけ純観測開始、heartbeat/raw JSONL/report、collector queue bounded/reset検出、CPU/private/working set。
- 純窓後pending drain、正常disconnect、新Login/full snapshot owner待ち、旧SIDと新SIDの違い照合。現在RemoteBotは同一アカウントとrevision/class照合を持つがSID差の明示検証は未接続。
- Zone namesはtools/control-panel/startertown-zone-profile.jsのStarterTown/StarterTownWest/StarterTownEast/StarterTownSouthと一致、coordinate protocol=1はZoneCoordinateFrame.csと一致することを確認済み。配備manifestとの照合は続行時。
- Bot subscriptionsの全wire型の制御local fixture確認、command batch Kind/ChangedDomainMaskの正確な契約確認。未対応incomingは現状failclosed。
- 再ログイン時Start/owner state、Unknown terminal/pending記録、finalreport秘密非露出、引数の未知option拒否、全実装レビューとfocused検証。
- boundary route/retirement server証明、gather/combat/death、DB/fault、遠隔host資源は別残scopeとしてreport。

ビルド: dotnet build tools/startertown-stage6/remote-load/RemoteLoad.csproj -c Release --nologo 成功、0errors/15warnings。警告はlinkした既存Unity ClientProgressCommandState/EntityPacketsのnullable。

focused検証: dotnet tools/startertown-stage6/remote-load/bin/Release/net10.0/StarterTown.RemoteLoad.dll --self-test 成功、17checks。legacy拒否、pending bytes防御コピー、Unavailable保持、wrong sequence拒否、matching terminal完了、batchcount/marker拒否、metrics n0/NaN拒否、四Zone要件、owner/frame wire roundtripを確認。RemoteBot実constructor/UDP exchange/TLS/Authは未検証。
