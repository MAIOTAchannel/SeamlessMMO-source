using GatewayServer;

public sealed class ZoneQueryFenceTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    [InlineData(1, -1)]
    public void ReleaseRpcRequiresCompletePositivePair(long ownerFence, long queryVersion)
    {
        Assert.False(ZoneQueryFence.IsValid(ownerFence, queryVersion));
        Assert.True(ZoneQueryFence.IsValid(1, 1));
    }

    [Fact]
    public void ResponseRequiresBothOwnerFenceAndQueryVersion()
    {
        var current = new ZoneQueryFence(20, 4);

        Assert.True(current.Matches(20, 4));
        Assert.False(current.Matches(20, 3));
        Assert.False(current.Matches(19, 4));
        Assert.False(current.Matches(21, 4));
    }

    [Fact]
    public void OutOfOrderResponsesCannotApplyAfterNewerQueryOrOwner()
    {
        var current = new ZoneQueryFence(20, 4);

        Assert.False(current.CanApplyResponse(new ZoneQueryFence(20, 3), 20));
        Assert.False(current.CanApplyResponse(new ZoneQueryFence(19, 4), 20));
        Assert.False(current.CanApplyResponse(current, 21));
        Assert.True(current.CanApplyResponse(current, 20));
    }

    [Fact]
    public void SharedCurrentOwnerIsRequiredBeforeZoneResponseMutationRuns()
    {
        DateTime now=new(2026,9,9,12,0,0,DateTimeKind.Utc);
        var valid=new SessionOwnershipLookup(SessionOwnershipStatus.OwnedBySelf,
            new SessionOwnership("session","gateway-a",1,now.AddSeconds(10),20));
        int applied=0;

        Assert.True(ZoneQueryOwnershipValidator.TryApply(()=>valid,"session","gateway-a",20,now,()=>applied++));
        Assert.Equal(1,applied);

        Assert.False(ZoneQueryOwnershipValidator.TryApply(
            ()=>valid with { Status=SessionOwnershipStatus.OwnedByOther,
                Ownership=valid.Ownership with { GatewayId="gateway-b" } },
            "session","gateway-a",20,now,()=>applied++));
        Assert.False(ZoneQueryOwnershipValidator.TryApply(
            ()=>valid with { Ownership=valid.Ownership with { GatewayId="gateway-b" } },
            "session","gateway-a",20,now,()=>applied++));
        Assert.False(ZoneQueryOwnershipValidator.TryApply(
            ()=>valid with { Ownership=valid.Ownership with { FencingToken=21 } },
            "session","gateway-a",20,now,()=>applied++));
        Assert.False(ZoneQueryOwnershipValidator.TryApply(
            ()=>valid with { Ownership=valid.Ownership with { LeaseExpiresUtc=now.AddTicks(-1) } },
            "session","gateway-a",20,now,()=>applied++));
        Assert.Equal(1,applied);
    }

    [Fact]
    public void OwnershipStoreFailureDoesNotRunZoneResponseMutation()
    {
        int applied=0;
        Assert.False(ZoneQueryOwnershipValidator.TryApply(
            () => throw new InvalidOperationException("store unavailable"),
            "session","gateway-a",20,DateTime.UtcNow,()=>applied++));
        Assert.Equal(0,applied);
    }
}
