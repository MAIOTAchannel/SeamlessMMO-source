#nullable enable
using LiteNetLib.Utils;

namespace Seamless.BotClient;
internal sealed class UnknownPacketException(ulong hash) : Exception
{
    public ulong Hash { get; } = hash;
}

internal sealed class BotPacketProcessor : NetPacketProcessor
{
    private readonly HashSet<ulong> _registered = [];
    private readonly HashSet<ulong> _reported = [];
    private SubscribeDelegate? _checkedRejection;
    public void Register<T>(Action<T> handler)
        where T : class, new()
    {
        if (typeof(T) == typeof(SessionRejectedPacket))
        {
            var serializer = new NetSerializer();
            _checkedRejection = (reader, _) =>
            {
                var packet = new T();
                if (!serializer.Deserialize(reader, packet))
                    throw new ParseException("Malformed rejection packet");
                handler(packet);
            };
        }
        else
        {
            SubscribeReusable(handler);
        }
        _registered.Add(GetHash<T>());
    }

    protected override SubscribeDelegate GetCallbackFromData(NetDataReader reader)
    {
        if (reader.AvailableBytes >= sizeof(ulong))
        {
            ulong hash = reader.PeekULong();
            if (hash == GetHash<SessionRejectedPacket>() && _checkedRejection != null)
            {
                reader.GetULong();
                return _checkedRejection;
            }
            if (!_registered.Contains(hash))
                throw new UnknownPacketException(hash);
        }

        return base.GetCallbackFromData(reader);
    }

    public void ReportUnknown(UnknownPacketException error)
    {
        if (_reported.Add(error.Hash))
            Console.Error.WriteLine($"Unknown packet hash: {error.Hash:X16}");
    }
}
