# 実Unity 2クライアント取引検証

2026-09-10、Unity 6000.3.16f1のWindowsクライアントを2プロセス起動し、通常Auth登録→別Gateway→Progress→PostgreSQLの経路で取引を実行した。バックエンド基点は58728fe0（通常進行の切替前）。クライアントは同じ取引実証に、このコミットの自動runner・入力修正を加えたもの。

## 結果

- Aがポーション2個、Bが30 Goldを提示し、両者が承諾した。
- 両クライアントのTradeClientStateがCompletedと正本資産を受けた場合だけPASSにした。
- Aは130 Gold・ポーション3個、Bは70 Gold・7個。合計200 Gold・10個を維持した。
- 自動表示した両クライアントの取引画面で、本人の正本資産に上記Goldと数量があることを目視した。
- 両PlayerログのException、Unauthenticated、`[TradeProofDemo] FAIL`は0件。D3D12のdebug info queue取得失敗は記録されているが、クライアント起動・取引・画面描画は完了した。
- 最終表示用ビルドは成功（BuildCli.BuildClient、2621 MB、ビルド処理24.21秒）。初回importを含む所要時間ではない。
- ランチャー終了時に今回のプロセスと使い捨てPostgreSQLを停止・削除した。

結果ディレクトリは `C:/Users/h2005/AppData/Local/Temp/seamless-trade-6136d2ed2cb44504b05019f1b5ccfb19`、ビルドログは `C:/Users/h2005/AppData/Local/Temp/trade-proof-demo-display-build.log`。一時ファイルは永続的な配布物ではない。

## 実試験で修正した問題

UDP接続成立だけを見てpollを始めると、Progressのsession登録前にReadOutboxが届き、GatewayがUnauthenticatedを返していた。TradeClientSystemの定期pollをSessionState.Connected後に制限した。SessionAccepted通知内の再接続結果照会は既存経路を維持した。

F8画面が旧Input APIを呼んでInput System専用設定で例外を出していたため、既存UIと同じKeyboard APIへ変更した。自動runnerは通常のタイトルUIから認証を開始しないため、認証成功後に既存Close処理を呼んで入力占有を解除する。自動実証では取引画面も明示的に開く。

## 検証境界

これは取引専用の実ネットワーク経路の確認であり、通常ゲーム、Zone戦闘、旧進行データ移行、手動取引の全操作、今回の実クライアントでの再接続障害試験を完了したものではない。F8キー注入では開閉を確認できず、手動F8の動作確認は未実施として残す。取引画面の資産表示は自動表示経路で確認した。描画のコントラスト改善は本検証に含めない。
