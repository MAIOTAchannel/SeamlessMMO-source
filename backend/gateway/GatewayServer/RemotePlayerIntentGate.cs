using System;
using System.Globalization;
using Seamless.Shared;

namespace GatewayServer;

internal partial class GateWayServer
{
    private static readonly string GatewayLogServerId =
        StructuredEventLog.ResolveServerId("gateway", GatewayIdentity.GatewayIdVariable, "POD_NAME");

    /// <summary>
    /// Emits a non-blocking <c>Zone.Join</c> (<c>seamless.v1</c>) event line to stdout.
    /// Zone admission must never block or fail on logging.
    /// </summary>
    internal static void RecordZoneJoinEvent(GatewaySession session, ZoneConnection zone, Action<string>? sink = null) =>
        RecordZoneJoinEvent(session.UserId, session.SessionId, zone.ZoneId, zone.ZoneName, zone.ZoneGeneration, sink ?? ZoneJoinEventTestSink);

    /// <summary>Test-only output for the admission path's <c>Zone.Join</c> line. Null (stdout) in production.</summary>
    internal static volatile Action<string>? ZoneJoinEventTestSink;

    internal static void RecordZoneJoinEvent(
        string userId,
        string sessionId,
        int zoneId,
        string zoneName,
        long zoneGeneration,
        Action<string>? sink = null)
    {
        try
        {
            StructuredEventLog.WriteNormal(
                source: "gateway",
                serverId: GatewayLogServerId,
                eventName: "Zone.Join",
                outcome: "accepted",
                playerId: userId,
                operationId: Guid.NewGuid().ToString("D"),
                sessionId: sessionId,
                zoneId: zoneId.ToString(CultureInfo.InvariantCulture),
                writeExtraFields: writer =>
                {
                    StructuredEventLog.WriteSafeString(writer, "zoneName", zoneName);
                    StructuredEventLog.WriteSafeNumber(writer, "zoneGeneration", zoneGeneration);
                },
                sink: sink);
        }
        catch
        {
            // Logging failures must never block or abort zone admission.
        }
    }
}
