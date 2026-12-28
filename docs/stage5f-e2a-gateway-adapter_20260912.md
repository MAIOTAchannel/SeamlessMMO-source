# E2a Gateway adapter

Gateway は remote mode でだけ Progress event client と ZoneManager lease validator を生成する。validator credential は `ZONE_OUTBOX_LEASE_VALIDATOR_SECRET` 専用で、Progress、Auth、Gateway server、connection secret の再利用を起動時に拒否する。

Zone event HTTP request は受信時の ZoneManager UUID、Zone registration reference、connection attempt、peer、generation、host generation を凍結する。worker は mutable な登録辞書を読まず、登録インスタンスの atomic current flag だけで lease 前後と HTTP 後を確認する。切断または再登録後の完了は terminal を送らない。

Accepted 後の C2 commit は immutable full tuple を保持する。retry は旧 peer を使わず、同じ ZoneManager ID、name、generation の current registration を再解決し、reliable control queue が 64 未満のときだけ送る。exact receipt だけが obligation を retire できる。
