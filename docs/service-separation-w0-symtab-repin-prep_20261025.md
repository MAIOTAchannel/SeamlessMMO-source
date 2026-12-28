# W0 機能分離 — .symtab 上限の再 pin 準備 2026-10-25

[docs/pr17-prep-remaining-1to3_20261023.md](pr17-prep-remaining-1to3_20261023.md) の W0 の続き。10-12 の実行が「Go バイナリの ELF 検査（.symtab 上限）」で中断し M02 未受理になっている件について、原因の確定と、再 pin 連鎖（helper → driver → proposal）の仕様・ランブック・独立レビュー項目を用意した。

**本書は準備・仕様のみ。** SHA 固定カプセルの再生成、SOURCE 保存、private 実行、i3 への SSH/sudo/root/KVM/driver 起動はしていない（すべてユーザー実行・別 gate）。固定条件・原本は改変していない。

## 原因（証拠つき）
証跡 `outputs/service-separation-elf-v47-20261012/desktop-d1-result-and-readonly48.json` の `elf_secondary`（検査対象 = i3 上の Docker デーモン Go バイナリ）:
- body 105,394,632 B、section_count 40。
- `.symtab`: offset 93,697,416 / bytes 3,115,776 / entry_bytes 24 → **シンボル数 = 3,115,776 ÷ 24 = 129,824**。
- `go_selected_secondary`: `nfunc=99,683`（gopclntab 経由）、`indexed_entries_walked=99,683`、`all_names_decoded=false`、`ELF_full_symtab_walk=false`。
- `i3-root-auth-trace-identity-result06.json`: `ELF_symbol_analysis_performed=false`、`M02_accepted=false`。

probe02（`i3-root-trace-identity-probe02.py` 231–233 行）の `.symtab` 走査は `symbol_limit=100000` で束ねている。実バイナリの `.symtab` は **129,824 > 100,000** なので、`.symtab` の完全走査が上限で打ち切られ（fail-closed）、ELF シンボル解析が未実施のまま M02 に進めない、というのが中断の直接原因。gopclntab の `nfunc=99,683` は 100,000 未満なので index 走査だけは通っている。

> 注意: 現在の helper は probe04（下記 SHA、15,722 B）で、`.symtab`/`symbol_limit` の文字列が平文で出ない（派生/パック形）。`symbol_limit=100000` は probe02 で確認した値。**再 pin の着手前に、現 helper が実際に用いている `.symtab` 走査上限が同じ 100,000 であることを現物で確認する**こと（違えば本書の数値前提を更新する）。

## 現在固定されている SHA（result06 の source_terminal_audit より）
再 pin はこの3者を順に張り替える。いずれも `outputs/service-separation-elf-v47-20261012/` 下。
| 役割 | ファイル | bytes | body sha256 | metadata sha256 |
|---|---|---|---|---|
| helper | i3-root-trace-identity-probe04.py | 15,722 | `610ad4631d86c7ef0a6d21138981959fb502957e8d984e281dc1fadb58c6e724` | `a959f088ec004c40971a4c15b18b3534a7aca33bf30b0ad403704778d9c6e8b0` |
| driver | root-auth-challenge-driver06.py | 23,114 | `72dc3b8191fafe2fdba54a4b7bd16e54caf9bfd580cf13349d3f83a97fb36104` | `d1354bae7053485a444f89c79a11b521c2513615d0de1849ed1cac6dc1e390f8` |
| proposal | approved-self-kernel-review48.json | 2,721 | `598b5e5bf20c07d95c9a69371f71f535647e1c0c23f5fbf76b57906612c7a0c6` | `48b234aa7357549eca0c38c24ecd75484d3bc0251b54f68940972996e5a95a14` |

driver06 は派生ソースを SHA で pin している（`RAW_SHA256=62595413fd8c0f06ea88b3ad2987dc6e6035ef6a772a44ea056305a966e50028`、`PACKED_SHA256=13ff4c04af8e19af9ed072041bba2ae259c199be8c54a2732652966506d88e8a`）。helper 本体を変えるとこの派生 SHA も変わるため、連鎖で張り替える。

## 変更仕様（再 pin の中身）
1. **上限の引き上げ**: `.symtab` のシンボル走査上限を、実測 129,824 に十分な余裕を足した値へ上げる。
   - 推奨: `symbol_limit = 200000`（129,824 の約1.54倍。将来の daemon 更新での増分も吸収）。根拠を proposal に明記する。
   - **fail-closed は維持**: 上限は撤廃せず有限のままにする（病的バイナリで RAM を食い潰さないため）。併せて `.symtab` 読み出しの byte 上限（entry_bytes×上限＝24×200000=4,800,000 B 相当の読み出し境界）と、capture/receipt の既存 cap（helper の info_fd cap、stderr capture 8192/16384 等）との整合を確認する。超過時は従来どおり `Hold`/`Unknown` を返す（0 や成功に化けさせない）。
   - 併記すべき制限: `all_names_decoded`/`ELF_full_symtab_walk` を true にするのは「上限内に収まり、かつ名前デコードまで完了」したときだけ。上限を上げても対象が更に大きければ再び fail-closed。
2. **再 pin 連鎖（helper → driver → proposal）**:
   1. helper（probe04 相当）の `.symtab` 上限を 200000 に変更 → 新 helper 本体 SHA と bytes を採る。RAW/改行/ASCII を無駄に整形しない（整形で SHA が変わる）。
   2. driver06 が helper（またはその派生）を pin している `RAW_SHA256`/`PACKED_SHA256`（および helper body SHA）を、新 helper から再生成した値へ更新 → 新 driver 本体 SHA と bytes を採る。
   3. proposal（approved-self-kernel-review48.json 相当）の `source_terminal_audit` に載る driver/helper/proposal の SHA・bytes を更新し、新しい上限値と根拠、M02 への影響範囲を記す → 新 proposal SHA。
   4. 上記を独立レビューに回し、承認後に**ユーザーが**実 origin 発行・実行（別 gate）へ進む。
3. **やらないこと（この準備の範囲外・別 gate）**: カプセルの実再生成を本番 path へ保存、private 実行、i3 への接続・root・KVM・M02 校正。先行の neutral 診断1回の承認は消費済みで、実行には新たな承認が要る。

## 独立レビュー チェックリスト
- [ ] 現 helper(probe04) の実上限が 100,000 であることを現物確認（平文でなければデコードして確認）。
- [ ] 新上限 200000 が実測 129,824 を上回り、かつ有限（fail-closed 維持）であること。
- [ ] `.symtab` 読み出しの byte 境界・capture cap・receipt cap と新上限が矛盾しないこと（上限内でも read/capture 上限に当たるなら Hold を返す）。
- [ ] helper→driver→proposal の SHA 連鎖が、整形差分なしで再生成され、相互に一致すること（driver の RAW/PACKED、proposal の3 SHA）。
- [ ] 変更が「上限値のみ」で、所有権・退役・保存一回性・KVM 非 root 条件など他の固定評価条件を緩めていないこと。
- [ ] 旧証拠（result06、d1-result48、cause-evidence01 等）を改変せず履歴として保持していること。
- [ ] 上限引き上げ後も、対象がさらに大きい場合は fail-closed になる旨が proposal に明記されていること。

## 実行フロー（ユーザー側・参考）
再 pin とレビューが済んだ後の実行は handoff.txt「全実行の残り」に従う。独立レビュー → 承認 tuple を1回だけ実行（own handle PID/creation、40秒転送/45秒回収、EOF/reap/reader 終了、capture 32KiB 実費） → 失敗は NFO で同 tuple 再実行しない → COPY 同時表と Native ledger を閉じる → SOURCE 保存は別審査 → private 実行許可（別） → 非 root 専用 KVM 実証 → 専用 VM 診断 → M02 校正（manifest を唯一の実行条件、停止予算270分・seed42・warm30/observe120/drain30/timeout210、runs=0 から）。i3=`maiota@192.168.0.50:10000`、鍵=`C:\Users\h2005\.ssh\id_ed25519_i3`。SSH/sudo/root/KVM/driver 起動はすべてユーザー。
