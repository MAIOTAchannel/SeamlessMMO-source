using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class CutoverJournalTests
{
    private static readonly JournalContext Context = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), Hash("plan"),
    [new JournalSource("source-a", Hash("a")), new JournalSource("source-b", Hash("b"))]);

    [Fact]
    public async Task CreateInspectAndResumePreserveConfirmedFramesWithoutOverwrite()
    {
        string path = TemporaryPath();
        try
        {
            await using (CutoverJournal journal = await CutoverJournal.CreateNewAsync(path, Context, CancellationToken.None))
                await journal.AppendAsync("Frozen", "source-a", Hash("a"), CancellationToken.None);
            CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(path, Context, CancellationToken.None);
            Assert.False(inspection.HasPartialTail);
            Assert.Single(inspection.Records);
            await Assert.ThrowsAsync<LegacyMigrationException>(() => CutoverJournal.CreateNewAsync(path, Context, CancellationToken.None));
            await using (CutoverJournal resumed = await CutoverJournal.OpenForResumeAsync(path, Context, CancellationToken.None))
                await resumed.AppendAsync("Frozen", "source-b", Hash("b"), CancellationToken.None);
            Assert.Equal(2, (await CutoverJournal.InspectAsync(path, Context, CancellationToken.None)).Records.Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task HeaderEveryCutAndTamperAreCorrupt()
    {
        string path = TemporaryPath();
        try
        {
            byte[] header = await NewHeaderAsync(path);
            for (int cut = 0; cut < header.Length; cut++)
            {
                await File.WriteAllBytesAsync(path, header[..cut]);
                await AssertCorruptAsync(path);
            }
            header[^1] ^= 1;
            await File.WriteAllBytesAsync(path, header);
            await AssertCorruptAsync(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task EveryFinalRecordCutIsInspectableAndResumeTruncatesOnlyTail()
    {
        string path = TemporaryPath();
        try
        {
            byte[] header = await NewHeaderAsync(path);
            byte[] complete = AppendFrame(header, 1, Payload("Frozen", "source-a", Hash("a")));
            for (int cut = header.Length; cut < complete.Length; cut++)
            {
                await File.WriteAllBytesAsync(path, complete[..cut]);
                CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(path, Context, CancellationToken.None);
                Assert.Equal(cut != header.Length, inspection.HasPartialTail);
                Assert.Empty(inspection.Records);
                await using (CutoverJournal resumed = await CutoverJournal.OpenForResumeAsync(path, Context, CancellationToken.None))
                    await resumed.AppendAsync("Frozen", "source-a", Hash("a"), CancellationToken.None);
                Assert.Single((await CutoverJournal.InspectAsync(path, Context, CancellationToken.None)).Records);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MiddleFrameDamageAndCompleteFrameBitFlipAreCorrupt()
    {
        string path = TemporaryPath();
        try
        {
            byte[] header = await NewHeaderAsync(path);
            byte[] first = AppendFrame(header, 1, Payload("Frozen", "source-a", Hash("a")));
            byte[] complete = AppendFrame(first, 2, Payload("Frozen", "source-b", Hash("b")));
            byte[] bitFlipped = complete.ToArray();
            bitFlipped[first.Length - 1] ^= 1;
            await File.WriteAllBytesAsync(path, bitFlipped);
            await AssertCorruptAsync(path);
            byte[] middlePartialWithSuffix = first[..(header.Length + 12)].Concat(complete[first.Length..]).ToArray();
            await File.WriteAllBytesAsync(path, middlePartialWithSuffix);
            await AssertCorruptAsync(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StrictRecordJsonRejectsUnknownDuplicateMissingAndWrongType()
    {
        string path = TemporaryPath();
        try
        {
            foreach (string json in new[]
            {
                "{\"kind\":\"Frozen\",\"logicalId\":\"source-a\",\"sourceIdentitySha256\":\"" + Hash("a") + "\",\"extra\":true}",
                "{\"kind\":\"Frozen\",\"kind\":\"Frozen\",\"logicalId\":\"source-a\",\"sourceIdentitySha256\":\"" + Hash("a") + "\"}",
                "{\"kind\":\"Frozen\",\"logicalId\":\"source-a\"}",
                "{\"kind\":1,\"logicalId\":\"source-a\",\"sourceIdentitySha256\":\"" + Hash("a") + "\"}",
            })
            {
                byte[] header = await NewHeaderAsync(path);
                await File.WriteAllBytesAsync(path, AppendFrame(header, 1, Encoding.UTF8.GetBytes(json)));
                await AssertCorruptAsync(path);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StrictHeaderJsonRejectsUnknownAndDuplicateProperties()
    {
        string path = TemporaryPath();
        try
        {
            string sources = "[{\"logicalId\":\"source-a\",\"sourceIdentitySha256\":\"" + Hash("a") + "\"},{\"logicalId\":\"source-b\",\"sourceIdentitySha256\":\"" + Hash("b") + "\"}]";
            foreach (string json in new[]
            {
                "{\"operationId\":\"" + Context.OperationId + "\",\"planSha256\":\"" + Context.PlanSha256 + "\",\"sources\":" + sources + ",\"unknown\":true}",
                "{\"operationId\":\"" + Context.OperationId + "\",\"planSha256\":\"" + Context.PlanSha256 + "\",\"planSha256\":\"" + Context.PlanSha256 + "\",\"sources\":" + sources + "}",
            })
            {
                await File.WriteAllBytesAsync(path, Header(Encoding.UTF8.GetBytes(json)));
                await AssertCorruptAsync(path);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RejectsSequenceSourceAndStageViolations()
    {
        string path = TemporaryPath();
        try
        {
            foreach ((int sequence, byte[] payload) in new[]
            {
                (2, Payload("Frozen", "source-a", Hash("a"))),
                (1, Payload("Frozen", "outside", Hash("a"))),
                (1, Payload("Frozen", "source-b", Hash("b"))),
                (1, Payload("Unfrozen", "source-a", Hash("a"))),
            })
            {
                byte[] header = await NewHeaderAsync(path);
                await File.WriteAllBytesAsync(path, AppendFrame(header, sequence, payload));
                await AssertCorruptAsync(path);
            }
            byte[] valid = await NewHeaderAsync(path);
            valid = AppendFrame(valid, 1, Payload("Frozen", "source-a", Hash("a")));
            valid = AppendFrame(valid, 2, Payload("Unfrozen", "source-a", Hash("a")));
            valid = AppendFrame(valid, 3, Payload("Frozen", "source-b", Hash("b")));
            await File.WriteAllBytesAsync(path, valid);
            await AssertCorruptAsync(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RejectsOversizedFrameAndFile()
    {
        string path = TemporaryPath();
        try
        {
            byte[] header = await NewHeaderAsync(path);
            byte[] oversizedPayload = new byte[CutoverJournal.MaximumFrameBytes];
            await File.WriteAllBytesAsync(path, AppendFrame(header, 1, oversizedPayload));
            await AssertCorruptAsync(path);
            await File.WriteAllBytesAsync(path, new byte[CutoverJournal.MaximumFileBytes + 1]);
            await AssertCorruptAsync(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CreateRejectsOversizedHeaderBeforeCreatingFile()
    {
        string path = TemporaryPath();
        try
        {
            var context = new JournalContext(Guid.NewGuid(), Hash("plan"), [new JournalSource(new string('x', CutoverJournal.MaximumFrameBytes), Hash("source"))]);
            await AssertCorruptAsync(() => CutoverJournal.CreateNewAsync(path, context, CancellationToken.None));
            Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ContextIsSnapshottedAndResumeKeepsAnExclusiveWriterHandle()
    {
        string path = TemporaryPath();
        var sources = new List<JournalSource> { new("source-a", Hash("a")), new("source-b", Hash("b")) };
        var context = new JournalContext(Context.OperationId, Context.PlanSha256, sources);
        try
        {
            await using (CutoverJournal journal = await CutoverJournal.CreateNewAsync(path, context, CancellationToken.None))
            {
                sources[0] = new JournalSource("source-a", Hash("changed"));
                await journal.AppendAsync("Frozen", "source-a", Hash("a"), CancellationToken.None);
            }
            await using CutoverJournal resumed = await CutoverJournal.OpenForResumeAsync(path, Context, CancellationToken.None);
            // FileShare.Read の排他は Windows の共有モードで強制される。Unix の .NET は advisory lock（LOCK_SH）に
            // 落ちるため 2 つ目の writer を拒否できない。cutover CLI は operator の Windows 端末で動かす前提。
            if (OperatingSystem.IsWindows())
                Assert.Throws<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ContextComparisonAndLastKindAreReadOnlyAndExact()
    {
        string path = TemporaryPath();
        try
        {
            Assert.True(CutoverJournal.ContextMatches(Context, Context with { Sources = Context.Sources.ToArray() }));
            Assert.False(CutoverJournal.ContextMatches(Context, Context with { PlanSha256 = Hash("other") }));
            await using (CutoverJournal journal = await CutoverJournal.CreateNewAsync(path, Context, CancellationToken.None))
            {
                await journal.AppendAsync("Frozen", "source-a", Hash("a"), CancellationToken.None);
                await journal.AppendAsync("Frozen", "source-b", Hash("b"), CancellationToken.None);
                await journal.AppendAsync("Unfrozen", "source-a", Hash("a"), CancellationToken.None);
            }
            CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(path, Context, CancellationToken.None);
            Assert.Equal("Unfrozen", inspection.LastKind("source-a", Hash("a")));
            Assert.Equal("Frozen", inspection.LastKind("source-b", Hash("b")));
            Assert.Null(inspection.LastKind("source-a", Hash("b")));
        }
        finally { File.Delete(path); }
    }

    private static async Task<byte[]> NewHeaderAsync(string path)
    {
        File.Delete(path);
        await using (CutoverJournal journal = await CutoverJournal.CreateNewAsync(path, Context, CancellationToken.None)) { }
        return await File.ReadAllBytesAsync(path);
    }

    private static byte[] AppendFrame(byte[] existing, int sequence, byte[] payload)
    {
        const int hashBytes = 32;
        byte[] predecessor = existing.AsSpan(existing.Length - hashBytes, hashBytes).ToArray();
        byte[] input = new byte[8 + predecessor.Length + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(input, sequence);
        BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(4), payload.Length);
        predecessor.CopyTo(input.AsSpan(8));
        payload.CopyTo(input.AsSpan(8 + predecessor.Length));
        byte[] hash = SHA256.HashData(input);
        byte[] frame = new byte[8 + hashBytes + payload.Length + hashBytes];
        BinaryPrimitives.WriteInt32BigEndian(frame, sequence);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), payload.Length);
        predecessor.CopyTo(frame.AsSpan(8));
        payload.CopyTo(frame.AsSpan(8 + hashBytes));
        hash.CopyTo(frame.AsSpan(8 + hashBytes + payload.Length));
        return existing.Concat(frame).ToArray();
    }

    private static byte[] Header(byte[] payload)
    {
        byte[] magic = Encoding.ASCII.GetBytes("SMMO-CUTOVER-JOURNAL-2\n");
        byte[] predecessor = new byte[32];
        byte[] input = new byte[8 + predecessor.Length + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(input, 0);
        BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(4), payload.Length);
        predecessor.CopyTo(input.AsSpan(8));
        payload.CopyTo(input.AsSpan(40));
        byte[] hash = SHA256.HashData(input);
        byte[] frame = new byte[8 + predecessor.Length + payload.Length + hash.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, 0);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame.AsSpan(40));
        hash.CopyTo(frame.AsSpan(40 + payload.Length));
        return magic.Concat(frame).ToArray();
    }

    private static byte[] Payload(string kind, string logicalId, string sourceIdentitySha256)
        => Encoding.UTF8.GetBytes($"{{\"kind\":\"{kind}\",\"logicalId\":\"{logicalId}\",\"sourceIdentitySha256\":\"{sourceIdentitySha256}\"}}");
    private static async Task AssertCorruptAsync(string path)
    {
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(() => CutoverJournal.InspectAsync(path, Context, CancellationToken.None));
        Assert.Equal("JournalCorrupt", exception.Code);
    }
    private static async Task AssertCorruptAsync(Func<Task> action)
    {
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(action);
        Assert.Equal("JournalCorrupt", exception.Code);
    }
    private static string TemporaryPath() => Path.Combine(Path.GetTempPath(), "cutover-journal-" + Guid.NewGuid().ToString("N"));
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
