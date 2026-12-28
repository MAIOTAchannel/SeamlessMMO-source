using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

[TestFixture]
public sealed class ZoneDurableOutboxReadonlyInspectionTests
{
    internal static readonly ZoneOutboxIdentity Identity = new ZoneOutboxIdentity("zone-a", 7, "alice", 9, "11111111-1111-1111-1111-111111111111");
    internal static readonly ZoneOutboxLimits Limits = new ZoneOutboxLimits(4, 4096, TimeSpan.FromMinutes(5), 65536);
    internal static readonly ZoneOutboxInspectionBounds Bounds = new ZoneOutboxInspectionBounds(65536, 100, TimeSpan.FromSeconds(30));
    private string _directory;
    [SetUp] public void SetUp() { _directory = Path.Combine(Path.GetTempPath(), "SeamlessMMO-journal-inspection", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); }
    [TearDown] public void TearDown() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    // 正式writerが作るheader/enqueue/ack/sealとseal後ackの全byte境界を比較する。
    [TestCase(false)] [TestCase(true)]
    public void EveryByteCut_UsesFormalRecoveryClassificationAndPreservesOriginal(bool ackAfterSeal)
    {
        byte[] complete = MakeFixture(Path.Combine(_directory, "writer.outbox"), ackAfterSeal);
        string original = Path.Combine(_directory, "readonly.outbox");
        string mutable = Path.Combine(_directory, "mutable.outbox");
        for (int cut = 0; cut <= complete.Length; cut++)
        {
            byte[] bytes = complete.Take(cut).ToArray(); File.WriteAllBytes(original, bytes);
            string[] inventory = Directory.GetFiles(_directory).OrderBy(x => x).ToArray();
            byte[] before = Hash(File.ReadAllBytes(original));
            ZoneOutboxInspectionResult result = ZoneDurableOutbox.InspectExistingReadOnly(original, Identity, Limits, Bounds);
            Assert.That(Hash(File.ReadAllBytes(original)), Is.EqualTo(before), "readonly hash cut=" + cut);
            Assert.That(new FileInfo(original).Length, Is.EqualTo(cut));
            Assert.That(Directory.GetFiles(_directory).OrderBy(x => x), Is.EqualTo(inventory));
            Assert.That(File.Exists(original + ".lock"), Is.False);
            File.WriteAllBytes(mutable, bytes);
            if (!result.HasValidatedState)
            {
                Assert.That(result.Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid), "cut=" + cut);
                Assert.Throws<InvalidDataException>(() => { using (var writer = ZoneDurableOutbox.OpenExisting(mutable, Identity, Limits, new Lease())) { } });
                Assert.That(File.ReadAllBytes(mutable), Is.EqualTo(bytes));
            }
            else
            {
                using (var writer = ZoneDurableOutbox.OpenExisting(mutable, Identity, Limits, new Lease())) AssertState(result, writer);
                Assert.That(new FileInfo(mutable).Length, Is.EqualTo(result.LastGoodOffset));
                Assert.That(File.ReadAllBytes(mutable), Is.EqualTo(bytes.Take((int)result.LastGoodOffset.Value).ToArray()));
                Assert.That(result.RecoveryRequired, Is.EqualTo(result.Status == ZoneOutboxInspectionStatus.PartialTail));
            }
        }
    }

    [Test]
    public void RehashedBoundedLengthEofAndShortPrefix_ArePartialOnlyAfterValidatedHeader()
    {
        byte[] full = MakeFixture(Path.Combine(_directory, "writer.outbox"), false);
        int headerEnd = FrameEnd(full, 0);
        byte[] longer = (byte[])full.Clone(); WriteInt32(longer, headerEnd + 10, 1024);
        Buffer.BlockCopy(Hash(longer.Skip(headerEnd).Take(46).ToArray()), 0, longer, headerEnd + 46, 32);
        foreach (byte[] bytes in new[] { longer, full.Take(headerEnd + 1).ToArray() })
        {
            ZoneOutboxInspectionResult result = Inspect(bytes);
            Assert.That(result.Status, Is.EqualTo(ZoneOutboxInspectionStatus.PartialTail)); Assert.That(result.LastGoodOffset, Is.EqualTo(headerEnd));
            string mutable = Path.Combine(_directory, "mutable.outbox"); File.WriteAllBytes(mutable, bytes);
            using (var writer = ZoneDurableOutbox.OpenExisting(mutable, Identity, Limits, new Lease())) AssertState(result, writer);
            Assert.That(new FileInfo(mutable).Length, Is.EqualTo(headerEnd));
        }
        Assert.That(Inspect(full.Take(1).ToArray()).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
        longer[headerEnd + 46] ^= 1;
        Assert.That(Inspect(longer).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
        WriteInt32(longer, headerEnd + 10, int.MaxValue);
        Buffer.BlockCopy(Hash(longer.Skip(headerEnd).Take(46).ToArray()), 0, longer, headerEnd + 46, 32);
        Assert.That(Inspect(longer).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
    }

    [Test]
    public void BoundsContractFailuresAndCorruption_ReturnNoPartialStateOrMutations()
    {
        byte[] full = MakeFixture(Path.Combine(_directory, "writer.outbox"), false);
        using (var stream = new GuardStream(full))
        {
            var snapshot = ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds);
            Assert.That(snapshot.Status, Is.EqualTo(ZoneOutboxInspectionStatus.Complete));
            byte[] copy = snapshot.LastFrameHash; copy[0] ^= 1; Assert.That(snapshot.LastFrameHash, Is.Not.EqualTo(copy));
            Assert.That(snapshot.Identity, Is.Not.SameAs(Identity)); Assert.That(snapshot.Limits, Is.Not.SameAs(Limits));
            Assert.That(stream.Disposed, Is.False); Assert.That(stream.MutationCalls, Is.Zero);
        }
        using (var writable = new MemoryStream(full)) Assert.Throws<ArgumentException>(() => ZoneDurableOutbox.InspectReadOnly(writable, Identity, Limits, Bounds));
        using (var wrongPosition = new MemoryStream(full, false)) { wrongPosition.Position = 1; Assert.Throws<ArgumentException>(() => ZoneDurableOutbox.InspectReadOnly(wrongPosition, Identity, Limits, Bounds)); }
        AssertNoState(full, new ZoneOutboxInspectionBounds(1, 100, TimeSpan.FromSeconds(30)), ZoneOutboxInspectionStatus.InspectionLimitExceeded);
        AssertNoState(full, new ZoneOutboxInspectionBounds(65536, 1, TimeSpan.FromSeconds(30)), ZoneOutboxInspectionStatus.InspectionLimitExceeded);
        AssertNoState(full, new ZoneOutboxInspectionBounds(65536, 100, TimeSpan.FromTicks(1)), ZoneOutboxInspectionStatus.InspectionLimitExceeded);
        using (var stream = new GuardStream(full)) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds, new CancellationToken(true)).Status, Is.EqualTo(ZoneOutboxInspectionStatus.InspectionLimitExceeded));
        using (var stream = new GuardStream(full) { FailRead = true }) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.UnavailableOrChanged));
        using (var stream = new GuardStream(full) { ChangeLengthAfterRead = true }) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.UnavailableOrChanged));
        using (var stream = new GuardStream(full) { FailPosition = true }) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.UnavailableOrChanged));
        var otherIdentity = new ZoneOutboxIdentity("other", 7, "alice", 9, Identity.PlacementId);
        using (var stream = new GuardStream(full)) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, otherIdentity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
        var otherLimits = new ZoneOutboxLimits(5, 4096, TimeSpan.FromMinutes(5), 65536);
        using (var stream = new GuardStream(full)) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, Identity, otherLimits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
        full[FrameEnd(full, 0) + 20] ^= 1; Assert.That(Inspect(full).HasValidatedState, Is.False);
        full[20] ^= 1;
        using (var stream = new GuardStream(full) { ChangeLengthAfterRead = true }) Assert.That(ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.UnavailableOrChanged));
        string corruptPath = Path.Combine(_directory, "corrupt.outbox"); File.WriteAllBytes(corruptPath, full);
        byte[] before = Hash(full); string[] inventory = Directory.GetFiles(_directory).OrderBy(x => x).ToArray();
        Assert.That(ZoneDurableOutbox.InspectExistingReadOnly(corruptPath, Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
        Assert.That(Hash(File.ReadAllBytes(corruptPath)), Is.EqualTo(before)); Assert.That(new FileInfo(corruptPath).Length, Is.EqualTo(full.Length));
        Assert.That(Directory.GetFiles(_directory).OrderBy(x => x), Is.EqualTo(inventory)); Assert.That(File.Exists(corruptPath + ".lock"), Is.False);
        using (var exclusive = new FileStream(corruptPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.That(ZoneDurableOutbox.InspectExistingReadOnly(corruptPath, Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.UnavailableOrChanged));
    }

    [Test]
    public void PhysicalLengthPrecheckPrecedesPartialProjectionAndRepairCapacityKeepsOrdering()
    {
        string source = Path.Combine(_directory, "writer.outbox"); byte[] bytes = MakeFixture(source, false);
        byte[] oversized = new byte[Limits.MaxJournalBytes + 1]; Buffer.BlockCopy(bytes, 0, oversized, 0, bytes.Length);
        Assert.That(Inspect(oversized).Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid));
        string mutable = Path.Combine(_directory, "mutable.outbox"); File.WriteAllBytes(mutable, oversized);
        Assert.Throws<InvalidDataException>(() => { using (var box = ZoneDurableOutbox.OpenExisting(mutable, Identity, Limits, new Lease())) { } });
        Assert.That(File.ReadAllBytes(mutable), Is.EqualTo(oversized));
        Assert.That(ZoneDurableOutbox.InspectExistingReadOnly(Path.Combine(_directory, "missing"), Identity, Limits, Bounds).Status, Is.EqualTo(ZoneOutboxInspectionStatus.UnavailableOrChanged));
        int enqueueEnd = FrameEnd(bytes, FrameEnd(bytes, 0));
        long tightBound = enqueueEnd + 1;
        byte[] tight = RewriteJournalBound(bytes, tightBound).Take(enqueueEnd + 1).ToArray();
        var tightLimits = new ZoneOutboxLimits(4, 4096, TimeSpan.FromMinutes(5), tightBound);
        using (var stream = new GuardStream(tight))
        {
            var result = ZoneDurableOutbox.InspectReadOnly(stream, Identity, tightLimits, Bounds);
            Assert.That(result.Status, Is.EqualTo(ZoneOutboxInspectionStatus.Invalid)); Assert.That(result.HasValidatedState, Is.False);
        }
        File.WriteAllBytes(mutable, tight);
        Assert.Throws<InvalidDataException>(() => { using (var box = ZoneDurableOutbox.OpenExisting(mutable, Identity, tightLimits, new Lease())) { } });
        Assert.That(File.ReadAllBytes(mutable), Is.EqualTo(tight.Take(enqueueEnd).ToArray()), "repair precedes capacity rejection");
    }

    private ZoneOutboxInspectionResult Inspect(byte[] bytes) { using (var stream = new GuardStream(bytes)) { var result = ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, Bounds); Assert.That(stream.MutationCalls, Is.Zero); Assert.That(stream.Disposed, Is.False); return result; } }
    private void AssertNoState(byte[] bytes, ZoneOutboxInspectionBounds bounds, ZoneOutboxInspectionStatus status)
    { using (var stream = new GuardStream(bytes)) { var result = ZoneDurableOutbox.InspectReadOnly(stream, Identity, Limits, bounds); Assert.That(result.Status, Is.EqualTo(status)); Assert.That(result.HasValidatedState, Is.False); Assert.That(result.LastFrameHash, Is.Null); Assert.That(stream.MutationCalls, Is.Zero); } }
    internal static byte[] MakeFixture(string path, bool ackAfterSeal)
    {
        using (var box = ZoneDurableOutbox.CreateNew(path, Identity, Limits, new Lease()))
        {
            var now = new DateTime(638000000000000000, DateTimeKind.Utc); ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.ZoneVisited("22222222-2222-2222-2222-222222222222"), now, out reservation), Is.True); box.CommitReserved(reservation, now);
            if (ackAfterSeal) box.Seal();
            var pending = box.ReadOldestPending(); box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(pending.Event, true, "Ok", pending.Event.EventId));
            if (!ackAfterSeal) box.Seal();
        }
        return File.ReadAllBytes(path);
    }
    internal static void AssertState(ZoneOutboxInspectionResult snapshot, ZoneDurableOutbox writer)
    {
        Assert.That(snapshot.PendingCount, Is.EqualTo(writer.PendingCount)); Assert.That(snapshot.PendingPayloadBytes, Is.EqualTo(writer.PendingPayloadBytes));
        Assert.That(snapshot.IsSealed, Is.EqualTo(writer.IsSealed));
        Assert.That(snapshot.LastFrameSequence, Is.EqualTo(Field(writer, "_lastFrameSequence")));
        Assert.That(snapshot.LastIssuedEventSequence, Is.EqualTo(Field(writer, "_lastIssuedEventSequence")));
        Assert.That(snapshot.LastPersistedUtcTicks, Is.EqualTo(Field(writer, "_lastPersistedUtcTicks")));
        Assert.That(snapshot.ReservedFutureBytes, Is.EqualTo(Field(writer, "_reservedFutureBytes")));
        Assert.That(snapshot.LastFrameHash, Is.EqualTo(Field(writer, "_lastHash")));
    }
    internal static object Field(object target, string name) { return target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target); }
    internal static int FrameEnd(byte[] bytes, int start) { return start + 110 + ReadInt32(bytes, start + 10); }
    internal static int ReadInt32(byte[] bytes, int at) { return (bytes[at] << 24) | (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3]; }
    internal static void WriteInt32(byte[] bytes, int at, int value) { for (int i = 0; i < 4; i++) bytes[at + i] = (byte)(value >> (24 - 8 * i)); }
    internal static byte[] Hash(byte[] bytes) { using (var sha = SHA256.Create()) return sha.ComputeHash(bytes); }
    internal static byte[] RewriteJournalBound(byte[] bytes, long bound)
    {
        byte[] result = (byte[])bytes.Clone(); int headerEnd = FrameEnd(result, 0);
        for (int i = 0; i < 8; i++) result[headerEnd - 40 + i] = (byte)(bound >> (56 - 8 * i));
        byte[] previous = new byte[32];
        for (int start = 0; start < result.Length;)
        {
            int end = FrameEnd(result, start); Buffer.BlockCopy(previous, 0, result, start + 14, 32);
            Buffer.BlockCopy(Hash(result.Skip(start).Take(46).ToArray()), 0, result, start + 46, 32);
            previous = Hash(result.Skip(start).Take(end - start - 32).ToArray()); Buffer.BlockCopy(previous, 0, result, end - 32, 32); start = end;
        }
        return result;
    }
    internal sealed class Lease : IZoneOutboxOwnershipLease
    { public ZoneOutboxIdentity Identity { get { return ZoneDurableOutboxReadonlyInspectionTests.Identity; } } public ZoneOutboxOwnershipMode Mode { get { return ZoneOutboxOwnershipMode.Active; } } public long FencingToken { get { return 1; } } public bool IsCurrent { get { return true; } } public void Dispose() { } }
    private sealed class GuardStream : Stream
    {
        private readonly MemoryStream _inner; private bool _read;
        internal bool Disposed, FailRead, ChangeLengthAfterRead, FailPosition; internal int MutationCalls;
        internal GuardStream(byte[] bytes) { _inner = new MemoryStream(bytes, false); }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return true; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { return _inner.Length + (ChangeLengthAfterRead && _read ? 1 : 0); } }
        public override long Position { get { if (FailPosition) throw new IOException("position unavailable"); return _inner.Position; } set { _inner.Position = value; } }
        public override int Read(byte[] buffer, int offset, int count) { if (FailRead) throw new IOException("read unavailable"); _read = true; return _inner.Read(buffer, offset, count); }
        public override long Seek(long offset, SeekOrigin origin) { return _inner.Seek(offset, origin); }
        public override void Flush() { MutationCalls++; throw new InvalidOperationException("readonly Flush"); }
        public override void SetLength(long value) { MutationCalls++; throw new InvalidOperationException("readonly SetLength"); }
        public override void Write(byte[] buffer, int offset, int count) { MutationCalls++; throw new InvalidOperationException("readonly Write"); }
        protected override void Dispose(bool disposing) { Disposed = true; if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
