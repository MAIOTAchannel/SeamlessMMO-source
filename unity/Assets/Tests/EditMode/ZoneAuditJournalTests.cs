using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Seamless.Logging;
using UnityEngine;

namespace Seamless.Tests.ZoneAudit
{
    public sealed class ZoneAuditJournalTests
    {
        [Serializable]
        private sealed class SeamlessEventDto
        {
            public bool seamlessEvent;
            public string eventSchema;
            public string eventId;
            public string ts;
            public string level;
            public string source;
            public string serverId;
            public string @event;
            public string outcome;
            public string playerId;
            public string subjectPlayerId;
            public string operationId;
            public string sessionId;
            public int entityId;
            public int amount;
            public int remainingHealth;
            public int maximumHealth;
        }

        [Test]
        public void CombatAuditEmitsSingleLineSeamlessV1JsonForDamageAndDeath()
        {
            var lines = new List<string>();
            var damageEntry = new CombatAuditProjection.Entry
            {
                Operation = "Combat.Damage",
                Outcome = "hit",
                PlayerId = "player-1\nspoof",
                SubjectPlayerId = "player-2",
                OperationId = "op-123",
                EntityId = 42,
                Amount = 15,
                RemainingHealth = 85,
                MaximumHealth = 100,
            };

            ServerCombatSystem.EmitCombatAudit(damageEntry, lines.Add);

            Assert.That(lines.Count, Is.EqualTo(1));
            string line = lines[0];
            Assert.That(line.IndexOf('\n'), Is.LessThan(0));
            Assert.That(line.IndexOf('\r'), Is.LessThan(0));

            var dto = JsonUtility.FromJson<SeamlessEventDto>(line);
            Assert.That(dto.seamlessEvent, Is.True);
            Assert.That(dto.eventSchema, Is.EqualTo("seamless.v1"));
            Assert.That(Guid.TryParseExact(dto.eventId, "D", out _), Is.True);
            Assert.That(Regex.IsMatch(dto.ts ?? "", @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$"), Is.True);
            Assert.That(dto.level, Is.EqualTo("normal"));
            Assert.That(dto.source, Is.EqualTo("zoneserver"));
            Assert.That(dto.@event, Is.EqualTo("Combat.Damage"));
            Assert.That(dto.outcome, Is.EqualTo("hit"));
            Assert.That(dto.playerId, Is.EqualTo("player-1 spoof"));
            Assert.That(dto.subjectPlayerId, Is.EqualTo("player-2"));
            Assert.That(dto.operationId, Is.EqualTo("op-123"));
            Assert.That(dto.entityId, Is.EqualTo(42));
            Assert.That(dto.amount, Is.EqualTo(15));
            Assert.That(dto.remainingHealth, Is.EqualTo(85));
            Assert.That(dto.maximumHealth, Is.EqualTo(100));

            var deathEntry = new CombatAuditProjection.Entry
            {
                Operation = "Combat.Death",
                Outcome = "killed",
                PlayerId = "player-1",
                SubjectPlayerId = "player-2",
                OperationId = "op-124",
                EntityId = 42,
                Amount = 0,
                RemainingHealth = 0,
                MaximumHealth = 100,
            };
            ServerCombatSystem.EmitCombatAudit(deathEntry, lines.Add);
            Assert.That(lines.Count, Is.EqualTo(2));
            var deathDto = JsonUtility.FromJson<SeamlessEventDto>(lines[1]);
            Assert.That(deathDto.@event, Is.EqualTo("Combat.Death"));
            Assert.That(lines[1], Does.Not.Contain("\"amount\""));
        }

        [Test]
        public void TickPositionEmitsOnlyForUnexpiredFullTargets()
        {
            var registry = new FullTargetRegistry();
            var now = new DateTimeOffset(2026, 11, 17, 5, 0, 0, TimeSpan.Zero);
            registry.SetTargets(new[]
            {
                new KeyValuePair<string, DateTimeOffset>("target-active", now.AddMinutes(5)),
                new KeyValuePair<string, DateTimeOffset>("target-expired", now.AddSeconds(-1)),
            });

            var lines = new List<string>();
            Assert.That(ServerMovementSystem.TryEmitTickPositionForPlayer(
                registry, "other-player", "s1", 10, Vector3.one, Vector3.zero, now, lines.Add), Is.False);
            Assert.That(ServerMovementSystem.TryEmitTickPositionForPlayer(
                registry, "target-expired", "s2", 11, Vector3.one, Vector3.zero, now, lines.Add), Is.False);
            Assert.That(ServerMovementSystem.TryEmitTickPositionForPlayer(
                registry, "target-active", "s3", 12, new Vector3(1.5f, 2f, -3f), new Vector3(0f, 0f, 4f), now, lines.Add), Is.True);

            Assert.That(lines.Count, Is.EqualTo(1));
            var dto = JsonUtility.FromJson<SeamlessEventDto>(lines[0]);
            Assert.That(dto.seamlessEvent, Is.True);
            Assert.That(dto.eventSchema, Is.EqualTo("seamless.v1"));
            Assert.That(dto.level, Is.EqualTo("full"));
            Assert.That(dto.source, Is.EqualTo("zoneserver"));
            Assert.That(dto.@event, Is.EqualTo("Zone.TickPosition"));
            Assert.That(dto.playerId, Is.EqualTo("target-active"));
            Assert.That(dto.sessionId, Is.EqualTo("s3"));
            Assert.That(dto.entityId, Is.EqualTo(12));
        }

        [Test]
        public void SecretLikeExtraFieldNamesAreRejected()
        {
            Assert.Throws<ArgumentException>(() => SeamlessEventLog.FormatEvent(
                "normal",
                "zoneserver",
                "zone-1",
                "Combat.Damage",
                "hit",
                populateExtraFields: extra => extra["authToken"] = "should-not-pass"));
        }

        [Test]
        public void FullTargetsFileReloadsEnforcesTtlAndMaxCountAndEmitsChangeEvent()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "full-targets-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var now = new DateTimeOffset(2026, 11, 17, 6, 0, 0, TimeSpan.Zero);
                var tooLongExpiry = now.AddDays(5).ToString("O");
                var shortExpiry = now.AddMinutes(10).ToString("O");
                var expired = now.AddMinutes(-1).ToString("O");

                var targetsJson = "{\"version\":1,\"targets\":[" +
                    "{\"playerId\":\"p1\",\"expiresAtUtc\":\"" + tooLongExpiry + "\"}," +
                    "{\"playerId\":\"p2\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p-expired\",\"expiresAtUtc\":\"" + expired + "\"}," +
                    "{\"playerId\":\"p3\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p4\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p5\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p6\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p7\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p8\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p9\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p10\",\"expiresAtUtc\":\"" + shortExpiry + "\"}," +
                    "{\"playerId\":\"p11-over-limit\",\"expiresAtUtc\":\"" + shortExpiry + "\"}" +
                    "]}";
                System.IO.File.WriteAllText(tempFile, targetsJson);

                var registry = new FullTargetRegistry();
                var events = new List<string>();
                Assert.That(registry.PollFileIfDue(tempFile, now, TimeSpan.FromSeconds(5), events.Add), Is.True);

                // Max 10 active targets; expired and 11th target excluded.
                Assert.That(registry.Count, Is.EqualTo(10));
                Assert.That(registry.IsActive("p1", now), Is.True);
                Assert.That(registry.IsActive("p-expired", now), Is.False);
                Assert.That(registry.IsActive("p11-over-limit", now), Is.False);

                // >24h TTL is clamped to 24h.
                Assert.That(registry.IsActive("p1", now.AddHours(23)), Is.True);
                Assert.That(registry.IsActive("p1", now.AddHours(25)), Is.False);

                // Change event recorded.
                Assert.That(events.Count, Is.EqualTo(1));
                var evt = JsonUtility.FromJson<SeamlessEventDto>(events[0]);
                Assert.That(evt.@event, Is.EqualTo("management.full_targets_changed"));
                Assert.That(evt.level, Is.EqualTo("normal"));
                Assert.That(evt.outcome, Is.EqualTo("applied"));

                // Expired entry stops emitting Zone.TickPosition.
                var tickLines = new List<string>();
                Assert.That(ServerMovementSystem.TryEmitTickPositionForPlayer(
                    registry, "p2", "s2", 2, Vector3.zero, Vector3.zero, now.AddMinutes(11), tickLines.Add), Is.False);
                Assert.That(tickLines.Count, Is.EqualTo(0));
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }
    }
}
