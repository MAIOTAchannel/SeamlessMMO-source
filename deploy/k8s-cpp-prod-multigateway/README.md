# C++ 本番の multi-Gateway overlay

`deploy/k8s-cpp-prod` の Gateway を 2 Pod にする overlay です。**適用していません。** 稼働中の構成は 1 Pod のままです。確認済みなのは静的な render と、共有 Redis を使う自動テストだけです。実クラスタで複数 Gateway を動かした結果はありません。

```bash
kubectl kustomize deploy/k8s-cpp-prod-multigateway --load-restrictor LoadRestrictionsNone
```

## 適用前の必須条件

- **この節を追加したコミット以降からビルドした Gateway イメージを使います。** `deploy/k8s-cpp-prod/kustomization.yaml` から引き継ぐ digest はそれより古いので、そのまま適用してはいけません。新しいイメージの digest に固定し直します。
- **古い Gateway と混在させません。** C# 版だけでなく、この節を追加したコミットより前の C++ 版も禁止です。1 Pod でも古い版が残っていると、更新中を含めて隣のゾーンのゴーストが消えます。先に入口を閉じて古い Gateway をすべて止め、その後に新しい版を起動します。
- **古い Gateway へ戻すときは、すべての Zone（i3 の 4 台を含む）も再起動します。** 新しい Gateway はゴーストの世代番号を Redis の時刻から始めます（約 1.8e16）。古い版は小さい番号から始めるので、動き続けている Zone はそのゴーストを古いものとして拒否します。手順は [CPP-CUTOVER-PROD.md](../CPP-CUTOVER-PROD.md) の「Gateway だけを戻す場合」にあります。

## 必ず守る設定

| 設定 | 値 | 理由 |
|---|---|---|
| `GATEWAY_GHOST_TRANSPORT` | `redis` | `direct` は単一 Gateway 専用。ほかの Gateway が受け持つ Zone へゴーストが届かない |
| `ZONE_GHOST_SINGLE_GATEWAY`（Zone 側） | `0`（既定） | 1 にすると Zone は最も古い接続の Gateway だけへゴーストを送る。その Gateway が relay lease を持っていなければ、ゴーストは捨てられる |
| `GATEWAY_ID` | Pod UID | 同じ値の Pod が 2 つあると、session と lease の所有者を区別できない |
| `GATEWAY_REDIS_PREFIX` | 全 Pod で同じ値 | 違うと Gateway 間の転送と所有権が共有されない |

## `ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS`

Zone が同時に保持する認証済み Gateway 接続の上限です。再接続中は古い接続と新しい接続が重なるため、`Gateway の最大 Pod 数 × 2` 以上にします。`deploy/k8s/event-network-capacity.yaml` の 8 は 2〜4 Pod 用です。`maxSurge: 1` の更新中は 1 Pod 増えるので、4 Pod で運用するなら 10 にします。

i3 の Zone はこの ConfigMap を読みません。Zone 側の環境ファイルを別に確認してください。

## 配置ごとの注意

- **Pi 5 の 1 ノード**: 2 Pod は同じ CPU と SD カードを分け合うので、容量は 2 倍になりません。ノード障害にも効きません。効果があるのは、Gateway のメインループ（1 スレッド）が上限で、CPU に空きがある場合だけです。
- **複数ノード**: `externalTrafficPolicy: Local` では、Gateway Pod がないノードに届いた UDP は捨てられます。前段の UDP ロードバランサーは、Pod のあるノードだけへ、同じ利用者を同じノードへ送る必要があります。
- **edge relay（Azure の前段中継）**: 中継が送信元 IP を書き換えると、全利用者が同じ IP に見えます。`sessionAffinity: ClientIP` は全員を 1 つの Pod へ集めるので、負荷は分散しません。適用前に、中継が送信元 IP を保つか、中継側で Pod を選ぶ構成にしてください。
- **NAT の再割り当て**: 利用者の IP が変わると別の Pod へ届くことがあります。その場合は再接続になります。
- **更新**: `RollingUpdate` では新旧の Pod が同時に動きます。新旧とも「適用前の必須条件」の節を追加したコミット以降の版である場合だけ使えます。C# 版やそれより前の C++ 版と混ぜたり、`GATEWAY_GHOST_TRANSPORT=direct` の Pod を残したりしないでください。
