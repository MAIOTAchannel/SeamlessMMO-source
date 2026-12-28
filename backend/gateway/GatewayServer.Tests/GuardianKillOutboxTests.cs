using System.Text;
using System.Text.Json;

namespace GatewayServerTests;

public sealed class GuardianKillOutboxTests
{
    [Fact]
    public void AppendAttemptAckAndRestart_PreserveAtomicSequenceAndBackoff()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            DateTime now = DateTime.UtcNow;
            GuardianKillOutbox first = GuardianKillOutbox.Load(path);
            GuardianKillOutbox.Entry entry = first.Append("zone-a", "instance-a", "zone-a:instance-a", "manager-before-rebind", "user-a", 71, 3, 19, now);
            Assert.Equal(1, entry.Sequence);

            GuardianKillOutbox afterAppend = GuardianKillOutbox.Load(path);
            GuardianKillOutbox.Entry loaded = Assert.Single(afterAppend.Pending);
            Assert.Equal("user-a", loaded.PlayerUserId);
            Assert.Equal("manager-before-rebind", loaded.OriginZoneManagerId);
            Assert.Equal("zone-a:instance-a", loaded.ProducerInstanceId);
            afterAppend.MarkAttempt(loaded.Sequence, now);

            GuardianKillOutbox afterAttempt = GuardianKillOutbox.Load(path);
            Assert.Empty(afterAttempt.GetDue(now));
            Assert.Single(afterAttempt.GetDue(now.AddSeconds(1)));
            Assert.False(afterAttempt.Ack("other-producer", 1));
            Assert.True(afterAttempt.Ack("zone-a:instance-a", 1));
            Assert.False(afterAttempt.Ack("zone-a:instance-a", 1)); // duplicate Gateway ack は安全な no-op。

            GuardianKillOutbox afterAck = GuardianKillOutbox.Load(path);
            Assert.Empty(afterAck.Pending);
            Assert.Equal(2, afterAck.Append("zone-a", "instance-a", "zone-a:instance-a", "manager-after-rebind", "user-b", 72, 1, 20, now).Sequence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PlayerScopedSequences_AreContiguousAcrossInterleavedUsersAndRestart()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);
            GuardianKillOutbox.Entry a1 = outbox.Append("zone", "instance", "zone:instance", "manager", "user-a", 1, 1, 1, DateTime.UtcNow);
            GuardianKillOutbox.Entry b1 = outbox.Append("zone", "instance", "zone:instance", "manager", "user-b", 2, 2, 2, DateTime.UtcNow);
            GuardianKillOutbox.Entry a2 = outbox.Append("zone", "instance", "zone:instance", "manager", "user-a", 3, 3, 3, DateTime.UtcNow);
            Assert.Equal((1, 1, 2), (a1.PlayerSequence, b1.PlayerSequence, a2.PlayerSequence));

            GuardianKillOutbox reloaded = GuardianKillOutbox.Load(path);
            GuardianKillOutbox.Entry b2 = reloaded.Append("zone", "instance", "zone:instance", "manager", "user-b", 4, 4, 4, DateTime.UtcNow);
            Assert.Equal(2, b2.PlayerSequence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PlayerScopedSequence_RoundTripsBeyondInt32Maximum()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            const long firstLongSequence = (long)int.MaxValue + 1;
            // persisted next sequence is intentionally larger than Int32.MaxValue.
            File.WriteAllText(path,
                "{\"NextSequence\":1,\"NextPlayerSequences\":{\"user-long\":" + firstLongSequence + "},\"Pending\":[]}");

            GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);
            GuardianKillOutbox.Entry first = outbox.Append("zone", "instance", "producer", "manager", "user-long", 1, 1, 1, DateTime.UtcNow);
            Assert.Equal(firstLongSequence, first.PlayerSequence);

            GuardianKillOutbox reloaded = GuardianKillOutbox.Load(path);
            GuardianKillOutbox.Entry next = reloaded.Append("zone", "instance", "producer", "manager", "user-long", 2, 2, 2, DateTime.UtcNow);
            Assert.Equal(firstLongSequence + 1, next.PlayerSequence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PlayerSequenceStreamCapacity_RetiresAcknowledgedLruAndRotatesNewUserStream()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            DateTime now = DateTime.UtcNow;
            var persistedSequences = Enumerable.Range(0, GuardianKillOutbox.MaximumPlayerSequenceStreams)
                .ToDictionary(index => $"user-{index}", _ => 1L);
            persistedSequences["user-0"] = 2;
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                NextSequence = 1,
                NextPlayerSequences = persistedSequences,
                Pending = Array.Empty<GuardianKillOutbox.Entry>(),
            }));
            GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);

            GuardianKillOutbox.Entry rotated =
                outbox.Append("zone", "instance", "producer", "manager", "new-user", 9999, 1, 9999, now);
            Assert.Equal(1, rotated.PlayerSequence);
            Assert.False(string.IsNullOrWhiteSpace(rotated.PlayerStreamId));
            // pending が無い ACK 済み stream だけを retire するので、残った既存 stream の
            // watermark は継続する。新 stream ID を ledger key に含めるため old retry と衝突しない。
            Assert.Equal(1, outbox.Append("zone", "instance", "producer", "manager", "user-4095", 10000, 2, 10000, now).PlayerSequence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LegacyNormalization_OverCapacityRetiresAcknowledgedLruAndPersistsRotatedStreamAcrossRestart()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            var legacySequences = Enumerable.Range(0, GuardianKillOutbox.MaximumPlayerSequenceStreams + 2)
                .ToDictionary(index => $"user-{index:D4}", _ => 1L);
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                NextSequence = 1,
                NextPlayerSequences = legacySequences,
                Pending = Array.Empty<GuardianKillOutbox.Entry>(),
            }));

            GuardianKillOutbox normalized = GuardianKillOutbox.Load(path);
            Assert.True(normalized.IsOperational);
            using (JsonDocument persisted = JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.Equal(GuardianKillOutbox.MaximumPlayerSequenceStreams,
                    persisted.RootElement.GetProperty("PlayerStreams").EnumerateObject().Count());
                Assert.Empty(persisted.RootElement.GetProperty("NextPlayerSequences").EnumerateObject());
                Assert.False(persisted.RootElement.GetProperty("PlayerStreams").TryGetProperty("user-0000", out _));
            }

            GuardianKillOutbox.Entry rotated = normalized.Append(
                "zone", "instance", "producer", "manager", "user-0000", 1, 1, 1, DateTime.UtcNow);
            Assert.Equal(1, rotated.PlayerSequence);
            Assert.NotEqual("legacy-user-0000", rotated.PlayerStreamId);
            Assert.True(normalized.Ack("producer", rotated.Sequence));

            GuardianKillOutbox afterRestart = GuardianKillOutbox.Load(path);
            Assert.True(afterRestart.IsOperational);
            using (JsonDocument persisted = JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.Equal(GuardianKillOutbox.MaximumPlayerSequenceStreams,
                    persisted.RootElement.GetProperty("PlayerStreams").EnumerateObject().Count());
            }
            GuardianKillOutbox.Entry continued = afterRestart.Append(
                "zone", "instance", "producer", "manager", "user-0000", 2, 2, 2, DateTime.UtcNow);
            Assert.Equal(rotated.PlayerStreamId, continued.PlayerStreamId);
            Assert.Equal(2, continued.PlayerSequence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LegacyNormalization_OverCapacityWithOnlyPendingStreamsFailsClosed()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            int streamCount = GuardianKillOutbox.MaximumPlayerSequenceStreams + 1;
            var legacySequences = Enumerable.Range(0, streamCount)
                .ToDictionary(index => $"pending-user-{index:D4}", _ => 2L);
            GuardianKillOutbox.Entry[] pending = Enumerable.Range(0, streamCount)
                .Select(index => new GuardianKillOutbox.Entry
                {
                    PlayerSequence = 1,
                    Sequence = index + 1,
                    ZoneName = "zone",
                    ServerInstanceKey = "instance",
                    ProducerInstanceId = "producer",
                    OriginZoneManagerId = "manager",
                    PlayerUserId = $"pending-user-{index:D4}",
                    EnemyEntityId = index,
                    SpawnGeneration = 1,
                    KillerEntityId = index,
                    NextAttemptUnixMilliseconds = 0,
                })
                .ToArray();
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                NextSequence = (long)streamCount + 1,
                NextPlayerSequences = legacySequences,
                Pending = pending,
            }));

            GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);

            Assert.False(outbox.IsOperational);
            Assert.Empty(outbox.Pending);
            Assert.Single(Directory.GetFiles(directory, "guardian-kill-outbox.json.corrupt.*"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CorruptDocument_IsQuarantinedBeforeNewOutboxIsUsed()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            File.WriteAllText(path, "{not-json", Encoding.UTF8);

            GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);

            Assert.False(outbox.IsOperational);
            Assert.Empty(outbox.Pending);
            Assert.Single(Directory.GetFiles(directory, "guardian-kill-outbox.json.corrupt.*"));
            Assert.Throws<InvalidOperationException>(() =>
                outbox.Append("zone-a", "instance-a", "zone-a:instance-a", "manager-a", "user-a", 71, 1, 19, DateTime.UtcNow));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AppendFailure_DoesNotExposeAnUndurableEntryForSending()
    {
        string directory = CreateTemporaryDirectory();
        string blockedParent = Path.Combine(directory, "not-a-directory");
        string path = Path.Combine(blockedParent, "guardian-kill-outbox.json");
        try
        {
            File.WriteAllText(blockedParent, "block");
            GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);

            Assert.ThrowsAny<IOException>(() =>
                outbox.Append("zone-a", "instance-a", "zone-a:instance-a", "manager-a", "user-a", 71, 1, 19, DateTime.UtcNow));
            Assert.Empty(outbox.Pending);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CorruptDocument_WhenQuarantineCannotMove_FailsClosed()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "guardian-kill-outbox.json");
        try
        {
            File.WriteAllText(path, "{not-json", Encoding.UTF8);
            using (var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                GuardianKillOutbox outbox = GuardianKillOutbox.Load(path);

                Assert.False(outbox.IsOperational);
                Assert.Throws<InvalidOperationException>(() =>
                    outbox.Append("zone-a", "instance-a", "zone-a:instance-a", "manager-a", "user-a", 71, 1, 19, DateTime.UtcNow));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "seamless-guardian-outbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
