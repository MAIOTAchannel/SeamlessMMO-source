# Day/Night (StarterTown opt-in)

`DayNightController` は StarterTown のローカル視覚表現だけを更新します。ネットワーク時刻、サーバー状態、ゲームプレイには接続しません。

## 導入

1. クライアントの `Assets/_Client/Scenes/StarterTown/StarterTown.unity` を開きます。
2. `SeamlessMMO/Environment/Install StarterTown Day Night` を実行します。
3. シーンを確認してから通常どおり保存します。インストーラーはシーンを自動保存しません。

インストーラーは `DayNight` root、子の `Moon` directional light、専用 `DayNightSky.mat` を作成し、既存の `Morning_Sun` と `Soft_Sky_Bounce` を参照します。既存の `Sunny_Cumulus_Sky.mat` の `_CloudTex` があれば専用マテリアルへ参照として再利用します。

## 時刻とプレビュー

既定は現実の 60 分でゲーム内 24 時間です。実行中は 2026-01-01T00:00:00Z を固定 epoch とした UTC の剰余で時刻を求めるため、シーンを再読み込みしても連続します。これは端末間でおおむね揃う視覚時刻であり、権威時刻や同期機構ではありません。

編集時の Preview は既定で無効です。Inspector の `Preview Hour`、`Apply Preview`、`Stop Preview` を使えます。保存前にはプレビューが停止され、RenderSettings と各 Light の開始時状態へ戻ります。

## 削除

Preview を停止し、`DayNight` root を Undo または通常のシーン編集で削除して保存します。実行中の sky material は clone で、共有 sky material は変更しません。ほかのシーンで使っていなければ、このフォルダの `DayNightSky.mat` も削除できます。
