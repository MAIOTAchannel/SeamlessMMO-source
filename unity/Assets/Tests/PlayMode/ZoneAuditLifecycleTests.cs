using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Seamless.Logging;
using UnityEngine;
using UnityEngine.TestTools;

namespace Seamless.Tests.ZoneAudit
{
    public sealed class ZoneAuditLifecyclePlayModeTests
    {
        [Serializable]
        private sealed class SeamlessEventDto
        {
            public bool seamlessEvent;
            public string eventSchema;
            public string level;
            public string source;
            public string @event;
            public string playerId;
        }

        [UnityTest]
        public IEnumerator SharedEventLogAndFullRegistryWorkWithoutRuntimeLoggingBridge()
        {
            var lines = new List<string>();
            SeamlessEventLog.WriteNormal("zoneserver", "zone-test", "Combat.Damage", "hit", playerId: "p1", sink: lines.Add);

            var registry = new FullTargetRegistry();
            var now = DateTimeOffset.UtcNow;
            registry.SetTargets(new[] { new KeyValuePair<string, DateTimeOffset>("p1", now.AddMinutes(1)) });
            Assert.That(registry.IsActive("p1", now), Is.True);
            Assert.That(registry.IsActive("p1", now.AddMinutes(2)), Is.False);
            SeamlessEventLog.WriteFull("zoneserver", "zone-test", "Zone.TickPosition", "sampled", playerId: "p1", timestampUtc: now, sink: lines.Add);

            Assert.That(lines.Count, Is.EqualTo(2));
            var first = JsonUtility.FromJson<SeamlessEventDto>(lines[0]);
            var second = JsonUtility.FromJson<SeamlessEventDto>(lines[1]);
            Assert.That(first.seamlessEvent, Is.True);
            Assert.That(first.eventSchema, Is.EqualTo("seamless.v1"));
            Assert.That(first.level, Is.EqualTo("normal"));
            Assert.That(first.@event, Is.EqualTo("Combat.Damage"));
            Assert.That(second.level, Is.EqualTo("full"));
            Assert.That(second.@event, Is.EqualTo("Zone.TickPosition"));

            yield return null;
        }
    }
}
