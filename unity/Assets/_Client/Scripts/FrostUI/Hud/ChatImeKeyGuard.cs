/// <summary>
/// IME が使い切ったキー入力を、チャット側で二重に解釈しないための番人。
///
/// Windows の IME は変換確定に Enter を使うが、Input System のキー状態は IME とは
/// 独立に更新されるため、確定の Enter も <c>enterKey.wasPressedThisFrame</c> として届く。
/// 一方、確定した文字（<see cref="UnityEngine.InputSystem.Keyboard.onTextInput"/>）が
/// 未確定文字列の終了通知と**同じフレームに来るとは限らない**。
///
/// そのため「未確定文字列が空になった＝確定した」だけを頼りに Enter を送信として扱うと、
/// 確定文字がまだ届いていない状態で空文字を送信し、入力欄ごと閉じて日本語が 1 文字も
/// 入らない。ここで確定・取消の Update 分だけ Enter・Esc・Tab・Backspace を握りつぶし、
/// 送信は「確定のあとにもう一度押した Enter」で行わせる。
/// </summary>
public sealed class ChatImeKeyGuard
{
    /// <summary>確定・取消を起こした Update のコマンドキーを IME のものとみなすか。</summary>
    private bool _commitPending;

    /// <summary>直前の IME 通知で未確定文字列があったか。</summary>
    private bool _hadComposition;

    /// <summary>確定直後の猶予が残っているか。テストと表示の確認用。</summary>
    public bool IsCommitPending => _commitPending;

    /// <summary>
    /// 未確定文字列が更新されたことを伝えます。
    /// 通常の変換更新では猶予を立てず、未確定ありから空文字への遷移だけを
    /// 確定・取消として扱います。空文字の通知そのものが無い IME は
    /// <see cref="NotifyTextCommitted"/> で補います。
    /// </summary>
    /// <param name="hasPendingComposition">更新後に未確定文字列が残っている場合は <c>true</c>。</param>
    public void NotifyCompositionChanged(bool hasPendingComposition)
    {
        if (_hadComposition && !hasPendingComposition)
            _commitPending = true;

        _hadComposition = hasPendingComposition;
    }

    /// <summary>
    /// 確定した文字が届いたことを伝えます。
    /// </summary>
    /// <param name="hadPendingComposition">
    /// その文字が届いた時点で未確定文字列が残っていた場合は <c>true</c>。
    /// 未確定文字列の終了通知を送ってこない IME でも確定を検出できるようにするための手掛かり。
    /// </param>
    public void NotifyTextCommitted(bool hadPendingComposition)
    {
        if (hadPendingComposition)
        {
            _commitPending = true;
            _hadComposition = false;
        }
    }

    /// <summary>
    /// この Update で Enter・Esc・Tab・Backspace を IME が使い切ったかを返します。
    /// キーがない Update は IME のキー処理としては消費せず、完了・取消の猶予だけを失効させます。
    /// </summary>
    /// <param name="hasPendingComposition">未確定文字列が残っている場合は <c>true</c>。</param>
    /// <param name="hasCommandKey">Enter・Esc・Tab・Backspace のいずれかが押された場合は <c>true</c>。</param>
    /// <returns>キー入力を無視すべき場合は <c>true</c>。</returns>
    public bool ConsumeCommandKeysThisUpdate(bool hasPendingComposition, bool hasCommandKey)
    {
        if (!hasCommandKey)
        {
            // 候補をマウスで確定した場合など、確定・取消とコマンドキーが別 Update に
            // なることがある。この場合は次に押す Enter を送信に使えるようにする。
            _commitPending = false;
            return false;
        }

        bool consumed = hasPendingComposition || _commitPending;

        // 完了・取消のコマンドキーだけを抑止し、以後の Enter は送信に使う。
        _commitPending = false;
        return consumed;
    }

    /// <summary>入力欄の開閉に合わせて猶予を捨てます。</summary>
    public void Reset()
    {
        _commitPending = false;
        _hadComposition = false;
    }
}
