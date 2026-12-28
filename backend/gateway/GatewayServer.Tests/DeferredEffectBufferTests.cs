using GatewayServer;

namespace GatewayServer.Tests;

public sealed class DeferredEffectBufferTests
{
    private sealed record Effect(string Kind, CharacterClass Class = CharacterClass.Adventurer);

    [Fact]
    public void SuccessfulSave_AppliesDeferredChatAndClassPresenceInOriginalOrder()
    {
        var buffer = new DeferredEffectBuffer<Effect>();
        buffer.Add(new Effect("party-chat"));
        buffer.Add(new Effect("presence", CharacterClass.Mage));
        IReadOnlyList<Effect> captured = buffer.CaptureAndClear();
        buffer.Add(new Effect("next-transaction"));
        var applied = new List<Effect>();

        DeferredEffectBuffer<Effect>.ApplyAfterSave(captured, committed: true, applied.Add);

        Assert.Equal(["party-chat", "presence"], applied.Select(x => x.Kind));
        Assert.Equal(CharacterClass.Mage, applied[1].Class);
        Assert.DoesNotContain(applied, x => x.Kind == "next-transaction");
    }

    [Fact]
    public void FailedSave_DiscardsDeferredChatAndClassPresence()
    {
        var buffer = new DeferredEffectBuffer<Effect>();
        buffer.Add(new Effect("party-chat"));
        buffer.Add(new Effect("presence", CharacterClass.Warrior));
        IReadOnlyList<Effect> captured = buffer.CaptureAndClear();
        var applied = new List<Effect>();

        DeferredEffectBuffer<Effect>.ApplyAfterSave(captured, committed: false, applied.Add);

        Assert.Empty(applied);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TransactionScopedBuffer_CrossedInflightSavesNeverSendOrLoseAnotherUsersJournal(
        bool aCommits, bool bCommits)
    {
        var buffer = new UserScopedDeferredEffectBuffer<string>();
        // A1 is in flight. A2 commits in memory while B creates an independent job.
        buffer.Add("A", 101, "A1-response");
        IReadOnlyList<string> a1 = buffer.CaptureForTransactions("A", [101]);
        buffer.Add("A", 102, "A2-response");
        buffer.Add("B", 201, "B1-response");
        IReadOnlyList<string> b1 = buffer.CaptureForTransactions("B", [201]);
        var sent = new List<string>();

        // B must decide only B1; A2 remains untouched until A1 resolves.
        DeferredEffectBuffer<string>.ApplyAfterSave(b1, bCommits, sent.Add);
        Assert.DoesNotContain("A1-response", sent);
        Assert.DoesNotContain("A2-response", sent);
        Assert.Equal(bCommits ? ["B1-response"] : [], sent);

        DeferredEffectBuffer<string>.ApplyAfterSave(a1, aCommits, sent.Add);
        if (!aCommits)
            buffer.Discard("A", 101);

        IReadOnlyList<string> a2 = buffer.CaptureForTransactions("A", [102]);
        DeferredEffectBuffer<string>.ApplyAfterSave(a2, aCommits, sent.Add);

        Assert.Equal(
            new[]
            {
                bCommits ? "B1-response" : null,
                aCommits ? "A1-response" : null,
                aCommits ? "A2-response" : null,
            }.Where(static value => value != null),
            sent);
    }

    [Fact]
    public void TransactionScopedBuffer_DiscardsOnlyAbortedTransactionAndCapturesExactSaveJournal()
    {
        var buffer = new UserScopedDeferredEffectBuffer<string>();
        const long a1 = 101;
        const long a2 = 102;
        const long a3 = 103;
        buffer.Add("A", a1, "A1-response");
        buffer.Add("A", a2, "A2-response");
        buffer.Add("A", a3, "A3-response");

        // A3 throws after A2 has committed in memory: only A3 is discarded.
        buffer.Discard("A", a3);
        Assert.Equal(["A1-response"], buffer.CaptureForTransactions("A", [a1]));
        Assert.Equal(["A2-response"], buffer.CaptureForTransactions("A", [a2]));
        Assert.Empty(buffer.CaptureAll());
    }

    [Fact]
    public void NoDirtySave_FlushesDeferredEffects_WhileAbortDiscardsThem()
    {
        var applied = new List<string>();
        var buffer = new DeferredEffectBuffer<string>();
        buffer.Add("chat-with-no-progress-change");

        buffer.Flush(applied.Add);
        Assert.Equal(["chat-with-no-progress-change"], applied);

        buffer.Add("aborted-presence");
        buffer.Discard();
        buffer.Flush(applied.Add);
        Assert.Single(applied);
    }

    [Fact]
    public void CriticalPresence_IsAppliedBeforeSuccessPacketsAndBestEffortPublish()
    {
        var order = new List<string>();
        Effect[] effects = [new("chat"), new("presence", CharacterClass.Mage)];

        bool success = DeferredEffectBuffer<Effect>.TryApplyCriticalThen(
            effects,
            effect => effect.Kind == "presence",
            effect => { order.Add(effect.Kind); return true; },
            () => order.Add("success-packet"));

        Assert.True(success);
        Assert.Equal(["presence", "success-packet", "chat"], order);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CriticalPresenceFailure_DiscardsSuccessPacketsAndPublish_WithoutLeakingNextTransaction(bool throws)
    {
        var order = new List<string>();
        var observed = new List<string>();
        Effect[] effects = [new("chat"), new("presence")];

        bool success = DeferredEffectBuffer<Effect>.TryApplyCriticalThen(
            effects,
            effect => effect.Kind == "presence",
            effect => throws ? throw new IOException("redis unavailable") : false,
            () => order.Add("success-packet"),
            (effect, _) => observed.Add(effect.Kind));

        Assert.False(success);
        Assert.Empty(order);
        Assert.Equal(throws ? ["presence"] : [], observed);

        // 次 transaction の effect は独立して適用できる。
        Assert.True(DeferredEffectBuffer<Effect>.TryApplyCriticalThen(
            [new Effect("next-chat")],
            _ => false,
            effect => { order.Add(effect.Kind); return true; },
            () => order.Add("next-packet")));
        Assert.Equal(["next-packet", "next-chat"], order);
    }

    [Fact]
    public void BestEffortEffectException_IsContainedAndLaterEffectsContinue()
    {
        var applied = new List<string>();
        var errors = new List<string>();

        Assert.True(DeferredEffectBuffer<Effect>.TryApplyCriticalThen(
            [new Effect("bad-chat"), new Effect("party-notify")],
            _ => false,
            effect =>
            {
                if (effect.Kind == "bad-chat") throw new IOException("publish failed");
                applied.Add(effect.Kind);
                return true;
            },
            () => applied.Add("packet"),
            (effect, _) => errors.Add(effect.Kind)));

        Assert.Equal(["packet", "party-notify"], applied);
        Assert.Equal(["bad-chat"], errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdmissionPresenceFailure_CleansUpAndRejectsWithoutAccepting(bool throws)
    {
        var order = new List<string>();

        bool established = PresenceAdmissionBoundary.TryEstablish(
            () => throws ? throw new IOException("redis unavailable") : false,
            () => order.Add("ownership-released"),
            () => order.Add("rejected"));
        if (established) order.Add("accepted");

        Assert.False(established);
        Assert.Equal(["ownership-released", "rejected"], order);
        Assert.DoesNotContain("accepted", order);
    }

    [Fact]
    public void AdmissionPresence_IsEstablishedBeforeAccepted()
    {
        var order = new List<string>();

        bool established = PresenceAdmissionBoundary.TryEstablish(
            () => { order.Add("presence"); return true; },
            () => order.Add("cleanup"),
            () => order.Add("rejected"));
        if (established) order.Add("accepted");

        Assert.True(established);
        Assert.Equal(["presence", "accepted"], order);
    }

    [Fact]
    public void CompletionException_StillReleasesPendingSession()
    {
        bool pending = true;
        Exception? observed = null;

        CompletionBoundary.Run(
            () => throw new IOException("effect failed"),
            () => pending = false,
            ex => observed = ex);

        Assert.False(pending);
        Assert.IsType<IOException>(observed);
    }

    [Fact]
    public void DeferredPresence_RebuildsLatestValuesInsteadOfRestoringSaveStartSnapshot()
    {
        var identity = new DeferredPresenceIdentity("session-1", "gateway-a", 7);
        int health = 10;
        string zone = "old-zone";

        // 保存待ち中に VitalsReport / TransferReady が進めた値を模擬する。
        health = 83;
        zone = "new-zone";
        bool resolved = DeferredPresenceResolver.TryResolve(
            identity,
            _ => new PlayerPresence("user-1", "session-1", "gateway-a", 7, "manager-b", zone,
                health, 100, 40, 50, CharacterClass.Mage, DateTime.UtcNow.AddSeconds(30)),
            out PlayerPresence presence);

        Assert.True(resolved);
        Assert.Equal(83, presence.CurrentHealth);
        Assert.Equal("new-zone", presence.ZoneName);
        Assert.Equal(CharacterClass.Mage, presence.Class);
    }

    [Theory]
    [InlineData("other-session", "gateway-a", 7)]
    [InlineData("session-1", "gateway-b", 7)]
    [InlineData("session-1", "gateway-a", 8)]
    public void DeferredPresence_SkipsDisconnectedOrReownedSession(
        string currentSessionId, string currentGatewayId, long currentFence)
    {
        var identity = new DeferredPresenceIdentity("session-1", "gateway-a", 7);

        bool resolved = DeferredPresenceResolver.TryResolve(
            identity,
            _ => new PlayerPresence("user-1", currentSessionId, currentGatewayId, currentFence,
                "manager", "zone", 1, 1, 1, 1, CharacterClass.Adventurer, DateTime.UtcNow.AddSeconds(30)),
            out _);

        Assert.False(resolved);
    }

    [Fact]
    public void DeliveryBatch_PartialFailureRemainsUnmarkedAndCanRetry()
    {
        int attempts = 0;
        bool marked = false;

        bool delivered = DeliveryBatchBoundary.TryDeliver(["state", "member-1", "member-2"], _ => ++attempts != 2);
        if (delivered) marked = true;

        Assert.False(delivered);
        Assert.False(marked);
        Assert.Equal(3, attempts);
        Assert.True(DeliveryBatchBoundary.TryDeliver(["state", "member-1", "member-2"], _ => true));
    }

    [Fact]
    public void DeliveryBatch_AllPacketsSuccessfulAllowsReconcileMark()
    {
        bool marked = false;
        bool delivered = DeliveryBatchBoundary.TryDeliver(["state", "member"], _ => true);
        if (delivered) marked = true;

        Assert.True(delivered);
        Assert.True(marked);
    }
}
