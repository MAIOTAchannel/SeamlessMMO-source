using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Progression;

/// <summary>Versioned canonical encoding for a recorded placement Switch.</summary>
public static class ZonePlacementSwitchCanonical
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string Domain = "seamless-zone-placement-switch-v1";

    public static string ComputeSha256(ZonePlacementSwitchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        ArgumentNullException.ThrowIfNull(request.Destination);
        using var stream = new MemoryStream();
        Write(stream, Domain);
        Write(stream, request.Source);
        Write(stream, request.Destination);
        WriteInt64(stream, request.SourceFinalSequence);
        Write(stream, request.TransferId);
        Write(stream, request.HandoffId);
        Write(stream, request.HandoffPayloadHash);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    public static bool TryComputeSha256(ZonePlacementSwitchRequest request, out string hash)
    {
        try { hash = ComputeSha256(request); return true; }
        catch (Exception exception) when (exception is ArgumentNullException or EncoderFallbackException)
        { hash = string.Empty; return false; }
    }

    public static ZonePlacementSwitchRequest Copy(ZonePlacementSwitchRequest request) => new()
    {
        Source = Copy(request.Source),
        Destination = Copy(request.Destination),
        SourceFinalSequence = request.SourceFinalSequence,
        TransferId = request.TransferId,
        HandoffId = request.HandoffId,
        HandoffPayloadHash = request.HandoffPayloadHash,
    };

    public static bool IsLowerHexSha256(string? value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static ZonePlacementRequest Copy(ZonePlacementRequest value) => new()
    {
        ProtocolVersion = value.ProtocolVersion,
        UserId = value.UserId,
        SessionEpoch = value.SessionEpoch,
        AuthSessionId = value.AuthSessionId,
        ConsumerEpoch = value.ConsumerEpoch,
        ConsumerClaimId = value.ConsumerClaimId,
        GatewayInstanceId = value.GatewayInstanceId,
        RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
        PlacementId = value.PlacementId,
        ZoneId = value.ZoneId,
        ZoneName = value.ZoneName,
    };

    private static void Write(Stream stream, ZonePlacementRequest value)
    {
        WriteInt32(stream, value.ProtocolVersion);
        Write(stream, value.UserId);
        WriteInt64(stream, value.SessionEpoch);
        Write(stream, value.AuthSessionId);
        WriteInt64(stream, value.ConsumerEpoch);
        Write(stream, value.ConsumerClaimId);
        Write(stream, value.GatewayInstanceId);
        WriteInt64(stream, value.RoutingOwnerFencingToken);
        Write(stream, value.PlacementId);
        Write(stream, value.ZoneId);
        Write(stream, value.ZoneName);
    }

    private static void Write(Stream stream, string value)
    {
        byte[] bytes = StrictUtf8.GetBytes(value ?? throw new ArgumentNullException(nameof(value)));
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
