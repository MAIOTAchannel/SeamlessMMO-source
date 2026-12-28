using Seamless.Networking;

namespace GatewayServer.Tests;

public sealed class ZoneCoordinateFrameTests
{
    [Fact]
    public void ArbitraryFramesRoundTripThroughABCAndBack()
    {
        Assert.True(ZoneCoordinateFrame.TryCreate(1, 1250d, -750d, 12d, out ZoneCoordinateFrame a));
        Assert.True(ZoneCoordinateFrame.TryCreate(1, -85d, 2400d, -30d, out ZoneCoordinateFrame b));
        Assert.True(ZoneCoordinateFrame.TryCreate(1, 910d, 17d, 1024d, out ZoneCoordinateFrame c));

        Assert.True(a.TryTranslateTo(b, 12.5f, -3.25f, 0.125f, out float bx, out float by, out float bz));
        Assert.True(b.TryTranslateTo(c, bx, by, bz, out float cx, out float cy, out float cz));
        Assert.True(c.TryTranslateTo(a, cx, cy, cz, out float ax, out float ay, out float az));

        Assert.Equal(12.5f, ax);
        Assert.Equal(-3.25f, ay);
        Assert.Equal(0.125f, az);
    }

    [Fact]
    public void LargeOriginsKeepTheLocalFractionAfterOriginDifference()
    {
        Assert.True(ZoneCoordinateFrame.TryCreate(1, 1e16, 1e16 + 2d, -1e16, out ZoneCoordinateFrame source));
        Assert.True(ZoneCoordinateFrame.TryCreate(1, 1e16 + 2d, 1e16, -1e16 - 2d, out ZoneCoordinateFrame target));

        Assert.True(source.TryTranslateTo(target, 0.125f, 0.125f, 0.125f, out float x, out float y, out float z));

        Assert.Equal(-1.875f, x);
        Assert.Equal(2.125f, y);
        Assert.Equal(2.125f, z);
    }

    [Fact]
    public void InvalidProtocolAndNonFiniteCoordinatesAreRejected()
    {
        Assert.False(ZoneCoordinateFrame.TryCreate(0, 0d, 0d, 0d, out _));
        Assert.False(ZoneCoordinateFrame.TryCreate(1, double.NaN, 0d, 0d, out _));
        Assert.True(ZoneCoordinateFrame.TryCreate(1, 0d, 0d, 0d, out ZoneCoordinateFrame frame));
        Assert.False(frame.TryTranslateTo(frame, float.PositiveInfinity, 0f, 0f, out _, out _, out _));
    }
}
