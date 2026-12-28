# Quest catalog preflight

計画29（AC-29-1）の最小実装。Gatewayと同じ`QuestCatalog`ソースを使い、ゲームやDBを起動せずにJSONを読み取り検証する。入力ファイルは変更しない。

リポジトリルートから実行する（.NET 10 SDKが必要）。

```powershell
dotnet run --project tools/QuestCatalogValidator -c Release -- backend/gateway/GatewayServer/quests.json
```

終了コードは正常`0`、不正データ・読み取り失敗`1`、引数不備`2`。失敗理由は標準エラーへ、成功時の件数は標準出力へ出す。最初の不正箇所で停止する。

検査対象は必須ID・目的、重複クエストID・依頼人ID、未定義依頼人・前提クエスト、前提循環、未定義目的種別、非正の目的数、負の経験値報酬、配列内のnull。経験値報酬の省略・0、既存の大文字小文字と定義済み数値種別、VisitZone目的数の1への補正は従来互換とする。負の報酬は従来の0への補正からエラーへ変更するため、独自カタログもこのコマンドで事前確認する。

敵・ゾーン・素材・レシピ・装備の別カタログとの参照照合、Progressの報酬カタログとの整合、成果物の版/hash、旧セーブ、Unity実Player、DB、公開工程は対象外。AC-29-1全体の完了を意味しない。

回帰テスト:

```powershell
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --filter "FullyQualifiedName~Quest"
```

復元は今回の`QuestCatalog.cs`差分を戻し、このツールと追加した`QuestCatalogValidationTests.cs`を取り除く。カタログ本体・保存データ・既存作業の差分は変更しない。
