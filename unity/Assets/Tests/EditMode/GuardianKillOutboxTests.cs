using System;
using System.IO;
using NUnit.Framework;

public sealed class GuardianKillOutboxTests
{
    private string _path = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _path = Path.Combine(Path.GetTempPath(), "guardian-outbox-test-" + Guid.NewGuid().ToString("N") + ".json");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string path in Directory.GetFiles(Path.GetDirectoryName(_path) ?? ".", Path.GetFileName(_path) + "*"))
            File.Delete(path);
    }

    [Test]
    public void PlayerScopedSequence_RemainsContiguousAcrossInterleavedUsersAndRestart()
    {
        GuardianKillOutbox first = GuardianKillOutbox.Load(_path);
        GuardianKillOutbox.Entry a1 = Append(first, "user-a", 1);
        GuardianKillOutbox.Entry b1 = Append(first, "user-b", 2);
        GuardianKillOutbox.Entry a2 = Append(first, "user-a", 3);

        Assert.That(a1.PlayerSequence, Is.EqualTo(1));
        Assert.That(b1.PlayerSequence, Is.EqualTo(1));
        Assert.That(a2.PlayerSequence, Is.EqualTo(2));

        GuardianKillOutbox reloaded = GuardianKillOutbox.Load(_path);
        GuardianKillOutbox.Entry b2 = Append(reloaded, "user-b", 4);
        Assert.That(b2.PlayerSequence, Is.EqualTo(2));
        Assert.That(b2.Sequence, Is.EqualTo(4));
    }

    private static GuardianKillOutbox.Entry Append(GuardianKillOutbox outbox, string userId, int spawnGeneration)
        => outbox.Append("trail", "instance", "trail:instance", "zone-current", userId,
            enemyEntityId: 900, spawnGeneration: spawnGeneration, killerEntityId: 100, utcNow: DateTime.UtcNow);
}
