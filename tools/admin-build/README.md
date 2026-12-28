# 管理ワールドのビルドworker

管理クライアントが要求した保存版から、WindowsクライアントとWindows/Linux専用サーバーを生成する。デプロイは実行しない。

## 起動

Gatewayの `SEAMLESS_ADMIN_BUILD_QUEUE` とworkerの `--queue` を同じディレクトリに設定する。キューはビルド用checkoutの `outputs` 配下に置く。Unity Editorには対象プラットフォームのDedicated Server Build Supportが必要。

```powershell
$env:SEAMLESS_ADMIN_BUILD_QUEUE = 'P:/UnityProjects/SeamlessMMO-admin-client/outputs/admin-build-jobs'
node tools/admin-build/worker.mjs --queue $env:SEAMLESS_ADMIN_BUILD_QUEUE --project 'P:/UnityProjects/SeamlessMMO-admin-client/unity' --editor 'C:/Program Files/Unity/Hub/Editor/6000.3.16f1/Editor/Unity.exe'
```

`--once` は現在のジョブだけを処理して終了する。ビルド先のUnityプロジェクトを別Editorで開かないこと。通常開発中のEditorとは専用checkoutを分ける。

## ファイル契約

- `<JobId>.request.json`: Gatewayが確定した `JobId`, `WorldId`, `Revision`, `WorldJson`, `Target` (`windows` / `linux`)。
- `<JobId>.status.json`: `Queued` / `Running` / `Succeeded` / `Failed` と、メッセージ・成果物パス。
- `artifacts/<JobId>/Client`: Windowsクライアント。
- `artifacts/<JobId>/Server/<ZoneName>`: 各論理ゾーンの専用サーバー。
- `artifacts/<JobId>/build-manifest.json`: クライアント・サーバーが同梱するワールドのSHA-256、版、実行ファイル一覧。

workerは固定入力を使ってPlayerとServerを別々のUnityプロセスで生成する。両者のワールドJSONが入力とバイト単位で一致し、実行ファイルが存在するときだけ成功を返す。成果物の起動・接続検証はビルド成功とは別に実施する。

## 中断後の復旧

workerを強制終了した場合は `.worker.lock` が残り、新しいビルドを開始しない。workerと記録されたUnityプロセスの両方が終了したことを確認して、同じ起動コマンドへ `--recover-lock` を加える。どちらかが生きていれば復旧操作は拒否される。

中断していた `Running` ジョブは失敗として記録される。必要なら管理クライアントから新しいジョブを要求する。完成済み・失敗済みのジョブを自動で上書き再実行しない。

## テスト

```powershell
node --test tools/admin-build/worker.test.mjs
```
