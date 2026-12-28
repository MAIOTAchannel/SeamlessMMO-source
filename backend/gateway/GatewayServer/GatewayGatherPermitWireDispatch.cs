using Seamless.Progression;

namespace GatewayServer;

/// <summary>Concrete generic dispatch boundary for Gather permit control packets.</summary>
internal static class GatewayGatherPermitWireDispatch
{
    internal static ProgressTerminalPacket RefreshBusyHint(NormalProgressCommand command) => new()
    {
        ProtocolVersion = 2, Operation = "Gather", Outcome = "Busy", Recorded = false,
        CommandEpoch = command.CommandEpoch, RequestedSequence = command.Sequence, NextSequence = command.Sequence,
        ProgressRevision = command.ExpectedProgressRevision, Message = "GatherRefreshRetry:" + command.GatherNodeId,
    };

    internal static bool Send(object packet, Func<ZoneGatherPermitRequest2Packet, bool> sendRequest,
        Func<ZoneGatherPermitRelease2Packet, bool> sendRelease) => packet switch
    {
        ZoneGatherPermitRequest2Packet request => sendRequest(request),
        ZoneGatherPermitRelease2Packet release => sendRelease(release),
        _ => false,
    };
}
