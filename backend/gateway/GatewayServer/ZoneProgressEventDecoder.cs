using Seamless.Progression;

namespace GatewayServer;

/// <summary>Reads the immutable Zone journal payload without changing its on-disk contract.</summary>
internal static class ZoneProgressEventDecoder
{
    internal const int MinSavedBytes = ZoneProgressEventSavedBytesCodec.MinSavedBytes;
    internal const int MaxSavedBytes = ZoneProgressEventSavedBytesCodec.MaxSavedBytes;

    internal static bool TryDecode(byte[]? savedBytes, out ProgressServerEventEnvelope envelope)
        => ZoneProgressEventSavedBytesCodec.TryDecode(savedBytes, out envelope);
}
