using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// チャットの検証・整形・連投制限（docs/chat-system-spec.md 第 4 章）を固定するテスト。
/// 宛先の決定は Gateway 側の配線なので、ここでは入力の受理可否と整形結果だけを見る。
/// </summary>
public class ChatServiceTests
{
    private static readonly DateTime Now = new(2026, 8, 2, 12, 0, 0, DateTimeKind.Utc);
    private const string User = "a";

    private static ChatSendResult Send(
        ChatService service,
        string text,
        out string sanitized,
        ChatChannel channel = ChatChannel.Say,
        bool hasParty = true,
        DateTime? at = null)
    {
        return service.TrySend(User, channel, text, hasParty, at ?? Now, out sanitized);
    }

    // -------------------------------------------------------------------------
    // 整形
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t  \r")]
    public void EmptyMessages_AreDropped(string text)
    {
        var service = new ChatService();

        Assert.Equal(ChatSendResult.Empty, Send(service, text, out string sanitized));
        Assert.Equal(string.Empty, sanitized);
    }

    [Fact]
    public void Sanitize_ReplacesLineBreaksWithSpacesAndTrims()
    {
        Assert.Equal("hello world", ChatService.Sanitize("  hello\nworld  "));
        Assert.Equal("a b", ChatService.Sanitize("a\tb"));
    }

    [Fact]
    public void Sanitize_RemovesControlCharacters()
    {
        // 改行・タブ以外の制御文字は表示崩れとログ汚染の原因にしかならないので落とす。
        // ソースへ生の制御文字を混ぜないよう、C# 側で char を組み立てて渡す。
        Assert.Equal("ab", ChatService.Sanitize("a" + (char)0x01 + "b"));
        Assert.Equal("ab", ChatService.Sanitize("a" + (char)0x1F + "b"));
        Assert.Equal("ab", ChatService.Sanitize("a" + (char)0x7F + "b"));
    }

    [Fact]
    public void Sanitize_TruncatesToTheMaximumLength()
    {
        string text = new('x', ChatService.MaxTextLength + 50);

        string sanitized = ChatService.Sanitize(text);

        Assert.Equal(ChatService.MaxTextLength, sanitized.Length);
    }

    [Fact]
    public void OverlongMessages_AreTruncatedRatherThanRejected()
    {
        var service = new ChatService();
        string text = new('あ', ChatService.MaxTextLength + 1);

        Assert.Equal(ChatSendResult.Accepted, Send(service, text, out string sanitized));
        Assert.Equal(ChatService.MaxTextLength, sanitized.Length);
    }

    // -------------------------------------------------------------------------
    // チャンネル
    // -------------------------------------------------------------------------

    [Fact]
    public void PartyChannel_RequiresAParty()
    {
        var service = new ChatService();

        Assert.Equal(
            ChatSendResult.NoParty,
            Send(service, "やあ", out _, ChatChannel.Party, hasParty: false));
    }

    [Fact]
    public void PartyChannel_IsAcceptedWithAParty()
    {
        var service = new ChatService();

        Assert.Equal(
            ChatSendResult.Accepted,
            Send(service, "やあ", out _, ChatChannel.Party, hasParty: true));
    }

    [Fact]
    public void GuildChannel_RequiresMembershipAndRejectedAttemptsDoNotConsumeRateLimit()
    {
        var service = new ChatService();

        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(
                ChatSendResult.NoGuild,
                service.TrySend(
                    User, ChatChannel.Guild, "hello", hasParty: false, hasGuild: false, Now, out _));
        }
        Assert.NotEqual(string.Empty, ChatService.DescribeFailure(ChatSendResult.NoGuild));

        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
        {
            Assert.Equal(
                ChatSendResult.Accepted,
                service.TrySend(
                    User, ChatChannel.Guild, $"m{i}", hasParty: false, hasGuild: true, Now, out _));
        }
        Assert.Equal(
            ChatSendResult.RateLimited,
            service.TrySend(
                User, ChatChannel.Guild, "over", hasParty: false, hasGuild: true, Now, out _));
    }

    [Fact]
    public void FailedSends_HaveAUserFacingReasonExceptForEmptyInput()
    {
        Assert.NotEqual(string.Empty, ChatService.DescribeFailure(ChatSendResult.RateLimited));
        Assert.NotEqual(string.Empty, ChatService.DescribeFailure(ChatSendResult.NoParty));
        Assert.NotEqual(string.Empty, ChatService.DescribeFailure(ChatSendResult.NoGuild));

        // 空送信は本人にも何も返さない（入力ミスで画面が埋まるのを避ける）。
        Assert.Equal(string.Empty, ChatService.DescribeFailure(ChatSendResult.Empty));
        Assert.Equal(string.Empty, ChatService.DescribeFailure(ChatSendResult.Accepted));
    }

    // -------------------------------------------------------------------------
    // 連投制限
    // -------------------------------------------------------------------------

    [Fact]
    public void RateLimit_AllowsTheConfiguredBurstThenBlocks()
    {
        var service = new ChatService();

        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
            Assert.Equal(ChatSendResult.Accepted, Send(service, $"m{i}", out _));

        Assert.Equal(ChatSendResult.RateLimited, Send(service, "over", out _));
    }

    [Fact]
    public void DefaultStore_PreservesTheExistingWindowBoundaryBehavior()
    {
        var service = new ChatService();

        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
            Assert.Equal(ChatSendResult.Accepted, Send(service, $"m{i}", out _));

        Assert.Equal(ChatSendResult.RateLimited, Send(service, "over", out _));
        Assert.Equal(
            ChatSendResult.Accepted,
            Send(service, "at-boundary", out _, at: Now + ChatService.RateLimitWindow));
    }

    [Fact]
    public void InjectedStore_ReceivesRateLimitChecksWithoutRequiringDisconnectCleanup()
    {
        var store = new RecordingChatRateLimitStore { ConsumeResult = false };
        var service = new ChatService(store);

        ChatSendResult result = Send(service, "hello", out _);
        service.Forget(User);

        Assert.Equal(ChatSendResult.RateLimited, result);
        Assert.Equal(User, store.ConsumedUserId);
        Assert.Equal(Now, store.ConsumedAtUtc);
        Assert.Equal(ChatService.RateLimitWindow, store.Window);
        Assert.Equal(ChatService.MaxMessagesPerWindow, store.MaxMessages);
    }

    [Fact]
    public void RateLimit_RecoversAfterTheWindowPasses()
    {
        var service = new ChatService();
        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
            Send(service, $"m{i}", out _);

        DateTime later = Now + ChatService.RateLimitWindow + TimeSpan.FromMilliseconds(1);

        Assert.Equal(ChatSendResult.Accepted, Send(service, "again", out _, at: later));
    }

    [Fact]
    public void RateLimit_IsNotConsumedByEmptyMessages()
    {
        var service = new ChatService();

        for (int i = 0; i < 10; i++)
            Send(service, "   ", out _);

        // 空送信で枠を潰されていないこと。
        Assert.Equal(ChatSendResult.Accepted, Send(service, "hello", out _));
    }

    [Fact]
    public void RateLimit_IsNotConsumedWhenThePartyCheckFails()
    {
        var service = new ChatService();

        for (int i = 0; i < 10; i++)
            Send(service, "hi", out _, ChatChannel.Party, hasParty: false);

        Assert.Equal(ChatSendResult.Accepted, Send(service, "hello", out _));
    }

    [Fact]
    public void RateLimit_IsTrackedPerUser()
    {
        var service = new ChatService();
        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
            service.TrySend("a", ChatChannel.Say, $"m{i}", true, Now, out _);

        Assert.Equal(
            ChatSendResult.Accepted,
            service.TrySend("b", ChatChannel.Say, "hello", true, Now, out _));
    }

    /// <summary>
    /// 切断時に連投記録を破棄することを確認します。辞書が接続のたびに肥大するのを防ぐための掃除で、
    /// 副作用として再接続直後は制限が一度リセットされる（既知の割り切り）。
    /// </summary>
    [Fact]
    public void Forget_ClearsTheRecordSoTheDictionaryDoesNotGrowUnbounded()
    {
        var service = new ChatService();
        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
            Send(service, $"m{i}", out _);
        Assert.Equal(ChatSendResult.RateLimited, Send(service, "over", out _));

        service.Forget(User);

        // 記録が消えるため直後は再び送れる。悪用の余地は小さいと判断してこの挙動を許容している。
        Assert.Equal(ChatSendResult.Accepted, Send(service, "after-reconnect", out _));
    }

    private sealed class RecordingChatRateLimitStore : IChatRateLimitStore
    {
        public bool ConsumeResult { get; init; }
        public string? ConsumedUserId { get; private set; }
        public DateTime ConsumedAtUtc { get; private set; }
        public TimeSpan Window { get; private set; }
        public int MaxMessages { get; private set; }

        public bool TryConsume(string userId, DateTime nowUtc, TimeSpan window, int maxMessages)
        {
            ConsumedUserId = userId;
            ConsumedAtUtc = nowUtc;
            Window = window;
            MaxMessages = maxMessages;
            return ConsumeResult;
        }
    }
}
