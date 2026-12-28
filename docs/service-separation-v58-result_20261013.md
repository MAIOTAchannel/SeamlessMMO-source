# 専用診断 v58 の実行記録（2026-10-13）

## 判定

限定NoPriv launcher到達を実証した。全体判定はUnknownを保持する。Root、VM、M02、unit作成、全資源帰属の合格は0件。
既存サービスの停止・再起動・設定変更は実施していない。旧scopeを再利用していない。

## 実行と現物

実行scope: v58、nonce: 83d95e237efd461aa3088d4ec903cbf7（消費済み、再実行禁止）。
コードは fixture worktree の tools/service-separation-readonly-v57-20261013 に保存した。ディレクトリ名v57は保存先の名称であり、authority purpose/scopeはv58。

- readonly_entry5.py SHA256: eed05e0f4b8d268c0812c106f6efbd98aa42f5c0e7ef64e54d4f0c886efa6a0a
- readonly_actual_outer5.py SHA256: d1600e8174d70194773faa1a3df96094626a3983c4e479b956f0917ff2f331f0
- readonly-authority04.json: 3149 bytes / SHA256 fd89ceb95674057b733a17e8e8298c67587923a563fc403b76ecec3455593876
- readonly-outer-result04.bin: 4499 bytes / SHA256 ebbf26c6a4a92012a52786bbcbc86f9c4a131235f43808fa85dc4b06a46c529c
- readonly-attempt-83d95e237efd461aa3088d4ec903cbf7.json: 296 bytes / SHA256 bd251fe79982c055618192878128851c05d9987b0b619f86be98f7b21eb26264

native SSH actual_wait_rc / terminal_poll_rc / rc はすべて2。stdout 294 bytes、SHA256 2536c539eb32b37380f35d9c61a26421dc8bca499f8ffce6dc856ac6f0b04aa4。stderr 0 bytes、両EOF、SSH回収、reader消滅、complete_capture_verified=True。
typed frame は preflight_reached_no_priv、readonly_frame_verified=True、readonly_rc_matches=True。provider_called=False、secret_calls=0、packet_sent=False、READY=False、root_qualification=False。
PowerShellを介したexec_commandの終了値は1。この外側の値をnative SSH rc2に上書きしない。

Outer capture closed=Trueと、Entry closure=False / Launcher cleanup_unknown=Trueは別の観測である。launcher全体のcleanup成立やRoot absenceは未証明。

## 容量と保持

現在所有するEntry5/Outer5だけをNTFS圧縮し、logical content/SHAを保持した。物理allocationはEntry5が24576から16384、Outer5が16384から12288 bytesになった。既存証拠・固定image・旧候補は変更していない。

新purposeの予約総額8065024 <= 8388608 bytes。files3735552、Windows control2031616、i3 control2097152、extra200704を保持。
保存物最悪計上3725800 <= 3735552。実行後の136 files/4 dirs計上3648272、未使用future65536込み3713808 <= 3735552。
実行前134ファイルのSHAを実行後と照合し、変更0件。
既存118ファイルの別ledgerは8284272 bytes、SHA d14ab28172fccde76ab820525225871292ea8759fe49249fb400b367ebe56e4b、旧69/固定14照合差異0。

Windows既知payload工程計上753513 <= 2031616、extra既知一時payload159744 <= 200704。
これは制御コード属性・source・census工程見積・bounded bufferの計上であり、AST/object overhead/full heap/RSSピークの物理上限証明ではない。終了済み独立測量プロセスのarchive code attributesはfresh診断processへ注入していない。

i3読み取りpreflightではMemAvailable12165562368、/・/tmp・/srvの空き664223367168 bytesを観測。固定python/systemd-run/systemctl/libc SHA一致。KVMはmetadataのみ（host UID0/GID994、0660、10:232）、open/unit/VMは0。
Windows直前RAM4953075712、Pドライブ空き1659280482304 bytesを観測。これは単発点であり、連続quiet/resource帰属の証明ではない。

## レビューと残条件

独立担当bounded_reviewがexact CODEと限定EXEC tupleを承認。実行後は結果現物のtyped projection/rc/captureを読み取り、限定launcher到達証拠として承認した。旧全134hashと容量の再測量は親の供給証拠として評価した。

次のprivate KVM診断には新nonce、privileged authority、exact source/origin tuple、実行前容量/RAM/保全、および実READY/delivery/provider/所有unit cleanupの証明が必要。
全M02 gateにはさらにproducer registration/drop/fence、materialization、署名済nft/quota、全writer/flow制限、host RSSピーク/CPU/IO/通信帰属、guest census、normal adapter実source接続が残る。
Windows旧8→4の全ID・削除主体は未確定。Security権限・旧全ID証拠不足を維持し、欠落を0補完しない。
固定Eval0.2.0・承認済み24計画・固定image IDは変更していない。

この文書は監査用の作業記録であり、VM投入入力・診断実行コードではない。運用scopeの全heap証明に読み替えない。
