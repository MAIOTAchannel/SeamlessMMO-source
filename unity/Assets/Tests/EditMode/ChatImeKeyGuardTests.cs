using NUnit.Framework;

/// <summary>
/// 変換確定の Enter を送信と取り違えないことの検証。
///
/// Input System のキー状態は IME とは独立に更新されるため、変換確定の Enter も
/// <c>enterKey.wasPressedThisFrame</c> として届く。一方、確定した文字が
/// 未確定文字列の終了通知と同じフレームに来るとは限らない。ここを取りこぼすと、
/// 確定文字がまだ届いていない状態で空文字を送信して入力欄が閉じ、
/// **チャットで日本語が 1 文字も入らない**。
/// </summary>
[TestFixture]
public class ChatImeKeyGuardTests
{
    /// <summary>変換中は Enter も Esc も IME のものなので、チャット側では一切拾わない。</summary>
    [Test]
    public void ConsumeCommandKeysThisUpdate_WhileComposing_ConsumesKeys()
    {
        var guard = new ChatImeKeyGuard();
        guard.NotifyCompositionChanged(hasPendingComposition: true);

        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: true, hasCommandKey: true),
            Is.True);
    }

    /// <summary>
    /// 確定文字が未確定文字列の終了通知より後のフレームに届く IME でも、
    /// 確定の Enter を送信として扱わないこと。
    /// </summary>
    [Test]
    public void ConsumeKeysThisUpdate_WhenTextArrivesLater_ConsumesTheCommitEnter()
    {
        var guard = new ChatImeKeyGuard();

        // 変換中のフレーム。
        guard.NotifyCompositionChanged(hasPendingComposition: true);
        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: true, hasCommandKey: true),
            Is.True);

        // 確定フレーム。未確定文字列は空になるが、確定文字はまだ届いていない。
        guard.NotifyCompositionChanged(hasPendingComposition: false);
        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.True,
            "変換確定の Enter は送信として扱わない。");
    }

    /// <summary>未確定文字列の終了通知を送ってこない IME でも、確定文字の到着で猶予を張ること。</summary>
    [Test]
    public void ConsumeKeysThisUpdate_WhenOnlyTextArrives_ConsumesTheCommitEnter()
    {
        var guard = new ChatImeKeyGuard();
        guard.NotifyTextCommitted(hadPendingComposition: true);

        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.True);
    }

    /// <summary>
    /// 猶予は 1 Update で降ろすこと。降ろさないと、確定のあとに押した「送信の Enter」まで消える。
    /// </summary>
    [Test]
    public void ConsumeCommandKeysThisUpdate_ReleasesTheGuardAfterOneUpdate()
    {
        var guard = new ChatImeKeyGuard();
        guard.NotifyCompositionChanged(hasPendingComposition: true);
        guard.NotifyCompositionChanged(hasPendingComposition: false);

        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.True);
        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.False,
            "確定の次に押した Enter は送信として扱う。");
    }

    /// <summary>IME を使わない半角入力では、確定文字が届いても Enter がそのまま送信になること。</summary>
    [Test]
    public void ConsumeCommandKeysThisUpdate_WithAsciiTyping_LeavesKeysAlone()
    {
        var guard = new ChatImeKeyGuard();
        guard.NotifyTextCommitted(hadPendingComposition: false);

        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.False);
    }

    /// <summary>
    /// 通常の未確定文字列の更新は、確定・取消ではない。ここで猶予を張ると、
    /// 入力開始直後の送信操作まで不必要に吸収する。
    /// </summary>
    [Test]
    public void NotifyCompositionChanged_WithPendingText_DoesNotArmCommitGuard()
    {
        var guard = new ChatImeKeyGuard();

        guard.NotifyCompositionChanged(hasPendingComposition: true);

        Assert.That(guard.IsCommitPending, Is.False);
    }

    /// <summary>
    /// コマンドキーのない Update はチャット側のキー処理としては消費しない。
    /// マウスで候補を確定した後の Enter は、その次の Update で送信に使える。
    /// </summary>
    [Test]
    public void ConsumeCommandKeysThisUpdate_WithoutACommandKey_DoesNotSwallowTheNextSendEnter()
    {
        var guard = new ChatImeKeyGuard();
        guard.NotifyCompositionChanged(hasPendingComposition: true);
        guard.NotifyCompositionChanged(hasPendingComposition: false);

        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: false),
            Is.False,
            "キーのない Update を IME のコマンド入力として扱わない。");
        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.False,
            "確定後に押す Enter は送信に使える。");
    }

    /// <summary>入力欄を開き直したら、前回の確定の猶予は持ち越さないこと。</summary>
    [Test]
    public void Reset_DropsThePendingGuard()
    {
        var guard = new ChatImeKeyGuard();
        guard.NotifyCompositionChanged(hasPendingComposition: true);
        guard.Reset();

        Assert.That(guard.IsCommitPending, Is.False);
        Assert.That(
            guard.ConsumeCommandKeysThisUpdate(hasPendingComposition: false, hasCommandKey: true),
            Is.False);
    }
}
