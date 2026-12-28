# VS-00 実 Unity E2E ハーネス

最終確認: 2026-12-04（develop 6876b29f）

## 現行入口と旧ハーネスの撤去

`tools/run-adventure-vs00-e2e.ps1` は撤去済み（2026-11-17, `f92c5809`）。以下の旧コマンドは現在実行できない。現行の関連入口は `tools/run-adventure-v2-e2e.ps1` と共通関数 `tools/lib/adventure-e2e-functions.ps1`。

```powershell
pwsh -File tools/run-adventure-v2-e2e.ps1
# 現行identityと一致するstampがある場合
pwsh -File tools/run-adventure-v2-e2e.ps1 -SkipBuild
```

V2は `-SkipBuild`／`-ArtifactRoot`／`-ResultPath` を受け取り、remote progressの経路を検証する。既定artifact rootは `outputs/adventure-v2-e2e`、run固有ディレクトリに `manifest.json` を保存する。6 checkpointの順序、初期quest受理、2回の死亡復帰を検査する。共通のUnity出力基点は `outputs/adventure-vs00` のまま。

V2スクリプトはdotnetバックエンドとUnityビルドを使う検証ハーネスであり、`server-cpp/` の本番構成そのもののE2E証明として扱わない。今回実行していないため、現行developでの完走、サービス前提、C++本番経路との互換は（未確認: 静的照合のみ）。

## 旧VS-00の設計記録（現行の実行手順ではない）

以下は削除前の説明を保持したもの（未確認: 撤去されたlauncherの保証や当時の結果ファイルは今回再検証していない）。現行のクライアントrunnerは `unity/Assets/_Client/Scripts/Debug/Vs00AdventureScenarioRunner.cs`、ビルド入口は `unity/Assets/Editor/Build/BuildCli.cs` の `BuildVs00Harness` に残るが、旧スクリプトの存在を意味しない。


`tools/run-adventure-vs00-e2e.ps1` は、同一 Development build の Client、Gateway、Village Zone、Grassland Zone を一時資格情報・空きポート・一時 DB で起動する再現用ハーネスである。起動した PID だけを finally で停止し、既存プロセス、既存 DB、固定ポートは操作しない。

```powershell
pwsh -File tools/run-adventure-vs00-e2e.ps1
```

結果は ignored な `outputs/adventure-vs00/results/vs00-e2e-<run-id>.json` に出る。現行レビュー用の実測結果は `outputs/adventure-vs00/results/vs00-e2e-active-final-r6.json` に保存する。Unity build前後のHEAD/content hashが一致した場合だけbuild stampを作成し、`-SkipBuild` はそのstampと現行identityが一致するbuildだけを利用する。

```powershell
pwsh -File tools/run-adventure-vs00-e2e.ps1 -SkipBuild
```

Client の `-vs00AdventureScenario` は Development/Test build で、`-vs00ResultJson` と `-vs00EnableSelfDeathTest` を同時に与えた時だけ起動する。自己死亡 packet はさらに Development/Test の Zone と `-vs00EnableSelfDeathTest`、接続済み session/entity を要求する。Release と通常起動にはシナリオと受付コードが含まれない。

シナリオは通常の `MoveInputPacket`、Gateway/Zone の境界転送、`EntityHealth` の敵対ダメージ、既存死亡復帰を通し、Village→Grassland→Village と両 Zone の死亡復帰を確認する。進行状態は次の6 checkpointを順にすべて通過し、各時点でGateway/Clientの非空inventoryとquest digestの一致を判定する。

1. `initial`
2. `grassland-after-transfer`
3. `grassland-after-death`
4. `village-after-roundtrip`
5. `village-before-death`
6. `village-after-death`

死亡〜復帰待機中にも短時間だけ境界側へ通常入力を送る。Zone権威はその転送を拒否し、JSONの`RespawnTransfers`に期待/観測Zoneと拒否結果を記録する。各復帰はfull HP、Guard/Barrier/Counter解除、専用anchor、Client/Server位置一致に加え、3秒未満のdead/pending観測、dead/pendingからactiveへの実遷移回数が1回、実遷移時間が2.8〜3.6秒であることを機械判定する。最初のactive edge時刻は固定し、0.35秒のClient位置補正待機中も再dead→active edgeを数える。結果JSONには`RespawnTransitionCount`、`RespawnTransitionElapsedSeconds`、`RespawnWithinExpectedWindow`を記録する。

Unity buildの完了はrun専用logの完了markerとClient/Village/Grasslandの全出力で判定する。launcherは`CreateProcessW(CREATE_SUSPENDED)`でUnity rootのPID/process/thread handleを取得し、kill-on-close Windows Job Objectへのassign成功後だけ`ResumeThread`する。successでは全出力・marker・root handle終了後だけjobを閉じる。failure/timeout/assign/resume失敗ではjob closeで子孫を停止し、root process handleへ`TerminateProcess` fallbackと`WaitForSingleObject`を行って全handleを閉じる。各native return値とwait結果を検査し、既終了はexitとして扱い、timeout/WAIT_FAILED/close失敗はWin32 error付きcleanup failureとして主例外と集約して送出する。close後のhandleは再利用しない。process名・CommandLine検索はしない。build前の`ProjectSettings.asset` snapshotは単一`ReadAllBytes`からcontent/hash/期待正規化bytesを導出する。Unityが既知の`99f9c949...` preloaded asset行だけを削除してidentityが変わった場合だけ、`FileShare.None`の同一handleで現在bytesを再読して期待値と完全一致を確認し、同handleでtruncate/write/flushしてsnapshotを復元しpost-build identityを再検証する。共有中・予期しない差分・compare/write間の競合は復元せず失敗しstampを作らない。self-testはその競合書込み拒否、Unicode引数quote、即時root exit後のjob-owned child cleanup、Assign/Resume失敗、Terminate/Wait/root/job CloseHandle失敗注入とexact PID不残存を検証する。成功run rootはcleanupし、失敗run rootは診断のため保持する。
