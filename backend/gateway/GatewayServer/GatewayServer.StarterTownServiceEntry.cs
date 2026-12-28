using System;
using System.Collections.Generic;
using LiteNetLib;
using NetworkPackets.StarterTown;
using Seamless.Gameplay;

namespace GatewayServer
{
    internal partial class GateWayServer
    {
        private const int MaximumPendingStarterTownServiceEntries = 256;
        private static readonly TimeSpan StarterTownServiceEntryDeadline = TimeSpan.FromSeconds(5);
        private static readonly Dictionary<string, PendingStarterTownServiceEntry> PendingStarterTownServiceEntries =
            new(StringComparer.Ordinal);

        private sealed class PendingStarterTownServiceEntry
        {
            public GatewaySession Session;
            public ZoneConnection Zone;
            public StarterTownServiceValidateRequestPacket Request;
            public DateTime DeadlineUtc;
        }

        private static void OnStarterTownServiceEnterRequest(StarterTownServiceEnterRequestPacket request, NetPeer clientPeer)
        {
            ExpireStarterTownServiceEntries();
            if (request == null || clientPeer == null ||
                !SessionsByClient.TryGetValue(clientPeer, out GatewaySession session) ||
                !IsCurrentStarterTownServiceSession(session, clientPeer, out ZoneConnection zone))
                return;

            if (!StarterTownGameplayCatalog.IsEnabled() ||
                !Guid.TryParseExact(request.RequestId, "D", out _) ||
                request.PointId == null || request.PointId.Length is 0 or > 96 ||
                !string.Equals(request.SessionId, session.SessionId, StringComparison.Ordinal) ||
                request.ZoneId != zone.ZoneId ||
                !string.Equals(request.BootLifecycleId, zone.BootLifecycleId, StringComparison.Ordinal) ||
                !string.Equals(request.BindingNonce, session.CurrentZoneBindingNonce, StringComparison.Ordinal) ||
                !StarterTownGameplayCatalog.TryGetService(request.PointId, out StarterTownGameplayCatalog.Point point) ||
                point.OwnerZoneId != zone.ZoneId ||
                !string.Equals(point.OwnerZoneName, zone.ZoneName, StringComparison.Ordinal) ||
                PendingStarterTownServiceEntries.ContainsKey(request.RequestId) ||
                PendingStarterTownServiceEntries.Count >= MaximumPendingStarterTownServiceEntries)
            {
                SendStarterTownServiceRefusal(session, request, "NotAvailable");
                return;
            }

            var validation = new StarterTownServiceValidateRequestPacket
            {
                SessionId = session.SessionId,
                RequestId = request.RequestId,
                PointId = request.PointId,
                TransferGeneration = session.CurrentTransferSequence,
                ZoneId = zone.ZoneId,
                ZoneName = zone.ZoneName,
                ZoneManagerId = zone.ZoneManagerId,
                ZoneGeneration = zone.ZoneGeneration,
                BootLifecycleId = zone.BootLifecycleId,
                BindingNonce = session.CurrentZoneBindingNonce,
            };
            PendingStarterTownServiceEntries.Add(request.RequestId, new PendingStarterTownServiceEntry
            {
                Session = session,
                Zone = zone,
                Request = validation,
                DeadlineUtc = DateTime.UtcNow + StarterTownServiceEntryDeadline,
            });
            if (!SendControl(zone.Peer, validation))
            {
                PendingStarterTownServiceEntries.Remove(request.RequestId);
                SendStarterTownServiceRefusal(session, request, "ZoneUnavailable");
            }
        }

        private static void OnStarterTownServiceValidateResult(StarterTownServiceValidateResultPacket result, NetPeer zonePeer)
        {
            ExpireStarterTownServiceEntries();
            if (result == null || zonePeer == null || string.IsNullOrEmpty(result.RequestId) ||
                !PendingStarterTownServiceEntries.TryGetValue(result.RequestId, out PendingStarterTownServiceEntry pending))
                return;

            StarterTownServiceValidateRequestPacket request = pending.Request;
            if (!ReferenceEquals(zonePeer, pending.Zone.Peer) ||
                !IsCurrentZoneRegistration(pending.Zone) ||
                !IsCurrentStarterTownServiceSession(pending.Session, pending.Session.ClientPeer, out ZoneConnection currentZone) ||
                !ReferenceEquals(currentZone, pending.Zone) ||
                pending.Session.CurrentTransferSequence != request.TransferGeneration ||
                !string.Equals(pending.Session.CurrentZoneBindingNonce, request.BindingNonce, StringComparison.Ordinal) ||
                !SameStarterTownServiceValidation(request, result))
                return;

            PendingStarterTownServiceEntries.Remove(result.RequestId);
            SendControl(pending.Session.ClientPeer, new StarterTownServiceEnterResultPacket
            {
                SessionId = request.SessionId,
                RequestId = request.RequestId,
                PointId = request.PointId,
                ZoneId = request.ZoneId,
                BootLifecycleId = request.BootLifecycleId,
                BindingNonce = request.BindingNonce,
                Accepted = result.Accepted,
                Reason = result.Accepted ? string.Empty : "NotAvailable",
            });
        }

        private static bool IsCurrentStarterTownServiceSession(GatewaySession session, NetPeer clientPeer, out ZoneConnection zone)
        {
            zone = null;
            if (session == null || clientPeer == null ||
                !SessionsByClient.TryGetValue(clientPeer, out GatewaySession indexedByPeer) ||
                !ReferenceEquals(indexedByPeer, session) ||
                !Sessions.TryGetSession(session.SessionId, out GatewaySession indexedById) ||
                !ReferenceEquals(indexedById, session) ||
                session.ZonePeer == null || session.IsTransferPending ||
                session.IsAwaitingZoneBindingAcknowledgement ||
                string.IsNullOrEmpty(session.CurrentZoneBindingNonce) ||
                !ZonesByPeer.TryGetValue(session.ZonePeer, out zone) ||
                !IsCurrentZoneRegistration(zone) ||
                zone.ZoneId != session.CurrentZoneId ||
                !string.Equals(zone.ZoneName, session.CurrentZoneName, StringComparison.Ordinal) ||
                !string.Equals(zone.ZoneManagerId, session.CurrentZoneManagerId, StringComparison.Ordinal) ||
                !StarterTownGameplayCatalog.IsStarterTownZone(zone.ZoneName))
                return false;
            return true;
        }

        private static bool SameStarterTownServiceValidation(
            StarterTownServiceValidateRequestPacket request, StarterTownServiceValidateResultPacket result)
            => string.Equals(request.SessionId, result.SessionId, StringComparison.Ordinal) &&
               string.Equals(request.RequestId, result.RequestId, StringComparison.Ordinal) &&
               string.Equals(request.PointId, result.PointId, StringComparison.Ordinal) &&
               request.TransferGeneration == result.TransferGeneration &&
               request.ZoneId == result.ZoneId &&
               string.Equals(request.ZoneName, result.ZoneName, StringComparison.Ordinal) &&
               string.Equals(request.ZoneManagerId, result.ZoneManagerId, StringComparison.Ordinal) &&
               request.ZoneGeneration == result.ZoneGeneration &&
               string.Equals(request.BootLifecycleId, result.BootLifecycleId, StringComparison.Ordinal) &&
               string.Equals(request.BindingNonce, result.BindingNonce, StringComparison.Ordinal);

        private static void SendStarterTownServiceRefusal(
            GatewaySession session, StarterTownServiceEnterRequestPacket request, string reason)
        {
            if (session == null || request == null) return;
            SendControl(session.ClientPeer, new StarterTownServiceEnterResultPacket
            {
                SessionId = session.SessionId,
                RequestId = request.RequestId ?? string.Empty,
                PointId = request.PointId ?? string.Empty,
                ZoneId = request.ZoneId,
                BootLifecycleId = request.BootLifecycleId ?? string.Empty,
                BindingNonce = request.BindingNonce ?? string.Empty,
                Accepted = false,
                Reason = reason,
            });
        }

        private static void ExpireStarterTownServiceEntries()
        {
            if (PendingStarterTownServiceEntries.Count == 0) return;
            DateTime now = DateTime.UtcNow;
            var expired = new List<string>();
            foreach (KeyValuePair<string, PendingStarterTownServiceEntry> item in PendingStarterTownServiceEntries)
                if (item.Value.DeadlineUtc <= now) expired.Add(item.Key);
            foreach (string requestId in expired)
                PendingStarterTownServiceEntries.Remove(requestId);
        }

        // Called from the Gateway main tick so a silent Zone cannot retain pending entries.
        private static void TickStarterTownServiceEntries() => ExpireStarterTownServiceEntries();
    }
}
