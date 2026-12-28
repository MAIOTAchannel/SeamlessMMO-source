using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

/// <summary>
/// Zone restart 後も未 ack の guardian kill を再送する、小さな instance-local durable outbox。
/// append / ack / retry state はいずれもファイル置換を完了してからメモリへ反映する。
/// </summary>
public sealed class GuardianKillOutbox
{
    [Serializable]
    public sealed class Entry
    {
        /// <summary>同じ player の producer stream 内でだけ単調な、progress watermark 用連番。</summary>
        public long PlayerSequence { get; set; }
        /// <summary>
        /// user の stream retirement 後にも old retry を新しい sequence と衝突させない不透明 ID。
        /// Gateway の durable guardian ledger key にも含める。
        /// </summary>
        public string PlayerStreamId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public string ZoneName { get; set; } = string.Empty;
        public string ServerInstanceKey { get; set; } = string.Empty;
        /// <summary>Zone 名と instance key から構成される、outbox の stable producer identity。</summary>
        public string ProducerInstanceId { get; set; } = string.Empty;
        /// <summary>撃破時点の ZoneManager 登録 ID。再 bind 後も operation identity を変えない。</summary>
        public string OriginZoneManagerId { get; set; } = string.Empty;
        public string PlayerUserId { get; set; } = string.Empty;
        public int EnemyEntityId { get; set; }
        public int SpawnGeneration { get; set; }
        public int KillerEntityId { get; set; }
        public int AttemptCount { get; set; }
        public long NextAttemptUnixMilliseconds { get; set; }
    }

    private sealed class Document
    {
        public long NextSequence { get; set; } = 1;
        // 旧ファイルを読めるよう残す。新規 persist は PlayerStreams を正本にする。
        public Dictionary<string, long> NextPlayerSequences { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, PlayerStreamState> PlayerStreams { get; set; } = new(StringComparer.Ordinal);
        public List<Entry> Pending { get; set; } = new();
    }

    [Serializable]
    private sealed class PlayerStreamState
    {
        public string StreamId { get; set; } = string.Empty;
        public long NextSequence { get; set; } = 1;
        public long LastTouchedUnixMilliseconds { get; set; }

        public PlayerStreamState Clone() => new()
        {
            StreamId = StreamId,
            NextSequence = NextSequence,
            LastTouchedUnixMilliseconds = LastTouchedUnixMilliseconds,
        };
    }

    private const int MaximumBackoffSeconds = 30;
    // 4096 は永続 metadata の上限であり、ユーザー数の上限ではない。pending が無い（既に
    // ACK 済み）stream だけを LRU retire し、新 stream ID を発行して sequence を再利用しない。
    internal const int MaximumPlayerSequenceStreams = 4096;
    private readonly string _path;
    private readonly List<Entry> _pending;
    private readonly Dictionary<string, PlayerStreamState> _playerStreams;
    private long _nextSequence;

    private GuardianKillOutbox(string path, List<Entry> pending, long nextSequence,
        Dictionary<string, PlayerStreamState> playerStreams, bool isOperational)
    {
        _path = path;
        _pending = pending.OrderBy(entry => entry.Sequence).ToList();
        _nextSequence = nextSequence;
        _playerStreams = playerStreams;
        IsOperational = isOperational;
    }

    /// <summary>破損を検知した outbox は quarantine 成否にかかわらず、手動復旧まで fail-closed にする。</summary>
    public bool IsOperational { get; }
    public IReadOnlyList<Entry> Pending => _pending;

    public static GuardianKillOutbox Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("An outbox path is required.", nameof(path));

        if (!File.Exists(path))
            return new GuardianKillOutbox(path, new List<Entry>(), 1,
                new Dictionary<string, PlayerStreamState>(StringComparer.Ordinal), isOperational: true);

        try
        {
            string json = File.ReadAllText(path);
            Document? document = JsonSerializer.Deserialize<Document>(json);
            if (document is null)
                throw new InvalidDataException("Guardian kill outbox is empty.");

            bool normalized = NormalizeLegacyStreams(document);
            bool retiredStreams = RetireAcknowledgedStreamsToCapacity(document);
            Validate(document);
            // legacy metadata を残すと次の restart で retire 済み stream が復活するため、
            // normalization/capacity enforcement 自体を durable にしてから operational にする。
            if (normalized || retiredStreams)
                PersistDocument(path, document);
            return new GuardianKillOutbox(path, document.Pending, document.NextSequence,
                document.PlayerStreams, isOperational: true);
        }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException ||
                                         exception is JsonException || exception is InvalidDataException)
        {
            _ = TryQuarantine(path);
            return new GuardianKillOutbox(path, new List<Entry>(), 1,
                new Dictionary<string, PlayerStreamState>(StringComparer.Ordinal), isOperational: false);
        }
    }

    /// <summary>append が durable になった場合だけ戻る。失敗時は呼び出し側が Gateway へ送ってはならない。</summary>
    public Entry Append(
        string zoneName,
        string serverInstanceKey,
        string producerInstanceId,
        string originZoneManagerId,
        string playerUserId,
        int enemyEntityId,
        int spawnGeneration,
        int killerEntityId,
        DateTime utcNow)
    {
        EnsureOperational();
        if (string.IsNullOrWhiteSpace(zoneName) || string.IsNullOrWhiteSpace(serverInstanceKey) ||
            string.IsNullOrWhiteSpace(originZoneManagerId) ||
            string.IsNullOrWhiteSpace(producerInstanceId) ||
            string.IsNullOrWhiteSpace(playerUserId) ||
            enemyEntityId < 0 || spawnGeneration <= 0 || killerEntityId < 0)
        {
            throw new ArgumentException("Guardian kill outbox entry is invalid.");
        }

        long nowMilliseconds = new DateTimeOffset(utcNow).ToUnixTimeMilliseconds();
        bool createdStream = false;
        PlayerStreamState? previousState = null;
        KeyValuePair<string, PlayerStreamState>? retiredState = null;
        if (!_playerStreams.TryGetValue(playerUserId, out PlayerStreamState? stream))
        {
            if (_playerStreams.Count >= MaximumPlayerSequenceStreams)
                retiredState = RetireLeastRecentlyUsedAcknowledgedStream();

            stream = new PlayerStreamState
            {
                StreamId = Guid.NewGuid().ToString("N"),
                NextSequence = 1,
                LastTouchedUnixMilliseconds = nowMilliseconds,
            };
            _playerStreams[playerUserId] = stream;
            createdStream = true;
        }
        else
        {
            previousState = stream.Clone();
        }

        long playerSequence = stream.NextSequence;
        var entry = new Entry
        {
            PlayerSequence = playerSequence,
            PlayerStreamId = stream.StreamId,
            Sequence = _nextSequence,
            ZoneName = zoneName,
            ServerInstanceKey = serverInstanceKey,
            ProducerInstanceId = producerInstanceId,
            OriginZoneManagerId = originZoneManagerId,
            PlayerUserId = playerUserId,
            EnemyEntityId = enemyEntityId,
            SpawnGeneration = spawnGeneration,
            KillerEntityId = killerEntityId,
            NextAttemptUnixMilliseconds = nowMilliseconds,
        };
        _pending.Add(entry);
        stream.NextSequence = playerSequence + 1;
        stream.LastTouchedUnixMilliseconds = nowMilliseconds;
        try
        {
            Persist(_nextSequence + 1);
            _nextSequence++;
            return entry;
        }
        catch
        {
            _pending.Remove(entry);
            if (createdStream)
                _playerStreams.Remove(playerUserId);
            else
                _playerStreams[playerUserId] = previousState!;
            if (retiredState.HasValue)
                _playerStreams[retiredState.Value.Key] = retiredState.Value.Value;
            throw;
        }
    }

    /// <summary>この instance 固有ストア内で Gateway の成功 ack sequence と一致した entry だけを取り除く。</summary>
    public bool Ack(string producerInstanceId, long sequence)
    {
        EnsureOperational();
        if (string.IsNullOrWhiteSpace(producerInstanceId))
            return false;
        int index = _pending.FindIndex(entry => entry.Sequence == sequence &&
            string.Equals(entry.ProducerInstanceId, producerInstanceId, StringComparison.Ordinal));
        if (index < 0)
            return false;

        Entry entry = _pending[index];
        _pending.RemoveAt(index);
        PlayerStreamState? previousState = _playerStreams.TryGetValue(entry.PlayerUserId, out PlayerStreamState? stream)
            ? stream.Clone() : null;
        if (stream != null)
            stream.LastTouchedUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            Persist(_nextSequence);
            return true;
        }
        catch
        {
            _pending.Insert(index, entry);
            if (previousState != null)
                _playerStreams[entry.PlayerUserId] = previousState;
            throw;
        }
    }

    /// <summary>現在送ってよい entry を sequence 順で返す。</summary>
    public IReadOnlyList<Entry> GetDue(DateTime utcNow)
    {
        if (!IsOperational)
            return Array.Empty<Entry>();

        long now = new DateTimeOffset(utcNow).ToUnixTimeMilliseconds();
        return _pending.Where(entry => entry.NextAttemptUnixMilliseconds <= now)
            .OrderBy(entry => entry.Sequence)
            .ToArray();
    }

    /// <summary>送信前に retry 状態を durable にする。送信直後に Zone が落ちても restart 後に再送できる。</summary>
    public void MarkAttempt(long sequence, DateTime utcNow)
    {
        EnsureOperational();
        Entry? entry = _pending.FirstOrDefault(candidate => candidate.Sequence == sequence);
        if (entry is null)
            return;

        int previousAttemptCount = entry.AttemptCount;
        long previousNextAttempt = entry.NextAttemptUnixMilliseconds;
        entry.AttemptCount++;
        int exponent = Math.Min(entry.AttemptCount - 1, 5);
        long delayMilliseconds = Math.Min(MaximumBackoffSeconds * 1000L, 1000L << exponent);
        entry.NextAttemptUnixMilliseconds = new DateTimeOffset(utcNow).ToUnixTimeMilliseconds() + delayMilliseconds;
        try
        {
            Persist(_nextSequence);
        }
        catch
        {
            entry.AttemptCount = previousAttemptCount;
            entry.NextAttemptUnixMilliseconds = previousNextAttempt;
            throw;
        }
    }

    private KeyValuePair<string, PlayerStreamState> RetireLeastRecentlyUsedAcknowledgedStream()
    {
        HashSet<string> pendingUsers = _pending.Select(entry => entry.PlayerUserId).ToHashSet(StringComparer.Ordinal);
        string? retireUserId = _playerStreams
            .Where(pair => !pendingUsers.Contains(pair.Key))
            .OrderBy(pair => pair.Value.LastTouchedUnixMilliseconds)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .FirstOrDefault();
        if (retireUserId == null)
            throw new InvalidOperationException("Guardian player sequence stream capacity has no acknowledged stream to retire.");

        PlayerStreamState state = _playerStreams[retireUserId];
        _playerStreams.Remove(retireUserId);
        return new KeyValuePair<string, PlayerStreamState>(retireUserId, state);
    }

    private static bool NormalizeLegacyStreams(Document document)
    {
        bool changed = false;
        document.PlayerStreams ??= new Dictionary<string, PlayerStreamState>(StringComparer.Ordinal);
        document.NextPlayerSequences ??= new Dictionary<string, long>(StringComparer.Ordinal);
        foreach ((string userId, long nextSequence) in document.NextPlayerSequences)
        {
            if (!document.PlayerStreams.ContainsKey(userId))
            {
                document.PlayerStreams[userId] = new PlayerStreamState
                {
                    StreamId = "legacy-" + userId,
                    NextSequence = nextSequence,
                };
                changed = true;
            }
        }
        if (document.NextPlayerSequences.Count > 0)
        {
            // PlayerStreams へ移した legacy metadata は persist しない。そうしないと
            // LRU retirement 後の Load で retired stream が再作成される。
            document.NextPlayerSequences.Clear();
            changed = true;
        }
        foreach (Entry entry in document.Pending ?? new List<Entry>())
        {
            if (!document.PlayerStreams.TryGetValue(entry.PlayerUserId, out PlayerStreamState? stream))
            {
                stream = new PlayerStreamState
                {
                    StreamId = "legacy-" + entry.PlayerUserId,
                    NextSequence = entry.PlayerSequence + 1,
                };
                document.PlayerStreams[entry.PlayerUserId] = stream;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(entry.PlayerStreamId))
            {
                entry.PlayerStreamId = stream.StreamId;
                changed = true;
            }
            long nextSequence = Math.Max(stream.NextSequence, entry.PlayerSequence + 1);
            if (nextSequence != stream.NextSequence)
            {
                stream.NextSequence = nextSequence;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// 永続 document が旧形式または過去の不具合で上限を超えていても、未 ACK entry を
    /// 捨てずに済む acknowledged LRU だけを retire する。候補がなければ fail-closed にする。
    /// </summary>
    private static bool RetireAcknowledgedStreamsToCapacity(Document document)
    {
        if (document.PlayerStreams == null)
            return false;

        var pendingUsers = new HashSet<string>(
            (document.Pending ?? new List<Entry>()).Select(entry => entry.PlayerUserId),
            StringComparer.Ordinal);
        bool retired = false;
        while (document.PlayerStreams.Count > MaximumPlayerSequenceStreams)
        {
            string? retireUserId = document.PlayerStreams
                .Where(pair => !pendingUsers.Contains(pair.Key))
                .OrderBy(pair => pair.Value.LastTouchedUnixMilliseconds)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key)
                .FirstOrDefault();
            if (retireUserId == null)
            {
                throw new InvalidDataException(
                    "Guardian player sequence stream capacity has no acknowledged stream to retire.");
            }

            document.PlayerStreams.Remove(retireUserId);
            retired = true;
        }
        return retired;
    }

    private static void Validate(Document document)
    {
        if (document.NextSequence < 1 || document.Pending is null || document.PlayerStreams is null ||
            document.PlayerStreams.Count > MaximumPlayerSequenceStreams)
            throw new InvalidDataException("Guardian kill outbox document is invalid.");

        long maximumSequence = 0;
        var seenSequences = new HashSet<long>();
        var maximumPlayerSequences = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (Entry entry in document.Pending)
        {
            if (entry.Sequence < 1 || entry.PlayerSequence < 1 || string.IsNullOrWhiteSpace(entry.PlayerStreamId) || !seenSequences.Add(entry.Sequence) ||
                string.IsNullOrWhiteSpace(entry.ZoneName) || string.IsNullOrWhiteSpace(entry.ServerInstanceKey) ||
                string.IsNullOrWhiteSpace(entry.ProducerInstanceId) ||
                string.IsNullOrWhiteSpace(entry.OriginZoneManagerId) ||
                string.IsNullOrWhiteSpace(entry.PlayerUserId) ||
                entry.EnemyEntityId < 0 || entry.SpawnGeneration <= 0 || entry.KillerEntityId < 0 ||
                entry.AttemptCount < 0 || entry.NextAttemptUnixMilliseconds < 0)
            {
                throw new InvalidDataException("Guardian kill outbox entry is invalid.");
            }
            maximumSequence = Math.Max(maximumSequence, entry.Sequence);
            maximumPlayerSequences[entry.PlayerUserId] = Math.Max(
                maximumPlayerSequences.GetValueOrDefault(entry.PlayerUserId), entry.PlayerSequence);
        }

        if (document.NextSequence <= maximumSequence)
            throw new InvalidDataException("Guardian kill outbox sequence regressed.");

        foreach ((string userId, PlayerStreamState stream) in document.PlayerStreams)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(stream.StreamId) || stream.NextSequence < 1 ||
                stream.NextSequence <= maximumPlayerSequences.GetValueOrDefault(userId))
            {
                throw new InvalidDataException("Guardian kill outbox player sequence regressed.");
            }
        }
        if (maximumPlayerSequences.Keys.Any(userId => !document.PlayerStreams.ContainsKey(userId)))
            throw new InvalidDataException("Guardian kill outbox player sequence is missing.");
    }

    private void Persist(long nextSequence)
    {
        PersistDocument(_path, new Document
        {
            NextSequence = nextSequence,
            PlayerStreams = _playerStreams,
            Pending = _pending,
        });
    }

    private static void PersistDocument(string path, Document document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        string temporaryPath = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(document);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
                File.Replace(temporaryPath, path, destinationBackupFileName: null);
            else
                File.Move(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool TryQuarantine(string path)
    {
        try
        {
            string quarantinePath = path + ".corrupt." + DateTime.UtcNow.Ticks + "." + Guid.NewGuid().ToString("N");
            File.Move(path, quarantinePath);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void EnsureOperational()
    {
        if (!IsOperational)
            throw new InvalidOperationException("Guardian kill outbox is fail-closed after quarantine failed.");
    }
}
