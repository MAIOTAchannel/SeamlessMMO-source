using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.LegacyProgress;

internal sealed record JournalSource(string LogicalId, string SourceIdentitySha256);
internal sealed record JournalContext(Guid OperationId, string PlanSha256, IReadOnlyList<JournalSource> Sources);
internal sealed record CutoverJournalRecord(int Sequence, string Kind, string LogicalId, string SourceIdentitySha256);
internal sealed record CutoverJournalInspection(IReadOnlyList<CutoverJournalRecord> Records, long ConfirmedLength, bool HasPartialTail, byte[] LastHash)
{
    internal string? LastKind(string logicalId, string sourceIdentitySha256)
        => Records.LastOrDefault(record =>
            string.Equals(record.LogicalId, logicalId, StringComparison.Ordinal) &&
            string.Equals(record.SourceIdentitySha256, sourceIdentitySha256, StringComparison.Ordinal))?.Kind;
}

/// <summary>Strict, append-only recovery evidence for one reviewed cutover plan.</summary>
internal sealed class CutoverJournal : IAsyncDisposable
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SMMO-CUTOVER-JOURNAL-2\n");
    private const int HashBytes = 32;
    private const int FrameOverhead = sizeof(int) + sizeof(int) + HashBytes + HashBytes;
    internal const int MaximumFileBytes = 16 * 1024 * 1024;
    internal const int MaximumFrameBytes = 4 * 1024;
    private readonly FileStream _stream;
    private readonly JournalContext _context;
    private readonly List<CutoverJournalRecord> _records;
    private byte[] _previousHash;

    private CutoverJournal(FileStream stream, JournalContext context, List<CutoverJournalRecord> records, byte[] previousHash)
        => (_stream, _context, _records, _previousHash) = (stream, context, records, previousHash);

    internal static async Task<CutoverJournal> CreateNewAsync(string path, JournalContext context, CancellationToken cancellationToken)
    {
        context = Snapshot(context);
        ValidateContext(context);
        byte[] payload = HeaderPayload(context);
        if (payload.Length > MaximumFrameBytes - FrameOverhead || Magic.Length + FrameOverhead + payload.Length > MaximumFileBytes) throw Corrupt();
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? throw Corrupt());
        FileStream stream;
        try
        {
            stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        }
        catch (IOException exception) { throw new LegacyMigrationException("JournalUnavailable", "The journal could not be created without overwriting an existing file.", exception); }
        try
        {
            await stream.WriteAsync(Magic, cancellationToken);
            byte[] hash = ComputeHash(0, payload, new byte[HashBytes]);
            await WriteFrameAsync(stream, 0, payload, new byte[HashBytes], hash, cancellationToken);
            await FlushAsync(stream, cancellationToken);
            return new CutoverJournal(stream, context, [], hash);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>Parses only confirmed frames. It never changes the journal file.</summary>
    internal static async Task<CutoverJournalInspection> InspectAsync(string path, JournalContext expected, CancellationToken cancellationToken)
    {
        expected = Snapshot(expected);
        ValidateContext(expected);
        byte[] bytes;
        try { bytes = await ReadBoundedAsync(Path.GetFullPath(path), cancellationToken); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw new LegacyMigrationException("JournalUnavailable", "The journal could not be inspected.", exception); }
        return InspectBytes(bytes, expected);
    }

    internal static bool ContextMatches(JournalContext actual, JournalContext expected)
    {
        try
        {
            actual = Snapshot(actual);
            expected = Snapshot(expected);
            ValidateContext(actual);
            ValidateContext(expected);
            return actual.OperationId == expected.OperationId &&
                string.Equals(actual.PlanSha256, expected.PlanSha256, StringComparison.Ordinal) &&
                actual.Sources.SequenceEqual(expected.Sources);
        }
        catch (LegacyMigrationException)
        {
            return false;
        }
    }

    private static CutoverJournalInspection InspectBytes(byte[] bytes, JournalContext expected)
    {
        if (bytes.Length > MaximumFileBytes || bytes.Length < Magic.Length || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw Corrupt();

        int offset = Magic.Length;
        Frame header = ReadCompleteFrame(bytes, ref offset, 0, new byte[HashBytes]);
        ValidateHeader(header.Payload, expected);
        int confirmed = offset;
        byte[] previous = header.Hash;
        int expectedSequence = 1;
        var records = new List<CutoverJournalRecord>();
        bool partialTail = false;
        while (offset < bytes.Length)
        {
            int frameStart = offset;
            if (bytes.Length - offset < FrameOverhead)
            {
                partialTail = true;
                break;
            }
            int sequence = ReadInt32(bytes, ref offset);
            int length = ReadInt32(bytes, ref offset);
            if (sequence != expectedSequence || length is < 1 or > MaximumFrameBytes - FrameOverhead) throw Corrupt();
            if (bytes.Length - offset < HashBytes + length + HashBytes)
            {
                offset = frameStart;
                partialTail = true;
                break;
            }
            ReadOnlySpan<byte> predecessor = bytes.AsSpan(offset, HashBytes); offset += HashBytes;
            ReadOnlySpan<byte> payload = bytes.AsSpan(offset, length); offset += length;
            byte[] hash = bytes.AsSpan(offset, HashBytes).ToArray(); offset += HashBytes;
            if (!predecessor.SequenceEqual(previous) || !hash.AsSpan().SequenceEqual(ComputeHash(sequence, payload, predecessor))) throw Corrupt();
            CutoverJournalRecord record = ParseRecord(sequence, payload, expected);
            ValidateStage(records, record, expected);
            records.Add(record);
            previous = hash;
            expectedSequence++;
            confirmed = offset;
        }
        return new CutoverJournalInspection(records, confirmed, partialTail, previous);
    }

    /// <summary>Opens a journal for append and removes only an incomplete final frame.</summary>
    internal static async Task<CutoverJournal> OpenForResumeAsync(string path, JournalContext expected, CancellationToken cancellationToken)
    {
        expected = Snapshot(expected);
        ValidateContext(expected);
        string fullPath = Path.GetFullPath(path);
        FileStream stream;
        try { stream = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw new LegacyMigrationException("JournalUnavailable", "The journal could not be resumed.", exception); }
        try
        {
            byte[] bytes = await ReadBoundedAsync(stream, cancellationToken);
            CutoverJournalInspection inspection = InspectBytes(bytes, expected);
            if (inspection.HasPartialTail)
            {
                stream.SetLength(inspection.ConfirmedLength);
                await FlushAsync(stream, cancellationToken);
            }
            stream.Seek(0, SeekOrigin.End);
            return new CutoverJournal(stream, expected, inspection.Records.ToList(), inspection.LastHash);
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    internal async Task AppendAsync(string kind, string logicalId, string sourceIdentitySha256, CancellationToken cancellationToken)
    {
        CutoverJournalRecord record = new(_records.Count + 1, kind, logicalId, sourceIdentitySha256);
        ValidateRecord(record, _context);
        ValidateStage(_records, record, _context);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { kind, logicalId, sourceIdentitySha256 });
        if (payload.Length > MaximumFrameBytes - FrameOverhead || _stream.Length + FrameOverhead + payload.Length > MaximumFileBytes) throw Corrupt();
        byte[] hash = ComputeHash(record.Sequence, payload, _previousHash);
        await WriteFrameAsync(_stream, record.Sequence, payload, _previousHash, hash, cancellationToken);
        await FlushAsync(_stream, cancellationToken);
        _records.Add(record);
        _previousHash = hash;
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();

    private static Frame ReadCompleteFrame(byte[] bytes, ref int offset, int expectedSequence, ReadOnlySpan<byte> expectedPrevious)
    {
        if (bytes.Length - offset < FrameOverhead) throw Corrupt();
        int sequence = ReadInt32(bytes, ref offset);
        int length = ReadInt32(bytes, ref offset);
        if (sequence != expectedSequence || length is < 1 or > MaximumFrameBytes - FrameOverhead || bytes.Length - offset < HashBytes + length + HashBytes) throw Corrupt();
        ReadOnlySpan<byte> predecessor = bytes.AsSpan(offset, HashBytes); offset += HashBytes;
        byte[] payload = bytes.AsSpan(offset, length).ToArray(); offset += length;
        byte[] hash = bytes.AsSpan(offset, HashBytes).ToArray(); offset += HashBytes;
        if (!predecessor.SequenceEqual(expectedPrevious) || !hash.AsSpan().SequenceEqual(ComputeHash(sequence, payload, predecessor))) throw Corrupt();
        return new Frame(payload, hash);
    }

    private static void ValidateHeader(ReadOnlySpan<byte> payload, JournalContext expected)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload.ToArray());
            JsonElement root = document.RootElement;
            RequireProperties(root, "operationId", "planSha256", "sources");
            if (root.GetProperty("operationId").ValueKind != JsonValueKind.String || root.GetProperty("planSha256").ValueKind != JsonValueKind.String || root.GetProperty("sources").ValueKind != JsonValueKind.Array ||
                !Guid.TryParse(root.GetProperty("operationId").GetString(), out Guid operationId) || operationId != expected.OperationId || root.GetProperty("planSha256").GetString() != expected.PlanSha256)
                throw Corrupt();
            JsonElement[] sources = root.GetProperty("sources").EnumerateArray().ToArray();
            if (sources.Length != expected.Sources.Count) throw Corrupt();
            for (int index = 0; index < sources.Length; index++)
            {
                RequireProperties(sources[index], "logicalId", "sourceIdentitySha256");
                if (sources[index].GetProperty("logicalId").ValueKind != JsonValueKind.String || sources[index].GetProperty("sourceIdentitySha256").ValueKind != JsonValueKind.String ||
                    sources[index].GetProperty("logicalId").GetString() != expected.Sources[index].LogicalId || sources[index].GetProperty("sourceIdentitySha256").GetString() != expected.Sources[index].SourceIdentitySha256)
                    throw Corrupt();
            }
        }
        catch (JsonException) { throw Corrupt(); }
        catch (InvalidOperationException) { throw Corrupt(); }
    }

    private static CutoverJournalRecord ParseRecord(int sequence, ReadOnlySpan<byte> payload, JournalContext context)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload.ToArray());
            JsonElement root = document.RootElement;
            RequireProperties(root, "kind", "logicalId", "sourceIdentitySha256");
            if (root.GetProperty("kind").ValueKind != JsonValueKind.String || root.GetProperty("logicalId").ValueKind != JsonValueKind.String || root.GetProperty("sourceIdentitySha256").ValueKind != JsonValueKind.String) throw Corrupt();
            var record = new CutoverJournalRecord(sequence, root.GetProperty("kind").GetString()!, root.GetProperty("logicalId").GetString()!, root.GetProperty("sourceIdentitySha256").GetString()!);
            ValidateRecord(record, context);
            return record;
        }
        catch (JsonException) { throw Corrupt(); }
        catch (InvalidOperationException) { throw Corrupt(); }
    }

    private static void RequireProperties(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Corrupt();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
            if (!names.Add(property.Name) || !expected.Contains(property.Name, StringComparer.Ordinal)) throw Corrupt();
        if (names.Count != expected.Length || expected.Any(name => !names.Contains(name))) throw Corrupt();
    }

    private static void ValidateContext(JournalContext context)
    {
        if (context.OperationId == Guid.Empty || !IsHash(context.PlanSha256) || context.Sources.Count is < 1 or > 1_000) throw Corrupt();
        string? prior = null;
        foreach (JournalSource source in context.Sources)
        {
            if (string.IsNullOrWhiteSpace(source.LogicalId) || !IsHash(source.SourceIdentitySha256) || (prior is not null && StringComparer.Ordinal.Compare(prior, source.LogicalId) >= 0)) throw Corrupt();
            prior = source.LogicalId;
        }
    }

    private static JournalContext Snapshot(JournalContext context)
        => new(context.OperationId, context.PlanSha256, context.Sources.Select(static source => new JournalSource(source.LogicalId, source.SourceIdentitySha256)).ToArray());

    private static byte[] HeaderPayload(JournalContext context)
        => JsonSerializer.SerializeToUtf8Bytes(new
        {
            operationId = context.OperationId,
            planSha256 = context.PlanSha256,
            sources = context.Sources.Select(static source => new { logicalId = source.LogicalId, sourceIdentitySha256 = source.SourceIdentitySha256 }).ToArray(),
        });

    private static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaximumFileBytes) throw Corrupt();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadBoundedAsync(stream, cancellationToken);
    }

    private static async Task<byte[]> ReadBoundedAsync(FileStream stream, CancellationToken cancellationToken)
    {
        if (stream.Length > MaximumFileBytes) throw Corrupt();
        stream.Seek(0, SeekOrigin.Begin);
        using var output = new MemoryStream((int)stream.Length);
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumFileBytes) throw Corrupt();
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void ValidateRecord(CutoverJournalRecord record, JournalContext context)
    {
        if (record.Sequence < 1 || record.Kind is not ("Frozen" or "Unfrozen")) throw Corrupt();
        int index = -1;
        for (int candidate = 0; candidate < context.Sources.Count; candidate++)
            if (context.Sources[candidate].LogicalId == record.LogicalId && context.Sources[candidate].SourceIdentitySha256 == record.SourceIdentitySha256) { index = candidate; break; }
        if (index < 0) throw Corrupt();
    }

    private static void ValidateStage(IReadOnlyList<CutoverJournalRecord> records, CutoverJournalRecord record, JournalContext context)
    {
        int frozen = records.Count(value => value.Kind == "Frozen");
        int unfrozen = records.Count(value => value.Kind == "Unfrozen");
        if (record.Kind == "Frozen")
        {
            if (unfrozen != 0 || frozen >= context.Sources.Count || record.LogicalId != context.Sources[frozen].LogicalId) throw Corrupt();
            return;
        }
        if (unfrozen >= frozen || record.LogicalId != context.Sources[unfrozen].LogicalId) throw Corrupt();
    }

    private static bool IsHash(string value) => value.Length == 64 && value.All(static character => (character is >= '0' and <= '9') || (character is >= 'a' and <= 'f'));
    private static byte[] ComputeHash(int sequence, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> predecessor)
    {
        byte[] input = new byte[sizeof(int) + sizeof(int) + predecessor.Length + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(input, sequence);
        BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(sizeof(int)), payload.Length);
        predecessor.CopyTo(input.AsSpan(sizeof(int) * 2));
        payload.CopyTo(input.AsSpan(sizeof(int) * 2 + predecessor.Length));
        return SHA256.HashData(input);
    }
    private static int ReadInt32(byte[] bytes, ref int offset)
    {
        if (bytes.Length - offset < sizeof(int)) throw Corrupt();
        int value = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, sizeof(int)));
        offset += sizeof(int);
        return value;
    }
    private static async Task WriteFrameAsync(FileStream stream, int sequence, byte[] payload, byte[] predecessor, byte[] hash, CancellationToken cancellationToken)
    {
        byte[] integers = new byte[sizeof(int) * 2];
        BinaryPrimitives.WriteInt32BigEndian(integers, sequence);
        BinaryPrimitives.WriteInt32BigEndian(integers.AsSpan(sizeof(int)), payload.Length);
        await stream.WriteAsync(integers, cancellationToken);
        await stream.WriteAsync(predecessor, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.WriteAsync(hash, cancellationToken);
    }
    private static async Task FlushAsync(FileStream stream, CancellationToken cancellationToken) { await stream.FlushAsync(cancellationToken); stream.Flush(flushToDisk: true); }
    private static LegacyMigrationException Corrupt() => new("JournalCorrupt", "The cutover journal is corrupt or violates its recovery protocol.");
    private sealed record Frame(byte[] Payload, byte[] Hash);
}
