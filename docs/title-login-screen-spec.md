# スタート画面・ログイン画面 仕様

最終確認: 2026-12-04（develop 6876b29f）

> 起動直後のスタート画面と、そこから進むログイン画面の成果物。
>
> 現行画面: Frost frontend。認証は C++ Auth / Gateway と通信する。

---

## 1. 目的とスコープ

- **ゴール**: これまで `Client` が Awake でインスペクタの `username` / `password` を使って
  勝手にログインしていたのをやめ、**プレイヤーがアカウントを選んで接続できる**ようにする。
- **スコープ**: スタート画面（はじめる／終了）、ログイン画面（ユーザー名・パスワード入力、
  ログイン・新規登録・戻る）、`Client` のセッション開始 API 化、失敗理由の画面表示。
- **スコープ外**: パスワード変更・再発行、キャラクター作成／選択、複数キャラクター、
  ログアウトしてログイン画面へ戻る導線、トークンの保存による自動再ログイン。

---

## 2. シーン構成

- スタート画面は `Assets/_Client/Scenes/StartScene.unity`、ログイン画面は
  `Assets/_Client/Scenes/LoginScene.unity` として**別々の専用シーン**にする。
- ビルド順は `StartScene` → `LoginScene` → ゲームシーン。ゲームシーンはビルド設定から
  この2シーンを除いた最初の有効シーンを使用するため、ゾーン名をコードへ固定しない。
- `StartScene` の「はじめる」は `LoginScene` をSingleロードする。
- `LoginScene` はゲームシーンをAdditiveロードし、そこに配置済みの `Client` で認証・Gateway接続を行う。
  ログイン成功時はゲームシーンをActiveにして `LoginScene` だけをアンロードする。「戻る」は
  `StartScene` をSingleロードし、背後のゲームシーンも破棄する。
- UIは Frost のUI Toolkit資産と `FrostFrontendPresenter` で構築する。StartScene / LoginScene の表示モードを分ける。
- ゲームシーンが初回シーンでなくなってもHUD・各クライアント機能が欠落しないよう、
  `ClientRuntimeFeatureInstaller` が `Client.Awake` から全機能を冪等に取り付ける。
- 現行実装は `unity/Assets/_Client/Scripts/FrostUI/Frontend/FrostFrontendPresenter.cs` と `FrostLoginViewModel.cs`。UI Toolkit の `TextField` を使い、username / password の maxLength を設定する。旧 uGUI Canvas の sortingOrder や `Keyboard.onTextInput` 前提の説明は適用しない。
- Enter はユーザー名欄からパスワード欄へ移動し、パスワード欄からログインする。N の新規登録ショートカットは文字入力欄にフォーカスがない場合だけ働く。Esc は戻る。

---

## 3. 入力規則

`ClientLoginFlow`（`unity/Assets/_Client/Scripts/System/ClientLoginFlow.cs`）は `MonoBehaviour` でない
プレーンな C# クラスとして、状態遷移・入力バッファ・検証だけを持つ
（`ClientMenuSettings` と同じ方針。EditMode テストでそのまま検証できる）。

| 項目 | 規則 | 備考 |
|------|------|------|
| ユーザー名 | 3〜32 文字 | `ClientLoginFlow` の検証定数 |
| ユーザー名の文字種 | 半角英数字と `_` `-` | クライアントは ASCII だけに絞る。C++ Auth の最終判定は別途行う |
| パスワード | 8 文字以上 | `ClientLoginFlow` の検証定数 |
| パスワードの上限 | 64 文字 | 入力欄の暴走を止めるためのクライアント側の上限。サーバー側の上限は未確認（C++ Auth と全リクエスト制限の照合が必要） |

最終判定はサーバーが持つが、往復する前に理由を出せるよう同じ規則を画面側にも持つ。
**AuthServer 側の値を変える場合は `ClientLoginFlow` の定数も揃えること。**

---

## 4. 操作

### スタート画面

| 操作 | 動作 |
|------|------|
| `↑` / `↓` / `Tab` | 選択の移動 |
| `Enter` / クリック | 決定（はじめる／終了） |

「終了」は `Application.Quit`（エディタ内ではプレイモードを終了）。「はじめる」は
`LoginScene` へシーン遷移する。

### ログイン画面

現行は TextField とボタンのフォーカス操作。下表の旧来の行選択・末尾削除方式は未確認（理由: FrostのTextFieldは従来の独自入力バッファと異なる）。

旧画面の行は上から **ユーザー名 / パスワード / ログイン / 新規登録 / 戻る**。

| 操作 | 動作 |
|------|------|
| `↑` / `↓` / `Tab` | 行の移動。入力欄の行を選ぶとその欄が入力先になる |
| 文字入力 | 選択中の入力欄へ入る（パスワードは `●` で伏せる） |
| `Backspace` | 入力欄の末尾を 1 文字消す |
| `Enter`（ユーザー名の行） | パスワードの行へ送る |
| `Enter`（パスワードの行 / ログイン） | ログインを実行する |
| `Enter`（新規登録） | アカウントを作成してからログインする |
| `Esc` / 戻る | `StartScene` へ戻る（パスワードは破棄し、加算ロードしたゲームシーンも破棄） |
| クリック | 入力欄はフォーカスのみ、ボタンは実行 |

応答待ちの間は**キーボードもクリックも受け付けない**（二重送信の防止）。
失敗するとログイン画面へ戻り、理由を画面下に赤字で出す。ユーザー名は残し、
入力先はパスワードへ移す（打ち直す可能性が高いのはパスワードのため）。

前回ログインしたユーザー名だけを `PlayerPrefs`（キー `Login.LastUsername`）へ保存する。
**パスワードとトークンは保存しない。**

---

## 5. セッション開始（Client）

`Client.StartSessionAsync(username, password, mode)` が、認証から
`SessionAcceptedPacket` の受信までを扱う。Frost frontend はこの API の結果を表示する。

1. `AuthClient.RegisterAsync`（新規登録のときだけ）
2. `AuthClient.LoginAsync` → `userId` / `authToken` を取得
3. Gateway へ UDP 接続し、`SessionHelloPacket` を送る（従来どおり）
4. `SessionAcceptedPacket` で成功、`SessionRejectedPacket` ・切断・10 秒のタイムアウトで失敗

`useDevToken` のときは 1〜2 を飛ばし、従来どおり `dev-token` で接続する。

### 自動ログイン（自動化・多重起動）

スタート画面を出すと、ビルド済みクライアントを並べて起動する運用
（`tools/control-panel`）で毎回手入力が要る。次のいずれかで従来どおりの自動ログインになる。

- 起動引数 `-autologin`（あわせて `-username <名前>` `-password <パスワード>` を指定できる）

`-autologin` のときは `StartScene` がゲームシーンへ直接遷移し、`Client.Awake` が引数の資格情報で
そのままログインする。ゲームシーンをエディタから直接再生する従来フローでは、シーン内の
`Client.skipTitleScreen` も引き続き利用できる。

### オフラインデバッグとの関係

`OfflineDebugPlayerBootstrap` の**自動**スポーンはスタート画面の表示中は待つ
（ログイン前に操作対象が湧くと画面の裏で動いてしまうため）。
サーバーを立てずに動かしたい場合は従来どおり `F8` を押す。`F8` はスタート画面を閉じてから
ゲームシーンへ遷移し、オフラインプレイヤーを出す。

---

## 6. 検証項目

1. `StartScene`から始まり、「はじめる」で`LoginScene`へ移る。ユーザー名の記憶があるときは入力先がパスワードから始まる。
2. 制御文字を捨て、ユーザー名 32 文字・パスワード 64 文字で入力が止まる。
3. 文字数不足・使用できない文字を送信前に弾き、理由を表示する。
4. 応答待ちの間は入力・画面遷移・再送信をすべて無視する。
5. 失敗するとログイン画面へ戻り、ユーザー名は残る。
6. 成功するとパスワードを捨てて画面を閉じる。
7. `HudStyle.SortingOrder` の値が重複しない（スタート画面の追加分を含む）。
8. ビルド設定の先頭2件がStartScene/LoginSceneで、各シーンのPresenterモードが一致する。

実装済みの自動テスト:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| 上記 1〜6 | `unity/Assets/Tests/EditMode/ClientLoginFlowTests.cs` | Unity EditMode |
| 上記 7 | `unity/Assets/Tests/EditMode/HudFoundationTests.cs` | Unity EditMode |

手動確認が要るもの（自動テスト対象外）:

- AuthServer 停止中にログインすると「AuthServer unreachable」が画面に出る。
- Gateway 停止中にログインすると 10 秒で「Gateway が応答しません」が出て、再試行できる。
- 新規登録で作成したアカウントでそのままゲームに入れる。

## 照合根拠と未確認

`FrostFrontendPresenter.cs` はゲームシーンを `WorldStreamingCatalog.LoadSceneAsync` で Additive ロードし、成功後に frontend をアンロードする。`server-cpp/auth/src/service.cpp` の登録・ログイン、`ClientLoginFlow.cs` の3〜32文字／8〜64文字のクライアント検証を照合した。`FrostFrontendTests.cs` が関連試験。

旧表の行単位の上下キー移動、赤字の色、10秒タイムアウト、自動ログインおよびF8の実機動作（未確認: Frost化後の起動から接続完了までの実行試験は未実施）。これらの検証項目は成功報告ではない。資格情報を起動引数へ直接載せる運用は本更新では実施していない。
