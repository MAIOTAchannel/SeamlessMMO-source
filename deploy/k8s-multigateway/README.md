# multi-Gateway 検証用 overlay

この overlay は remote Gateway を 2 replica、ZoneManager を 2 replica にするための deploy/k8s overlay です。Progress の PostgreSQL authority は base の ProgressServer にのみあり、Gateway は DB 接続文字列・PVC・SQLite path を持ちません。

適用前に外部 Redis と PostgreSQL、Progress TLS 証明書、CA ConfigMap、および deploy/k8s/secrets.example.yaml に記載した Secret を operator が用意します。実値をリポジトリ、shell history、render 出力へ残してはいけません。

```bash
kubectl kustomize deploy/k8s-multigateway
kubectl apply -k deploy/k8s-multigateway
```

overlay は Gateway replica ごとの Pod UID を GATEWAY_ID として使い、全 replica に同じ Redis routing prefix を渡します。Gateway の Progress origin は base の https://progress:7080/ のままで、CA は base の read-only ConfigMap mount から SSL_CERT_FILE へ渡されます。Progress は ClusterIP :7080 だけであり、Auth Ingress へ Progress route は追加しません。

## 検証境界

このリポジトリで確認できるのは manifest の static render と構造です。TLS 疎通、CA chain / hostname 検証、Progress DB readiness、正常 remote admission、クラウド LoadBalancer の UDP 挙動は実証していません。外部公開または本番稼働へ進める前に、実クラスタでそれぞれを確認してください。
