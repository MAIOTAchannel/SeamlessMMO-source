using NUnit.Framework;

[TestFixture]
public sealed class ClientFriendStateTests
{
    [Test]
    public void Snapshot_CommitsOnlyAfterCompleteMatchingEnd()
    {
        ClientFriendState state = Active();
        Assert.IsTrue(state.ApplySnapshotBegin(1, SnapshotBegin(1, 8, 1, 1, 0)));
        Assert.IsTrue(state.ApplySnapshotEntry(1, Entry(1, 8, 0, 0, "friend", "Friends", "", 3, true)));
        Assert.IsFalse(state.ApplySnapshotEnd(1, SnapshotEnd(1, 8, 1, 1, 0)));
        Assert.IsFalse(state.HasCompleteSnapshot);
        Assert.AreEqual(0, state.Friends.Count);

        Assert.IsTrue(state.ApplySnapshotBegin(1, SnapshotBegin(2, 8, 1, 1, 0)));
        Assert.IsTrue(state.ApplySnapshotEntry(1, Entry(2, 8, 0, 0, "friend", "Friends", "", 3, true)));
        Assert.IsTrue(state.ApplySnapshotEntry(1, Entry(2, 8, 1, 0, "requester", "Pending", "requester", 4, false)));
        Assert.IsTrue(state.ApplySnapshotEnd(1, SnapshotEnd(2, 8, 1, 1, 0)));
        Assert.IsTrue(state.HasCompleteSnapshot);
        Assert.AreEqual("friend", state.Friends[0].UserId);
        Assert.AreEqual("requester", state.Incoming[0].UserId);
    }

    [Test]
    public void CandidateBatch_UsesSharedSequenceAndRejectsOldEpoch()
    {
        ClientFriendState state = Active();
        Assert.IsFalse(state.ApplyCandidateBegin(2, new FriendCandidateBeginPacket { BatchSequence = 1, CandidateCount = 1 }));
        Assert.IsTrue(state.ApplyCandidateBegin(1, new FriendCandidateBeginPacket { BatchSequence = 1, CandidateCount = 1 }));
        Assert.IsTrue(state.ApplyCandidate(1, new FriendCandidatePacket { BatchSequence = 1, CandidateIndex = 0, UserId = "online", ZoneName = "Zone", IsOnline = true }));
        Assert.IsTrue(state.ApplyCandidateEnd(1, new FriendCandidateEndPacket { BatchSequence = 1, CandidateCount = 1 }));
        Assert.AreEqual("online", state.Candidates[0].UserId);

        Assert.IsTrue(state.ApplySnapshotBegin(1, SnapshotBegin(2, 9, 0, 0, 0)));
        Assert.IsTrue(state.ApplySnapshotEnd(1, SnapshotEnd(2, 9, 0, 0, 0)));
        Assert.IsTrue(state.HasCompleteSnapshot);
        Assert.AreEqual(9, state.Revision);
    }

    [Test]
    public void NewEpochAndReadFailure_ClearLiveState()
    {
        ClientFriendState state = Active();
        Assert.IsTrue(state.ApplySnapshotBegin(1, SnapshotBegin(1, 8, 1, 0, 0)));
        Assert.IsTrue(state.ApplySnapshotEntry(1, Entry(1, 8, 0, 0, "friend", "Friends", "", 3, true)));
        Assert.IsTrue(state.ApplySnapshotEnd(1, SnapshotEnd(1, 8, 1, 0, 0)));
        state.MarkUnknown();
        Assert.IsFalse(state.HasCompleteSnapshot);
        Assert.AreEqual(0, state.Friends.Count);
        state.Activate(2);
        Assert.AreEqual(2, state.Epoch);
        Assert.IsFalse(state.HasCompleteSnapshot);
    }

    private static ClientFriendState Active()
    {
        ClientFriendState state = new();
        state.Activate(1);
        return state;
    }

    private static FriendSnapshotBeginPacket SnapshotBegin(long sequence, long revision, int friends, int incoming, int outgoing) => new()
    {
        BatchSequence = sequence, Revision = revision, FriendCount = friends, IncomingCount = incoming, OutgoingCount = outgoing,
    };

    private static FriendSnapshotEntryPacket Entry(long sequence, long revision, int bucket, int index, string userId, string state,
        string requester, long pairRevision, bool online) => new()
    {
        BatchSequence = sequence, Revision = revision, Bucket = bucket, EntryIndex = index, UserId = userId, State = state,
        RequesterUserId = requester, PairRevision = pairRevision, ZoneName = "Zone", IsOnline = online,
    };

    private static FriendSnapshotEndPacket SnapshotEnd(long sequence, long revision, int friends, int incoming, int outgoing) => new()
    {
        BatchSequence = sequence, Revision = revision, FriendCount = friends, IncomingCount = incoming, OutgoingCount = outgoing,
    };
}
