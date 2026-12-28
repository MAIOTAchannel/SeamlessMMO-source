using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ZonePlacementSwitchCanonicalTests
{
    [Fact]
    public void FixedVectorPinsDomainBigEndianLengthsAndEveryField()
    {
        ZonePlacementSwitchRequest request = Request();
        const string expected = "2b756c6a5f6f6f595383f042be656bcdee9c692b25b802a9eb25dfc3009f7523";
        string actual = ZonePlacementSwitchCanonical.ComputeSha256(request);
        Assert.True(expected == actual, $"Actual: {actual}");

        string original = actual;
        foreach (Action<ZonePlacementSwitchRequest> mutate in Mutations())
        {
            ZonePlacementSwitchRequest changed = ZonePlacementSwitchCanonical.Copy(request);
            mutate(changed);
            Assert.NotEqual(original, ZonePlacementSwitchCanonical.ComputeSha256(changed));
        }
    }

    [Fact]
    public void CopyIsIndependentOfBothNestedMutableRequests()
    {
        ZonePlacementSwitchRequest original = Request();
        ZonePlacementSwitchRequest copy = ZonePlacementSwitchCanonical.Copy(original);
        string frozenHash = ZonePlacementSwitchCanonical.ComputeSha256(copy);

        original.Source.UserId = "other-user";
        original.Source.ZoneName = "other-source";
        original.Destination.PlacementId = "00000000-0000-0000-0000-000000000099";
        original.Destination.ZoneId = "other-destination";
        original.HandoffPayloadHash = new string('f', 64);

        Assert.NotSame(original.Source, copy.Source);
        Assert.NotSame(original.Destination, copy.Destination);
        Assert.Equal(frozenHash, ZonePlacementSwitchCanonical.ComputeSha256(copy));
        Assert.NotEqual(frozenHash, ZonePlacementSwitchCanonical.ComputeSha256(original));
    }

    [Fact]
    public void MalformedUtf8IsRejectedWithoutThrowing()
    {
        ZonePlacementSwitchRequest request = Request();
        request.Source.ZoneName = "\ud800";

        Assert.False(ZonePlacementSwitchCanonical.TryComputeSha256(request, out string hash));
        Assert.Empty(hash);
    }

    private static ZonePlacementSwitchRequest Request() => new()
    {
        Source = Placement(
            "alpha-user", 0x0102030405060708, "00000000-0000-0000-0000-000000000011",
            0x1112131415161718, "00000000-0000-0000-0000-000000000012", "gateway-a",
            0x2122232425262728, "00000000-0000-0000-0000-000000000013", "zone-source", "Source 世界"),
        Destination = Placement(
            "alpha-user", 0x0102030405060708, "00000000-0000-0000-0000-000000000011",
            0x1112131415161718, "00000000-0000-0000-0000-000000000012", "gateway-a",
            0x2122232425262728, "00000000-0000-0000-0000-000000000014", "zone-destination", "Destination é"),
        SourceFinalSequence = 0x3132333435363738,
        TransferId = "00000000-0000-0000-0000-000000000015",
        HandoffId = "00000000-0000-0000-0000-000000000016",
        HandoffPayloadHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
    };

    private static ZonePlacementRequest Placement(string userId, long sessionEpoch, string authSessionId,
        long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long fencingToken,
        string placementId, string zoneId, string zoneName) => new()
    {
        ProtocolVersion = 2,
        UserId = userId,
        SessionEpoch = sessionEpoch,
        AuthSessionId = authSessionId,
        ConsumerEpoch = consumerEpoch,
        ConsumerClaimId = consumerClaimId,
        GatewayInstanceId = gatewayInstanceId,
        RoutingOwnerFencingToken = fencingToken,
        PlacementId = placementId,
        ZoneId = zoneId,
        ZoneName = zoneName,
    };

    private static IEnumerable<Action<ZonePlacementSwitchRequest>> Mutations()
    {
        yield return r => r.Source.ProtocolVersion++;
        yield return r => r.Source.UserId += "x";
        yield return r => r.Source.SessionEpoch++;
        yield return r => r.Source.AuthSessionId = "00000000-0000-0000-0000-000000000021";
        yield return r => r.Source.ConsumerEpoch++;
        yield return r => r.Source.ConsumerClaimId = "00000000-0000-0000-0000-000000000022";
        yield return r => r.Source.GatewayInstanceId += "x";
        yield return r => r.Source.RoutingOwnerFencingToken++;
        yield return r => r.Source.PlacementId = "00000000-0000-0000-0000-000000000023";
        yield return r => r.Source.ZoneId += "x";
        yield return r => r.Source.ZoneName += "x";
        yield return r => r.Destination.ProtocolVersion++;
        yield return r => r.Destination.UserId += "x";
        yield return r => r.Destination.SessionEpoch++;
        yield return r => r.Destination.AuthSessionId = "00000000-0000-0000-0000-000000000031";
        yield return r => r.Destination.ConsumerEpoch++;
        yield return r => r.Destination.ConsumerClaimId = "00000000-0000-0000-0000-000000000032";
        yield return r => r.Destination.GatewayInstanceId += "x";
        yield return r => r.Destination.RoutingOwnerFencingToken++;
        yield return r => r.Destination.PlacementId = "00000000-0000-0000-0000-000000000033";
        yield return r => r.Destination.ZoneId += "x";
        yield return r => r.Destination.ZoneName += "x";
        yield return r => r.SourceFinalSequence++;
        yield return r => r.TransferId = "00000000-0000-0000-0000-000000000041";
        yield return r => r.HandoffId = "00000000-0000-0000-0000-000000000042";
        yield return r => r.HandoffPayloadHash = new string('f', 64);
    }
}
