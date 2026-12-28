using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Seamless.Shared;

/// <summary>
/// Emits single-line typed <c>seamless.v1</c> JSON events to stdout for Fluent Bit ingestion.
/// </summary>
public static class StructuredEventLog
{
    public const string SchemaVersion = "seamless.v1";

    private static readonly string[] ForbiddenKeyFragments =
    [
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
    ];

    public static string ResolveServerId(string prefix, params string[] envVarNames)
    {
        foreach (var name in envVarNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return Sanitize(value);
            }
        }

        var host = Environment.GetEnvironmentVariable("HOSTNAME");
        if (!string.IsNullOrWhiteSpace(host))
        {
            return Sanitize(host);
        }

        var machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine))
        {
            return Sanitize($"{prefix}-{machine}");
        }

        return Sanitize(prefix);
    }

    public static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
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
        string? playerId = null,
        string? subjectPlayerId = null,
        string? operationId = null,
        string? sessionId = null,
        string? zoneId = null,
        string? actor = null,
        Guid? eventId = null,
        DateTimeOffset? timestampUtc = null,
        Action<Utf8JsonWriter>? writeExtraFields = null)
    {
        if (level != "normal" && level != "full")
        {
            throw new ArgumentException($"Unsupported event level '{level}'.", nameof(level));
        }

        var resolvedId = eventId ?? Guid.NewGuid();
        var resolvedTs = (timestampUtc ?? DateTimeOffset.UtcNow)
            .ToUniversalTime()
            .ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

        using var buffer = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("seamlessEvent", true);
            writer.WriteString("eventSchema", SchemaVersion);
            writer.WriteString("eventId", resolvedId.ToString("D"));
            writer.WriteString("ts", resolvedTs);
            writer.WriteString("level", level);
            writer.WriteString("source", Sanitize(source));
            writer.WriteString("serverId", Sanitize(serverId));
            writer.WriteString("event", Sanitize(eventName));
            writer.WriteString("outcome", Sanitize(outcome));

            WriteOptionalString(writer, "playerId", playerId);
            WriteOptionalString(writer, "subjectPlayerId", subjectPlayerId);
            WriteOptionalString(writer, "operationId", operationId);
            WriteOptionalString(writer, "sessionId", sessionId);
            WriteOptionalString(writer, "zoneId", zoneId);
            WriteOptionalString(writer, "actor", actor);

            writeExtraFields?.Invoke(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static void WriteNormal(
        string source,
        string serverId,
        string eventName,
        string outcome,
        string? playerId = null,
        string? subjectPlayerId = null,
        string? operationId = null,
        string? sessionId = null,
        string? zoneId = null,
        string? actor = null,
        Guid? eventId = null,
        DateTimeOffset? timestampUtc = null,
        Action<Utf8JsonWriter>? writeExtraFields = null,
        Action<string>? sink = null)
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
            writeExtraFields);
        (sink ?? Console.WriteLine)(line);
    }

    public static void WriteSafeString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        AssertSafeKey(propertyName);
        if (!string.IsNullOrEmpty(value))
        {
            writer.WriteString(propertyName, Sanitize(value));
        }
    }

    public static void WriteSafeNumber(Utf8JsonWriter writer, string propertyName, long value)
    {
        AssertSafeKey(propertyName);
        writer.WriteNumber(propertyName, value);
    }

    public static void WriteSafeNumber(Utf8JsonWriter writer, string propertyName, double value)
    {
        AssertSafeKey(propertyName);
        writer.WriteNumber(propertyName, value);
    }

    public static void WriteSafeBoolean(Utf8JsonWriter writer, string propertyName, bool value)
    {
        AssertSafeKey(propertyName);
        writer.WriteBoolean(propertyName, value);
    }

    public static void AssertSafeKey(string propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            throw new ArgumentException("Property name must not be empty.", nameof(propertyName));
        }

        foreach (var fragment in ForbiddenKeyFragments)
        {
            if (propertyName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Forbidden secret-like property name '{propertyName}'.", nameof(propertyName));
            }
        }
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            writer.WriteString(key, Sanitize(value));
        }
    }
}
