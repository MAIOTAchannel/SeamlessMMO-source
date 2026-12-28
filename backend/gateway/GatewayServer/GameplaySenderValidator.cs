using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using NetworkPackets.Movement;

namespace GatewayServer;

/// <summary>Relay 前に、全要求の entity が送信セッションに属することを確認します。</summary>
public static class GameplaySenderValidator
{
    public delegate bool EntityTargetResolver(int entityId, out int targetEntityId);

    public static bool IsAuthorized(byte[] data, int offset, int length, Func<int, bool> ownsEntity) =>
        TryAuthorizeAndTranslate(
            data,
            offset,
            length,
            (int entityId, out int targetEntityId) =>
            {
                targetEntityId = entityId;
                return ownsEntity(entityId);
            },
            out _);

    public static bool TryAuthorizeAndTranslate(
        byte[] data,
        int offset,
        int length,
        EntityTargetResolver resolveEntity,
        out byte[]? rewrittenPayload)
    {
        rewrittenPayload = null;
        if (length <= 0 || offset < 0 || offset > data.Length - length) return false;
        bool valid = true;
        bool translated = false;
        int count = 0;
        var processor = new NetPacketProcessor();
        var canonical = new NetDataWriter();
        var translatedWriter = new NetDataWriter();
        int CheckAndTranslate(int entityId)
        {
            count++;
            if (!resolveEntity(entityId, out int targetEntityId))
            {
                valid = false;
                return entityId;
            }
            if (targetEntityId != entityId)
                translated = true;
            return targetEntityId;
        }
        processor.SubscribeReusable<MoveInputPacket>(p =>
        {
            processor.Write(canonical, p);
            p.EntityId = CheckAndTranslate(p.EntityId);
            processor.Write(translatedWriter, p);
        });
        processor.SubscribeReusable<AttackRequestPacket>(p =>
        {
            processor.Write(canonical, p);
            p.EntityId = CheckAndTranslate(p.EntityId);
            processor.Write(translatedWriter, p);
        });
        processor.SubscribeReusable<DodgeRequestPacket>(p =>
        {
            processor.Write(canonical, p);
            p.EntityId = CheckAndTranslate(p.EntityId);
            processor.Write(translatedWriter, p);
        });
        processor.SubscribeReusable<PlayerInterestSettingsPacket>(p =>
        {
            processor.Write(canonical, p);
            p.EntityId = CheckAndTranslate(p.EntityId);
            processor.Write(translatedWriter, p);
        });
        try
        {
            processor.ReadAllPackets(new NetDataReader(data, offset, offset + length));
            // Some primitive reads can inspect backing capacity beyond AvailableBytes.
            // Exact canonical bytes also reject truncated or noncanonical payloads.
            bool ok = valid && count > 0 && canonical.Length == length &&
                data.AsSpan(offset, length).SequenceEqual(canonical.Data.AsSpan(0, canonical.Length));
            if (ok && translated)
                rewrittenPayload = translatedWriter.CopyData();
            return ok;
        }
        catch { return false; }
    }
}
