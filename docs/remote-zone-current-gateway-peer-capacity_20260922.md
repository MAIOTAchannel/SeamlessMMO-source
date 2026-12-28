# Remote Zone の current Gateway peer 上限

remote Zone は `ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS` を必須として、現在認証済みの Gateway transport を Zone 側で上限管理する。値は 1 以上の整数にする。再接続では旧 transport と新 transport が短時間重なるため、単一 peer 前提にはしない。

deployment の既定値は `4`。Docker Compose、Agones の両 Fleet、Windows から Pi k3s へ接続する Zone 起動、Control Panel の local/k3s Zone 起動で同じ意味の値を Zone process に渡す。Control Panel の上書きは `CP_ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS` であり、未指定時は `4`、0・負数・小数・上限超過は起動を拒否する。

この設定は Zone process 専用で、`GATEWAY_MAX_REGISTERED_ZONES` のような Gateway の Zone 登録数上限とは別物である。Gateway deployment には渡さない。

イベントsenderとchannel policyは同じPを使う。placement/lifecycle/admissionの容量A（`ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS`）とは独立しており、A=2・P=4でもsenderが4接続を保持できることを検証する。
