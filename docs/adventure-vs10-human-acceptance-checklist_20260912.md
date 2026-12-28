# VS-10 人間用受入チェックシート

実施日: ____________________  担当: ____________________  レビュー担当: ____________________

build識別子/commit: ____________________  保存ストア: ____________________
Client/Gateway/Zone数: ____________________  画面サイズ・入力設定: ____________________
動画・JSON・log保存先（秘密を含めない）: ____________________

結果は各行に「未実施 / 合格 / 不合格 / 環境都合で実施不能」を記録する。未実施を合格にしない。

| ID | 専用新規ユーザー | 操作・観測 | 結果/証跡/問題 |
| --- | --- | --- | --- |
| M-01 | `m01` | NPC受注→slime2→ore3/fiber2→craft/equip→準備報告→guardian受注/撃破→最終報告。HUDの次目的、報酬各1回、次の予告を録画。 | |
| M-02 | `m02` | 同一enemy・同一攻撃で未装備/装備/Guardの被ダメージと防御表示を記録。着脱後に村↔草原、client終了/再ログイン後も再測定。HPが不自然に回復しないこと。 | |
| M-03a | `m03a` | 受注前に素材だけ採取し、受注後に不足分を通常操作で満たす。 | |
| M-03b | `m03b` | 受注前に素材→craft→equipし、受注後にkillだけ未達であること。`-Vs10M03` JSONを添付。 | |
| M-04 | `m04-*` | `-Vs10M04` aggregate JSONで、採取完了/craft/equip/準備報告/guardian撃破/最終報告の各 seed→同credential restore が24slot、quest/objective、Body、Level/EXPで一致することを確認。手操作では採取途中も追加確認。 | |
| M-05 | `m05-*` | `-Vs10M05` の JSON で armor解除→通常バッグ破棄→ore/fiber再採取→再craft/equip、guardian受注後のdead/pending→全快復帰を確認。続けて手操作で素材不足、24slot満杯、armor破棄から各理由表示と回復手段を確認。 | |
| M-06 | `m06-a`,`m06-b` | `-Vs10M06` の aggregate JSONでA最終報告、B未受注・固定Node採取・guardian spawn/despawn/約30秒再出現を確認。同一NPC/標識のA/B表示差は二画面録画で確認。 | |
| M-07a | `m07-baseline` | `-Vs10M07` aggregateの0ms/0% baselineを確認。JSONのPing samples/medianとaction key別accepted start/terminal、duplicate terminal=0、silent timeout=falseは機械判定として添付し、予兆の形/動作/音のみ動画で確認。 | |
| M-07b | `m07-100` | aggregateの片道50ms relay。同じJSON telemetryと、予兆の形/動作/音を確認。 | |
| M-07c | `m07-200` | aggregateの片道100ms relay。同上。 | |
| M-07d | `m07-loss` | aggregateのloss 1% relayでForwarded/Droppedを確認。action keyの二重終端/無言消失はJSONで、視認性と音は動画で確認。 | |
| M-08a | `m08-zone` | Village↔Grassland往復。Node操作、装備、進行、位置検証を確認。 | |
| M-08b | `m08-gateway` | `-Vs10M08` aggregateでphase 1/2の別Gateway ID/port、同credential復元、Village→Grassland→Village、snapshot一致を確認。session ownership/permit更新の見た目は動画で補足。 | |

## G3 初見プレイテスト（自動化不可）

参加者（3〜5人、開発者による誘導回数も記録）:

| 参加者 | 所要時間 | 30秒超停止 | 装備の意味を自分の言葉で説明 | 予兆への意図的対処 | 次に試したいこと | 支援回数/発言 |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | | | | | | |
| 2 | | | | | | |
| 3 | | | | | | |
| 4 | | | | | | |
| 5 | | | | | | |

質問: 「装備を作って何が変わりましたか」「守護者のどこを見て動きましたか」「続けるなら何をしたいですか」。
所要時間中央値12〜20分、停止・理解・対処の目標は `adventure-slice-validation_20260909.md` §6 に照らして判定する。
