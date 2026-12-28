/// <summary>Frost UI に表示する文字列を集める。画面ごとの文言は各タスクでここへ足す。</summary>
public static class FrostText
{
    /// <summary>スキル枠が空のときの表示。</summary>
    public const string SkillSlotEmpty = "未設定";

    /// <summary>装備中を示すバッジ。</summary>
    public const string EquippedBadge = "E";

    /// <summary>クールダウンの単位。</summary>
    public const string SecondsSuffix = "秒";

    /// <summary>タブを前へ切り替えるキーの表示。</summary>
    public const string TabPrevKey = "Q";

    /// <summary>タブを次へ切り替えるキーの表示。</summary>
    public const string TabNextKey = "E";

    // ---- タイトル・ログイン (F1) ----

    /// <summary>ゲーム名。</summary>
    public const string GameTitle = "Seamless MMO";

    /// <summary>タイトルの副題。</summary>
    public const string GameSubtitle = "境界のない世界へ";

    /// <summary>タイトルの開始ボタン。</summary>
    public const string TitleStart = "はじめる";

    /// <summary>タイトルの終了ボタン。</summary>
    public const string TitleQuit = "終了";

    /// <summary>ログイン面の見出し。</summary>
    public const string LoginHeading = "ログイン";

    /// <summary>ユーザー名欄の見出し。</summary>
    public const string LoginUsername = "ユーザー名";

    /// <summary>パスワード欄の見出し。</summary>
    public const string LoginPassword = "パスワード";

    /// <summary>ログインのキー表示。</summary>
    public const string LoginSubmitKey = "Enter";

    /// <summary>ログインの操作名。</summary>
    public const string LoginSubmit = "ログイン";

    /// <summary>新規登録のキー表示。</summary>
    public const string LoginRegisterKey = "N";

    /// <summary>新規登録の操作名。</summary>
    public const string LoginRegister = "新規登録";

    /// <summary>戻るのキー表示。</summary>
    public const string LoginBackKey = "Esc";

    /// <summary>戻るの操作名。</summary>
    public const string LoginBack = "戻る";

    /// <summary>接続中の案内。</summary>
    public const string LoginConnecting = "認証サーバーに接続中…";

    /// <summary>登録中の案内。</summary>
    public const string LoginRegistering = "アカウントを作成しています…";

    /// <summary>成功時の案内。</summary>
    public const string LoginConnected = "接続しました";

    /// <summary>失敗理由が空のときの文言。</summary>
    public const string LoginFailureFallback = "ログインに失敗しました。";

    /// <summary>ゲームシーンの読み込み待ちの案内。</summary>
    public const string LoginWorldLoading = "ワールドを読み込んでいます。少し待ってください。";

    /// <summary>ゲームシーンがビルド設定にないとき。</summary>
    public const string LoginNoGameplayScene = "ゲームシーンがビルド設定にありません。";

    /// <summary>ゲームシーンの読み込みに失敗したとき。</summary>
    public const string LoginGameplayLoadFailed = "ゲームシーンを読み込めませんでした。";

    /// <summary>ゲームシーンに Client がないとき。</summary>
    public const string LoginNoClient = "ゲームシーンに Client がありません。";

    /// <summary>セッション開始で例外が出たとき。</summary>
    public const string LoginSessionError = "ログイン処理でエラーが発生しました。";

    // ---- HUD: ステータス・スキル・パーティ (F2) ----

    /// <summary>レベルの接頭辞。</summary>
    public const string LevelPrefix = "Lv";

    /// <summary>EXP の説明。</summary>
    public const string ExpToNext = "次のLvまで";

    /// <summary>HP のラベル。</summary>
    public const string HpLabel = "HP";

    /// <summary>MP のラベル。</summary>
    public const string MpLabel = "MP";

    /// <summary>パーティのリーダー表示。</summary>
    public const string PartyLeader = "リーダー";

    /// <summary>招待の文言の後半。先頭にユーザー名を付ける。</summary>
    public const string PartyInviteSuffix = "からパーティ招待";

    /// <summary>招待を承諾するキー。</summary>
    public const string InviteAcceptKey = "Y";

    /// <summary>招待を承諾する操作名。</summary>
    public const string InviteAccept = "承諾";

    /// <summary>招待を辞退するキー。</summary>
    public const string InviteDeclineKey = "N";

    /// <summary>招待を辞退する操作名。</summary>
    public const string InviteDecline = "辞退";

    // ---- HUD: チャット (F3) ----

    /// <summary>周囲チャットチャンネル名。</summary>
    public const string ChatChannelSay = "周囲";

    /// <summary>パーティチャットチャンネル名。</summary>
    public const string ChatChannelParty = "パーティ";

    /// <summary>全体チャットチャンネル名。</summary>
    public const string ChatChannelGlobal = "全体";

    /// <summary>チャット表示フィルタの接頭辞。</summary>
    public const string ChatFilterPrefix = "表示: ";

    /// <summary>チャットフィルタ: すべて。</summary>
    public const string ChatFilterAll = "すべて";

    /// <summary>チャットフィルタ: チャット。</summary>
    public const string ChatFilterChat = "チャット";

    /// <summary>チャットフィルタ: ログ。</summary>
    public const string ChatFilterLog = "ログ";

    /// <summary>チャット履歴が空のときの表示。</summary>
    public const string ChatEmpty = "（まだ発言はありません）";

    /// <summary>システム発言の接頭辞。</summary>
    public const string ChatSystemPrefix = "[システム] ";

    /// <summary>活動ログの接頭辞。</summary>
    public const string ChatActivityPrefix = "[ログ] ";

    /// <summary>送信者名が空のときの既定名。</summary>
    public const string ChatDefaultSender = "冒険者";

    /// <summary>チャット入力欄の操作ヒント。</summary>
    public const string ChatInputHint = "Enter 送信 / Tab 切替 / Esc 閉じる";

    // ---- HUD: クエスト追跡・採取・通信診断 (F4) ----

    /// <summary>クエスト状態: 未受注。</summary>
    public const string QuestStatusAvailable = "未受注";

    /// <summary>クエスト状態: 進行中。</summary>
    public const string QuestStatusActive = "進行中";

    /// <summary>クエスト状態: 達成。</summary>
    public const string QuestStatusCompleted = "達成";

    /// <summary>クエスト状態: 報酬受取済。</summary>
    public const string QuestStatusClaimed = "報酬受取済";

    /// <summary>次の目的の接頭辞。</summary>
    public const string QuestNextPrefix = "次: ";

    /// <summary>目的地の接頭辞。</summary>
    public const string QuestDestinationPrefix = "目的地: ";

    /// <summary>通信診断: 未初期化。</summary>
    public const string DiagnosticsUninitialized = "接続: 未初期化\nPing: --";

    // ---- メニュー枠・キャラクター (F6) ----

    /// <summary>メニュータブ名（11項目）。</summary>
    public static readonly string[] MenuTabTitles =
    {
        "キャラクター",
        "バッグ",
        "クエスト",
        "パーティ",
        "フレンド",
        "ギルド",
        "スキルツリー",
        "スキル入替",
        "図鑑",
        "UI配置編集",
        "設定",
    };

    /// <summary>メニュー基本操作のキー案内。</summary>
    public const string MenuDefaultKeyHint = "[Q/E] タブ　[↑↓] 選択　[Enter] 決定　[Esc] 閉じる";

    /// <summary>キャラクターページのキー案内。</summary>
    public const string CharacterKeyHint = "[Q/E] タブ　[↑↓] スキル選択　[1-6] 枠割当　[F] 装備　[Esc] 閉じる";

    /// <summary>装備部位名。</summary>
    public const string EquipSlotWeapon = "武器";
    public const string EquipSlotHead = "頭";
    public const string EquipSlotBody = "胴";

    /// <summary>未装備の表示。</summary>
    public const string EquipNone = "未装備";

    /// <summary>アバター読み込み中のプレースホルダー。</summary>
    public const string AvatarLoading = "キャラクターを読み込み中…";

    /// <summary>アバター外観が無いときのプレースホルダー。</summary>
    public const string AvatarUnavailable = "プレビュー可能な外見がありません";

    /// <summary>未実装ページの一時案内。</summary>
    public const string PagePreparing = "このページは準備中です。";

    /// <summary>接続先が不明のときの表示。</summary>
    public const string DefaultServerLabel = "既定の接続先";

    // ---- バッグ・ショップ・合成 (F7) ----

    /// <summary>バッグページのキー案内。</summary>
    public const string BagKeyHint = "[Q/E] タブ　[←↑↓→] 選択　[F] 装備／使う　[Shift+クリック] 捨てる　[Esc] 閉じる";

    /// <summary>ショップ・合成画面のキー案内。</summary>
    public const string OverlayCloseHint = "[Esc] 閉じる";

    /// <summary>ショップ見出し。</summary>
    public const string ShopTitle = "ショップ";

    /// <summary>合成台見出し。</summary>
    public const string CraftingTitle = "合成台";

    /// <summary>バッグが空のときの案内。</summary>
    public const string BagEmpty = "この分類の所持品はありません";

    /// <summary>バッグで未選択のときの案内。</summary>
    public const string BagSelectPrompt = "アイテムを選んでください";

    /// <summary>バッグ主操作: 装備。</summary>
    public const string BagActionEquip = "装備";

    /// <summary>バッグ主操作: 使う。</summary>
    public const string BagActionUse = "使う";

    /// <summary>バッグ破棄案内。</summary>
    public const string BagDiscardHint = "Shift+クリック 捨てる";

    // ---- クエスト・パーティ・フレンド・ギルド・スキル・図鑑 (F8) ----

    /// <summary>クエストページのキー案内。</summary>
    public const string QuestKeyHint = "[Q/E] タブ　[←→] 絞込　[↑↓] 選択　[F] 受注／受取　[X] 放棄　[Esc] 閉じる";

    /// <summary>パーティページのキー案内。</summary>
    public const string PartyKeyHint = "[Q/E] タブ　[S] 切替　[↑↓] 選択　[F] 主操作　[X] 辞退／脱退　[R] 除名　[Esc] 閉じる";

    /// <summary>フレンドページのキー案内。</summary>
    public const string FriendKeyHint = "[Q/E] タブ　[S] 一覧切替　[↑↓] 選択　[F] 主操作　[X] 拒否／取消　[R] 更新　[Esc] 閉じる";

    /// <summary>ギルドページのキー案内。</summary>
    public const string GuildKeyHint = "[Q/E] タブ　[S] 切替　[↑↓] 選択　[F] 主操作　[X] 辞退／脱退　[R] 除名　[Esc] 閉じる";

    /// <summary>スキルツリーページのキー案内。</summary>
    public const string SkillTreeKeyHint = "[Q/E] タブ　[↑↓] 選択　[F/Enter] 開放　[Esc] 閉じる";

    /// <summary>スキル入替ページのキー案内。</summary>
    public const string SkillLoadoutKeyHint = "[Q/E] タブ　[↑↓] 選択　[1-6] 割当　[Shift+1-6] 解除　[Esc] 閉じる";

    /// <summary>図鑑ページのキー案内。</summary>
    public const string CompendiumKeyHint = "[Q/E] タブ　[Esc] 閉じる";

    // ---- 設定・UI配置編集・確認ダイアログ (F9) ----

    /// <summary>設定ページのキー案内。</summary>
    public const string SettingsKeyHint = "[Q/E] タブ　[PgUp/Dn] 分類　[↑↓] 選択　[←→] 変更　[F] 保存　[X] 戻す　[Esc] 閉じる";

    /// <summary>UI配置編集ページのキー案内。</summary>
    public const string HudLayoutKeyHint = "[Q/E] タブ　[ドラッグ/矢印] 移動　[F] 適用　[X] 取消　[R] 初期位置　[Esc] 閉じる";

    /// <summary>未保存変更の確認見出し。</summary>
    public const string ConfirmUnsavedTitle = "未保存の変更があります";

    /// <summary>未保存変更の確認本文。</summary>
    public const string ConfirmUnsavedBody = "変更を保存してから移動しますか？";

    /// <summary>保存して続行のラベル。</summary>
    public const string ConfirmSaveAndContinue = "保存して続行";

    /// <summary>破棄して続行のラベル。</summary>
    public const string ConfirmDiscardAndContinue = "破棄して続行";

    /// <summary>キャンセルのラベル。</summary>
    public const string ConfirmCancel = "キャンセル";

    /// <summary>初期設定復元の確認見出し。</summary>
    public const string ConfirmRestoreDefaultsTitle = "初期設定へ戻しますか？";

    /// <summary>初期設定復元の確認本文。</summary>
    public const string ConfirmRestoreDefaultsBody = "すべての設定を初期値に戻します。確定するには保存を押してください。";

    /// <summary>ゲーム終了の確認見出し。</summary>
    public const string ConfirmQuitTitle = "ゲームを終了しますか？";

    /// <summary>ゲーム終了の確認本文。</summary>
    public const string ConfirmQuitBody = "アプリケーションを終了します。";

    /// <summary>確認ダイアログのキー案内。</summary>
    public const string ConfirmKeyHint = "[Enter] 決定　[Esc] キャンセル";

    /// <summary>未保存確認ダイアログのキー案内。</summary>
    public const string ConfirmUnsavedKeyHint = "[Enter] 保存　[X] 破棄　[Esc] キャンセル";
}
