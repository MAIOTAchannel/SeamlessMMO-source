using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Seamless.Logging
{
    /// <summary>
    /// Emits single-line typed <c>seamless.v1</c> JSON events to stdout for Fluent Bit ingestion.
    /// </summary>
    public static class SeamlessEventLog
    {
        public const string SchemaVersion = "seamless.v1";

        private static readonly string[] ForbiddenKeyFragments = new[]
        {
            "password",
            "passwd",
            "token",
            "secret",
            "authorization",
            "cookie",
            "apikey",
            "api_key",
            "privatekey",
            "private_key",
            "credential",
            "rawpacket",
            "raw_packet",
            "connectionstring",
        };

        public static string ResolveServerId(string prefix)
        {
            var pod = Environment.GetEnvironmentVariable("POD_NAME");
            if (!string.IsNullOrWhiteSpace(pod)) return Sanitize(pod);
            var host = Environment.GetEnvironmentVariable("HOSTNAME");
            if (!string.IsNullOrWhiteSpace(host)) return Sanitize(host);
            var machine = Environment.MachineName;
            return string.IsNullOrWhiteSpace(machine) ? Sanitize(prefix) : Sanitize(prefix + "-" + machine);
        }

        public static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch == '\r' || ch == '\n' || ch == '\t')
                {
                    sb.Append(' ');
                }
                else if (!char.IsControl(ch))
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        public static string FormatEvent(
            string level,
            string source,
            string serverId,
            string eventName,
            string outcome,
            string playerId = null,
            string subjectPlayerId = null,
            string operationId = null,
            string sessionId = null,
            string zoneId = null,
            string actor = null,
            Guid? eventId = null,
            DateTimeOffset? timestampUtc = null,
            Action<IDictionary<string, object>> populateExtraFields = null)
        {
            if (level != "normal" && level != "full")
            {
                throw new ArgumentException($"Unsupported event level '{level}'.", nameof(level));
            }

            var resolvedId = eventId ?? Guid.NewGuid();
            var resolvedTs = (timestampUtc ?? DateTimeOffset.UtcNow)
                .ToUniversalTime()
                .ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

            var root = new JObject
            {
                ["seamlessEvent"] = true,
                ["eventSchema"] = SchemaVersion,
                ["eventId"] = resolvedId.ToString("D"),
                ["ts"] = resolvedTs,
                ["level"] = level,
                ["source"] = Sanitize(source),
                ["serverId"] = Sanitize(serverId),
                ["event"] = Sanitize(eventName),
                ["outcome"] = Sanitize(outcome),
            };

            SetOptionalString(root, "playerId", playerId);
            SetOptionalString(root, "subjectPlayerId", subjectPlayerId);
            SetOptionalString(root, "operationId", operationId);
            SetOptionalString(root, "sessionId", sessionId);
            SetOptionalString(root, "zoneId", zoneId);
            SetOptionalString(root, "actor", actor);

            if (populateExtraFields != null)
            {
                var extra = new Dictionary<string, object>(StringComparer.Ordinal);
                populateExtraFields(extra);
                foreach (var kv in extra)
                {
                    AssertSafeKey(kv.Key);
                    root[kv.Key] = kv.Value == null
                        ? JValue.CreateNull()
                        : SanitizeToken(JToken.FromObject(kv.Value));
                }
            }

            return root.ToString(Formatting.None);
        }

        public static void WriteNormal(
            string source,
            string serverId,
            string eventName,
            string outcome,
            string playerId = null,
            string subjectPlayerId = null,
            string operationId = null,
            string sessionId = null,
            string zoneId = null,
            string actor = null,
            Guid? eventId = null,
            DateTimeOffset? timestampUtc = null,
            Action<IDictionary<string, object>> populateExtraFields = null,
            Action<string> sink = null)
        {
            var line = FormatEvent(
                "normal",
                source,
                serverId,
                eventName,
                outcome,
                playerId,
                subjectPlayerId,
                operationId,
                sessionId,
                zoneId,
                actor,
                eventId,
                timestampUtc,
                populateExtraFields);
            (sink ?? Console.WriteLine)(line);
        }

        public static void WriteFull(
            string source,
            string serverId,
            string eventName,
            string outcome,
            string playerId = null,
            string subjectPlayerId = null,
            string operationId = null,
            string sessionId = null,
            string zoneId = null,
            string actor = null,
            Guid? eventId = null,
            DateTimeOffset? timestampUtc = null,
            Action<IDictionary<string, object>> populateExtraFields = null,
            Action<string> sink = null)
        {
            var line = FormatEvent(
                "full",
                source,
                serverId,
                eventName,
                outcome,
                playerId,
                subjectPlayerId,
                operationId,
                sessionId,
                zoneId,
                actor,
                eventId,
                timestampUtc,
                populateExtraFields);
            (sink ?? Console.WriteLine)(line);
        }

        public static void AssertSafeKey(string propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                throw new ArgumentException("Property name must not be empty.", nameof(propertyName));
            }

            for (int i = 0; i < ForbiddenKeyFragments.Length; i++)
            {
                if (propertyName.IndexOf(ForbiddenKeyFragments[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    throw new ArgumentException($"Forbidden secret-like property name '{propertyName}'.", nameof(propertyName));
                }
            }
        }

        private static void SetOptionalString(JObject root, string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                root[key] = Sanitize(value);
            }
        }

        private static JToken SanitizeToken(JToken token)
        {
            if (token == null) return JValue.CreateNull();
            if (token.Type == JTokenType.String)
            {
                return new JValue(Sanitize(token.Value<string>()));
            }
            if (token is JObject obj)
            {
                var clean = new JObject();
                foreach (var prop in obj.Properties())
                {
                    AssertSafeKey(prop.Name);
                    clean[prop.Name] = SanitizeToken(prop.Value);
                }
                return clean;
            }
            if (token is JArray arr)
            {
                var clean = new JArray();
                for (int i = 0; i < arr.Count; i++)
                {
                    clean.Add(SanitizeToken(arr[i]));
                }
                return clean;
            }
            return token;
        }
    }

    /// <summary>
    /// Thread-safe UTC-expiring registry of playerIds enabled for Full-level (<c>Zone.TickPosition</c>) tracing.
    /// </summary>
    public sealed class FullTargetRegistry
    {
        public const int MaxTargets = 10;
        public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(24);
        public static readonly TimeSpan DefaultReloadInterval = TimeSpan.FromSeconds(5);

        private readonly object _gate = new object();
        private Dictionary<string, DateTimeOffset> _targets = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private DateTimeOffset _nextPollUtc = DateTimeOffset.MinValue;
        private DateTime _lastWriteTimeUtc = DateTime.MinValue;
        private long _lastLength = -1;

        public static FullTargetRegistry Shared { get; } = new FullTargetRegistry();

        public bool HasAnyTargets
        {
            get
            {
                lock (_gate)
                {
                    return _targets.Count > 0;
                }
            }
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _targets.Count;
                }
            }
        }

        public void SetTargets(IEnumerable<KeyValuePair<string, DateTimeOffset>> entries)
        {
            var next = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            if (entries != null)
            {
                foreach (var kv in entries)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                    {
                        next[kv.Key.Trim()] = kv.Value.ToUniversalTime();
                    }
                }
            }

            lock (_gate)
            {
                _targets = next;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _targets = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            }
        }

        public bool IsActive(string playerId, DateTimeOffset? nowUtc = null)
        {
            if (string.IsNullOrWhiteSpace(playerId)) return false;
            var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            lock (_gate)
            {
                if (_targets.TryGetValue(playerId, out var expiresAt))
                {
                    return now < expiresAt;
                }
                return false;
            }
        }

        public bool PollFileIfDue(
            string filePath,
            DateTimeOffset? nowUtc = null,
            TimeSpan? reloadInterval = null,
            Action<string> sink = null)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var interval = reloadInterval ?? DefaultReloadInterval;

            lock (_gate)
            {
                if (now < _nextPollUtc) return false;
                _nextPollUtc = now + interval;
            }

            return TryLoadFromFile(filePath, now, sink);
        }

        public bool TryLoadFromFile(string filePath, DateTimeOffset? nowUtc = null, Action<string> sink = null)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

            try
            {
                if (!System.IO.File.Exists(filePath))
                {
                    Dictionary<string, DateTimeOffset> prev;
                    lock (_gate)
                    {
                        if (_targets.Count == 0 && _lastLength == -1) return false;
                        prev = _targets;
                        _targets = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
                        _lastWriteTimeUtc = DateTime.MinValue;
                        _lastLength = -1;
                    }
                    if (prev.Count > 0)
                    {
                        EmitTargetsChanged(prev, new Dictionary<string, DateTimeOffset>(), now, sink);
                    }
                    return true;
                }

                var info = new System.IO.FileInfo(filePath);
                DateTime writeUtc = info.LastWriteTimeUtc;
                long length = info.Length;
                lock (_gate)
                {
                    if (writeUtc == _lastWriteTimeUtc && length == _lastLength)
                    {
                        return false;
                    }
                }

                string raw = System.IO.File.ReadAllText(filePath, Encoding.UTF8);
                var parsed = ParseTargetsJson(raw, now);

                Dictionary<string, DateTimeOffset> previous;
                bool changed;
                lock (_gate)
                {
                    previous = _targets;
                    changed = !TargetsEqual(previous, parsed);
                    _targets = parsed;
                    _lastWriteTimeUtc = writeUtc;
                    _lastLength = length;
                }

                if (changed)
                {
                    EmitTargetsChanged(previous, parsed, now, sink);
                }

                return true;
            }
            catch
            {
                // Preserve last known valid target set if file is unreadable or mid-write.
                return false;
            }
        }

        internal static Dictionary<string, DateTimeOffset> ParseTargetsJson(string json, DateTimeOffset nowUtc)
        {
            var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(json)) return result;

            JObject root;
            using (var sr = new System.IO.StringReader(json))
            using (var reader = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None })
            {
                root = JObject.Load(reader);
            }
            if (!(root["targets"] is JArray arr)) return result;

            DateTimeOffset maxExpiry = nowUtc.ToUniversalTime() + MaxTtl;
            for (int i = 0; i < arr.Count && result.Count < MaxTargets; i++)
            {
                if (!(arr[i] is JObject item)) continue;
                string playerId = item.Value<string>("playerId");
                string expiresRaw = item.Value<string>("expiresAtUtc");
                if (string.IsNullOrWhiteSpace(playerId) || string.IsNullOrWhiteSpace(expiresRaw)) continue;
                if (!DateTimeOffset.TryParse(expiresRaw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expiresAt))
                {
                    continue;
                }

                if (expiresAt <= nowUtc.ToUniversalTime()) continue;
                if (expiresAt > maxExpiry) expiresAt = maxExpiry;
                result[playerId.Trim()] = expiresAt;
            }

            return result;
        }

        private static bool TargetsEqual(Dictionary<string, DateTimeOffset> a, Dictionary<string, DateTimeOffset> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var bVal) || kv.Value != bVal) return false;
            }
            return true;
        }

        private static void EmitTargetsChanged(
            Dictionary<string, DateTimeOffset> previous,
            Dictionary<string, DateTimeOffset> current,
            DateTimeOffset nowUtc,
            Action<string> sink)
        {
            var added = new List<string>();
            var removed = new List<string>();
            foreach (var key in current.Keys)
            {
                if (!previous.ContainsKey(key)) added.Add(key);
            }
            foreach (var key in previous.Keys)
            {
                if (!current.ContainsKey(key)) removed.Add(key);
            }

            SeamlessEventLog.WriteNormal(
                source: "zoneserver",
                serverId: SeamlessEventLog.ResolveServerId("zoneserver"),
                eventName: "management.full_targets_changed",
                outcome: "applied",
                timestampUtc: nowUtc,
                populateExtraFields: extra =>
                {
                    extra["activeCount"] = current.Count;
                    extra["addedCount"] = added.Count;
                    extra["removedCount"] = removed.Count;
                    extra["addedPlayers"] = added.ToArray();
                    extra["removedPlayers"] = removed.ToArray();
                },
                sink: sink);
        }
    }
}
