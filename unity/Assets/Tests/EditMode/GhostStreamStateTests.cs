using NUnit.Framework;

[TestFixture]
public class GhostStreamStateTests
{
    [Test]
    public void SameSequenceIsHeartbeatAndOlderSequenceIsRejected()
    {
        var state = new GhostStreamState();

        Assert.AreEqual(GhostUpdateDecision.Apply, Update(state, streamSequence: 10));
        Assert.AreEqual(GhostUpdateDecision.Heartbeat, Update(state, streamSequence: 10));
        Assert.AreEqual(GhostUpdateDecision.Reject, Update(state, streamSequence: 9));
        Assert.AreEqual(GhostUpdateDecision.Apply, Update(state, streamSequence: 11));
    }

    [Test]
    public void RemoveRequiresExactIdentityGenerationAndNonStaleSequence()
    {
        var state = new GhostStreamState();
        Assert.AreEqual(GhostUpdateDecision.Apply, Update(state, streamSequence: 10));

        Assert.IsFalse(state.AcceptRemove(42, 2, "other", 1, 100, 11));
        Assert.IsFalse(state.AcceptRemove(42, 2, "manager", 2, 100, 11));
        Assert.IsFalse(state.AcceptRemove(42, 2, "manager", 1, 101, 11));
        Assert.IsFalse(state.AcceptRemove(42, 2, "manager", 1, 100, 9));
        Assert.IsTrue(state.AcceptRemove(42, 2, "manager", 1, 100, 10));
    }

    [Test]
    public void TombstoneRejectsLateUpdatesAndNewStreamGenerationAllowsIdReuse()
    {
        var state = new GhostStreamState();
        Assert.AreEqual(GhostUpdateDecision.Apply, Update(state, streamSequence: 10));
        Assert.IsTrue(state.AcceptRemove(42, 2, "manager", 1, 100, 11));

        Assert.AreEqual(GhostUpdateDecision.Reject, Update(state, streamSequence: 12));
        Assert.AreEqual(
            GhostUpdateDecision.Replace,
            Update(state, streamGeneration: 101, streamSequence: 1));
    }

    [Test]
    public void RetiredSourceCannotReturnAfterNewSourceIdentity()
    {
        var state = new GhostStreamState();
        Assert.AreEqual(GhostUpdateDecision.Apply, Update(state, entityId: 42));
        Assert.AreEqual(
            GhostUpdateDecision.Apply,
            Update(state, entityId: 43, managerId: "replacement", sourceGeneration: 2));

        Assert.AreEqual(GhostUpdateDecision.Reject, Update(state, entityId: 44));
    }

    [Test]
    public void NewManagerIdentityDoesNotDependOnClockAndRetiredIdCannotChangeGeneration()
    {
        var state = new GhostStreamState();
        Assert.AreEqual(
            GhostUpdateDecision.Apply,
            Update(state, entityId: 42, managerId: "old", sourceGeneration: 1000));
        Assert.AreEqual(
            GhostUpdateDecision.Apply,
            Update(state, entityId: 43, managerId: "new", sourceGeneration: 1));

        Assert.AreEqual(
            GhostUpdateDecision.Reject,
            Update(state, entityId: 44, managerId: "old", sourceGeneration: 2000));
    }

    [Test]
    public void UnsignedCountersAcceptWrapBoundary()
    {
        var generationState = new GhostStreamState();
        Assert.AreEqual(
            GhostUpdateDecision.Apply,
            Update(generationState, streamGeneration: ulong.MaxValue, streamSequence: 1));
        Assert.AreEqual(
            GhostUpdateDecision.Replace,
            Update(generationState, streamGeneration: 0, streamSequence: 1));

        var sequenceState = new GhostStreamState();
        Assert.AreEqual(
            GhostUpdateDecision.Apply,
            Update(sequenceState, streamGeneration: 10, streamSequence: ulong.MaxValue));
        Assert.AreEqual(
            GhostUpdateDecision.Apply,
            Update(sequenceState, streamGeneration: 10, streamSequence: 0));
    }

    [Test]
    public void SameEntityIdWithDifferentObjectStartsNewLifecycleGeneration()
    {
        var owned = new GhostOwnedStreamState(100);
        var firstObject = new object();
        var replacementObject = new object();

        GhostStreamVersion first = owned.NextUpdate(42, firstObject);
        GhostStreamVersion continued = owned.NextUpdate(42, firstObject);
        GhostStreamVersion replacement = owned.NextUpdate(42, replacementObject);

        Assert.AreEqual(first.Generation, continued.Generation);
        Assert.AreEqual(2UL, continued.Sequence);
        Assert.IsTrue(GhostStreamState.IsNewerCounter(replacement.Generation, continued.Generation));
        Assert.AreEqual(1UL, replacement.Sequence);
    }

    private static GhostUpdateDecision Update(
        GhostStreamState state,
        int entityId = 42,
        string managerId = "manager",
        long sourceGeneration = 1,
        ulong streamGeneration = 100,
        ulong streamSequence = 1)
    {
        return state.AcceptUpdate(
            entityId,
            2,
            managerId,
            sourceGeneration,
            streamGeneration,
            streamSequence);
    }
}
