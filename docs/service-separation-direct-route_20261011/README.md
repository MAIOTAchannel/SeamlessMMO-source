# サーバー機能分離: 専用direct経路の準備と制約診断 (2026-10-11)

対象は承認済み24計画・W0-FIXTURE-EVAL@0.2.0を保持したM02前提条件の解消。共有サービスを停止しない。固定image ID・既存消費済scopeを置換せず、新しい所有scopeだけを準備する。

## SSH/KVM確認

ユーザー指定に従い既存SSH設定と対象資格情報の場所を確認した。i3 aliasは既存鍵によるmaiotaアカウント接続に成功した。UID1000、KVM group994には非所属、/dev/kvm mode0660でアクセス不可。既存鍵によるroot SSHはpublickey拒否。認証設定・所属groupは変更していない。調べた資格情報保管先では当該sudo用ファイルを確認できず、ゲーム用credentialは復号しなかった。PC全体に資格情報が存在しないという結論ではない。

Ubuntu WSLの既存root経路では/dev/kvmのread/write権限とsystemd/cgroup2/bwrap/setprivを確認した。このアクセス確認は、非root専用sandbox内のKVM open・ioctl・VM成功を証明しない。

## 固定imageとrootfs

固定tool image sha256:97e54b90c873d1c9296e76558f093c990472977fb9fc01df6cd6b5e9686c7763をDocker読取exportだけで取得した。97,830,400 bytes、archive SHA8180e9a5f861ef5c9e85f8956e2bcf3c69dc0b7568defa616d3fbb4a28c61cc5。

実際のIDはOCI indexである。index→一意のamd64/Linux manifest→config→8 ordered layer digest/diffIDを照合した。configへimage IDを置換していない。rootfs展開はdirfd/NOFOLLOW、bounded archive/layer/file/entries、lower-only whiteout、special file拒否でCreateNew準備した。5529最終records、allocated244,355,072 bytes、inventory SHA90ba44649ec98ee4dfbbf322468b5a5d6c94e76853cc206cdf5c07437c3775c1。27 synthetic tests成功はrootfs担当の実行報告、rootが再実行したものではない。

V21新seedはowner6e7a6da2e15aed4242b7ce980c627386f7e79dea000f4c32b9dbf0ceb6dfe8b1、cidata SHA7f6f8db74e05a1dfebccbb05e928c22c8cf2311ff85739bcb5d2be5578985839。source7/固定signed archive4/生成guest binding一致。guestは未boot。158 pure testsは担当のtool実行報告で保存ログはなく、独立再実行と扱わない。

## V21初回metadataとV22修正

V21は共有Dockerコンテナのnative実行を避け、Ubuntu rootによるsystemd owned cgroupとbwrap隔離、setprivでUID/GID1000・supplementary991・caps0・NNPへ降格する設計。metadataだけの4秒確認を独立レビューした。

候補01/02ではUTF-8の2パスが候補側で文字化けし、実行前レビューで差し戻した。03はsource SHA helperのstr/Path不一致でOUT作成前に失敗した。04は修正・独立承認後に単発実行したが、unitが直ちにexit1となりPID birth読み取りでFileNotFoundErrorになった。frontend7.953秒、foreign lifecycle events0。KVM ioctl/VM/guest/PG/product/normal/M02は実行していない。

V21結果はfailed_or_unknown、owned_cgroup_empty=false、cleanup identity unknownのまま保持した。実cleanup時の結果はsameownerのDescription/InvocationID付きfailed unit・MainPID0を記録した。後段のread-onlyではinactive・MainPID0・期待cgroup不存在だったが、InvocationIDが空でDescriptionもowner表示ではなく、同一ownershipを確認できない。accepted_cleanup=falseを維持し、元の失敗を成功へ昇格しない。早期failureでstream未保存があり根因は未確定。V21source1007/normal build artifacts664/NuGet54をCreateNew封印、さらにV21証拠68ファイルを保護した。

新V22は既存rootfsをread-only inputとして保持し、新prep/unit/OUTだけをCreateNewで使用する。identityが確定する前のunit終了はtyped failureにし、private0700/0600領域へbounded stdout/stderrをfinallyで保存する。所有identity不明時はunitを停止しない。終了後診断は成功gateへ加算しない。metadata限定でguestを拒否する。frontendは起動先V22 source pathとreview immutable SHAを明示結合する。23 direct pure testsと6 frontend testsをrootも実行し成功した。

V22候補01は起動先V21を残していたため実行前レビューで差し戻し、候補02でV22 exact path/SHA bindingを修正した。候補02の単発実行はWindows空きRAM2,455,076,864 bytesが診断下限4GiB未満だったため6.062秒で起動前停止した。runtime/unit/VMは一度も起動していない。foreign lifecycle events0、cleanup failures0。V21早期unit終了の実根因はまだ未確定である。

別のfresh V23 frontend（V22 metadata-only controllerをexact SHA結合して再利用）は独立承認済みで、WindowsOUT/owner/event guardを新規にする。現時点では未実行・未消費。最終再観測2026-10-11T11:18:57ZのWindows空きRAM3,422,560,256 bytesも4GiB未満のため起動を見送った。閾値変更、サービス停止、unit root降格の撤回はしていない。圧迫観測では1159 process中149件のbirthが取得不能で、全host帰属を合格にできない。

23 direct tests・6 V22 frontend tests・6 V23 frontend testsをrootが実行して成功した。新metadata controllerは失敗stream保存のコード検証までで、実nativeによる保存の証明は資源gate未成立のため未実施。

## 資源帰属とM02

Linux guest/outer cgroupの診断cutpointとWindows/共有WSLホスト全体は別scopeである。共有WSL boot・root・host resource ownership、全writer/flow、1秒RSS完全grid、normal Linux adapter実consumer、fault/quiet/AA/on-offは未証明。metadataのKVM確認が成功しても全帰属ではない。

selected guest入力の保守的予約はrootfs/export/OS/seed/native archive/native expanded/proofs/qcow2最大512MiB×2/artifact64MiBで1,971,658,008 bytes、2GiB余裕175,825,640 bytes。旧入力folder全体のコピーは含まない。今後の追加source/proposal/FS block overheadを別途算入する必要がある。容量台帳は実guest/全writer/quota受入ではない。

固定評価条件・閾値・署名済みnft/quota入力・既存nft/quota/census失敗は変更しない。全gate未成立につきM02 runs0。

V22/V23準備ソースもCreateNew封印済み。source1014、retained normal build artifacts664、NuGet54/missing0。これはbuildを再実行した証拠ではない。最終rootfs照合は5529全項目一致、V22 Linux prep children0で未起動を確認した。

## 保持確認・再開

最終比較で既存保護1494ファイルとV21保護68ファイルの変更/消失0、開始時ローカル4/i3 23 running IDs消失0。両HEAD fdf4297089a7c8f42112ea5640ba9393a57457b3、staged0を確認。製品code・承認済み計画・固定manifest・固定image IDは変更していない。規約は提供された共通指示とローカル正本AGENTS_20260909-1633.md、命名規約は既存ローカルキャッシュを使用した。

V21 consumed scopeを再使用しない。資源gate未成立のV22前段失敗を再使用せず、未消費の条件付き承認済みV23 frontendを使う。fresh Windows/Ubuntu/disk各4GiB、immutable13 hashes、全baseline lifecycleを確認できる時だけmetadata単発実行する。前段成功後に保存されたtypedstderr/隔離結果から実根因に対応するfreshscopeを設計する。VM/guestに進む場合も別exact reviewを必要とし、全gate成立時だけM02を開始する。
