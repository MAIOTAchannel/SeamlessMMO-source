using System.Security.Cryptography;
using LiteNetLib.Utils;

namespace StarterTown.RemoteLoad;

internal sealed record PacketFailureDiagnostic(string Scope, byte Channel, int PacketPosition,
    int RemainingBytes, string? KnownPacketName, string? UnknownPrefixSha256,
    string ReasonCode, string ExceptionType);

/// <summary>Capture one failed dispatch boundary without retaining packet contents or exception messages.</summary>
internal sealed class DiagnosticPacketProcessor : NetPacketProcessor
{
    private sealed class Boundary(string scope, byte channel)
    {
        internal readonly string Scope = scope;
        internal readonly byte Channel = channel;
        internal int Position, Remaining;
        internal string? Name, UnknownHash;
    }
    private readonly Dictionary<ulong, string> _receiveNames = [];
    private readonly Dictionary<ulong, SubscribeDelegate> _checkedRejectedReaders = [];
    private Boundary? _boundary;
    internal PacketFailureDiagnostic? FirstFailure { get; private set; }

    internal void RegisterObserved<T>(Action<T> handler) where T : class, new()
    {
        _receiveNames.Add(GetHash<T>(), typeof(T).Name);
        if (typeof(T) == typeof(SessionRejectedPacket))
        {
            // LiteNetLib's reusable callback ignores Deserialize(false) and can retain a previous Reason.
            // Rejection-driven retry requires a checked fresh object; other packet contracts stay unchanged.
            var serializer = new NetSerializer();
            _checkedRejectedReaders.Add(GetHash<T>(), (reader, _) =>
            {
                var packet = new T();
                if (!serializer.Deserialize(reader, packet)) throw new ParseException("Malformed rejection packet");
                handler(packet);
            });
        }
        else SubscribeReusable(handler);
    }

    internal void ReadObserved(NetDataReader reader, bool innerFrame, byte channel)
    {
        Boundary? previous = _boundary;
        var current = new Boundary(innerFrame ? "InnerFrame" : "OuterDatagram", channel);
        _boundary = current;
        try { ReadAllPackets(reader); }
        catch (Exception error)
        {
            string type = error is ToolFailure ? "ToolFailure" : error is ParseException ? "ParseException" :
                error is InvalidOperationException ? "InvalidOperationException" :
                error is ArgumentException ? "ArgumentException" : "OtherException";
            string reason = current.Remaining < sizeof(ulong) ? "TruncatedPacketHeader" :
                current.Name == null ? "UnknownPacketPrefix" : "KnownPacketDispatchFailed";
            FirstFailure ??= new(current.Scope, current.Channel, current.Position, current.Remaining,
                current.Name, current.UnknownHash, reason, type);
            throw;
        }
        finally { _boundary = previous; }
    }

    protected override SubscribeDelegate GetCallbackFromData(NetDataReader reader)
    {
        if (_boundary is { } boundary)
        {
            boundary.Position = reader.Position;
            boundary.Remaining = reader.AvailableBytes;
            boundary.Name = boundary.UnknownHash = null;
            if (reader.AvailableBytes >= sizeof(ulong))
            {
                ulong hash = reader.PeekULong();
                if (_receiveNames.TryGetValue(hash, out string? name)) boundary.Name = name;
                else boundary.UnknownHash = Convert.ToHexString(SHA256.HashData(reader.RawData.AsSpan(reader.Position, sizeof(ulong))));
            }
        }
        if (reader.AvailableBytes >= sizeof(ulong) && _checkedRejectedReaders.TryGetValue(reader.PeekULong(), out var checkedReader))
        { reader.GetULong(); return checkedReader; }
        return base.GetCallbackFromData(reader);
    }
}
