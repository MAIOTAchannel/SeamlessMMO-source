# 制御パネル k8s マニフェスト (`deploy/k8s-panel`)

`docs/control-panel-remote-only-redesign_20261116.md` §4.2・§4.6 に基づく、`seamless-panel` ネームスペース用のマニフェスト一式です。

## ファイル一覧

| ファイル | 内容 |
|---|---|
| `namespace.yaml` | `seamless-panel` ネームスペース |
| `rbac.yaml` | `ServiceAccount` と `default` ネームスペース限定 `Role` / `RoleBinding` |
| `panel.yaml` | 制御パネル `Deployment` と `Service`（ClusterIP `8081`） |
| `cloudflared.yaml` | `cloudflared` `Deployment`（`automountServiceAccountToken: false`） |
| `networkpolicies.yaml` | パネル Pod への受信制限（cloudflared のみ）と `zonemanager` への 7060 許可 |
| `secrets.example.yaml` | `panel-config`、`cloudflared-tunnel`、`panel-i3-ssh` のひな形 |
| `Dockerfile` / `Dockerfile.dockerignore` | `node:22-bookworm-slim` + `kubectl` + `openssh-client`（R2 の新 `server.js` 前提、リポジトリルート基準のビルド用） |
| `validate-manifests.test.js` | RBAC 制約・NetworkPolicy・秘密情報非混入の静的検証テスト |

## 検証

```bash
node --test deploy/k8s-panel/validate-manifests.test.js
```

## 注意事項

- 全体の開発・導入手順（Cloudflare・i3・k3s の順番）は [tools/control-panel/README.md](../../tools/control-panel/README.md) を参照してください。
- `panel.yaml` のイメージタグは `:latest` のままにせず、k3s へ適用する際に CI が push したコミット SHA タグへ固定してください。
- `ghcr-pull` Secret は `default` ネームスペースにしか存在しないため、GHCR が private の場合は `seamless-panel` ネームスペースにも作成してください。
- `cloudflared.yaml` のイメージ版は `2026.11.0`（2026-11-17 の導入時に使った版）です。更新するときは `cloudflare/cloudflared` のリリースを確認してから変えてください。
- `secrets.example.yaml` の `<...>` プレースホルダーには実環境の値を設定し、実値を含むファイルを Git にコミットしないでください。
