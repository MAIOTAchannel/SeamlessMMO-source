extern alias gatewayapp;
using LiteNetLib.Utils;
using Xunit;
using Validator = gatewayapp::GatewayServer.GameplaySenderValidator;
using Move = gatewayapp::NetworkPackets.Movement.MoveInputPacket;
using Attack = gatewayapp::NetworkPackets.Combat.AttackRequestPacket;
using Dodge = gatewayapp::NetworkPackets.Combat.DodgeRequestPacket;
using Interest = gatewayapp::NetworkPackets.Entity.PlayerInterestSettingsPacket;

namespace GatewayServer.Tests;

public sealed class GameplaySenderValidatorTests
{
    private static byte[] Encode<T>(T packet) where T : class, new()
    {
        var writer = new NetDataWriter();
        new NetPacketProcessor().Write(writer, packet);
        return writer.CopyData();
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public void OnlyBoundEntityMaySendEachGameplayRequest(int kind)
    {
        byte[] data = kind switch
        {
            1 => Encode(new Move { EntityId = 42 }),
            2 => Encode(new Attack { EntityId = 42 }),
            3 => Encode(new Dodge { EntityId = 42 }),
            _ => Encode(new Interest { EntityId = 42 })
        };
        Assert.True(Validator.IsAuthorized(data, 0, data.Length, id => id == 42));
        Assert.False(Validator.IsAuthorized(data, 0, data.Length, id => id == 99));
    }

    [Fact]
    public void EntireBatchIsRejectedWhenAnyRequestUsesAnotherEntity()
    {
        byte[] data = Encode(new Move { EntityId = 42 }).Concat(Encode(new Attack { EntityId = 99 })).ToArray();
        Assert.False(Validator.IsAuthorized(data, 0, data.Length, id => id == 42));
    }

    [Fact]
    public void UnknownTruncatedAndEmptyPayloadsFailClosed()
    {
        Assert.False(Validator.IsAuthorized(Array.Empty<byte>(), 0, 0, _ => true));
        Assert.False(Validator.IsAuthorized(new byte[8], 0, 8, _ => true));
        byte[] data = Encode(new Move { EntityId = 42 });
        Assert.False(Validator.IsAuthorized(data, 0, data.Length - 1, _ => true));
        byte[] framed = new byte[data.Length + 7];
        data.CopyTo(framed, 7);
        Assert.True(Validator.IsAuthorized(framed, 7, data.Length, id => id == 42));
    }

    [Fact]
    public void TryAuthorizeAndTranslateRewritesPreviousEntityIdWithoutMutatingNonTranslatedPayloads()
    {
        byte[] moveData = Encode(new Move { EntityId = 5, InputX = 0.5f, InputY = -0.25f, IsSprinting = true });
        Assert.True(Validator.TryAuthorizeAndTranslate(
            moveData,
            0,
            moveData.Length,
            (int entityId, out int targetEntityId) =>
            {
                if (entityId == 5) { targetEntityId = 10; return true; }
                targetEntityId = entityId;
                return false;
            },
            out byte[]? rewritten));
        Assert.NotNull(rewritten);

        Move? decoded = null;
        var processor = new NetPacketProcessor();
        processor.SubscribeReusable<Move>(p => decoded = p);
        processor.ReadAllPackets(new NetDataReader(rewritten!, 0, rewritten!.Length));
        Assert.NotNull(decoded);
        Assert.Equal(10, decoded!.EntityId);
        Assert.Equal(0.5f, decoded.InputX);
        Assert.Equal(-0.25f, decoded.InputY);
        Assert.True(decoded.IsSprinting);

        Assert.True(Validator.TryAuthorizeAndTranslate(
            rewritten,
            0,
            rewritten.Length,
            (int entityId, out int targetEntityId) =>
            {
                targetEntityId = entityId;
                return entityId == 10;
            },
            out byte[]? noRewrite));
        Assert.Null(noRewrite);
    }
}
