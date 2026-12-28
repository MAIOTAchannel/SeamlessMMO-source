using Seamless.Gameplay;
using Xunit;

namespace GatewayServer.Tests;

public sealed class StarterTownGameplayCatalogTests
{
    [Fact]
    public void CatalogHasUniqueStablePointsWhoseOwnersContainTheirAnchors()
    {
        Assert.Equal(4, StarterTownGameplayCatalog.Zones.Count);
        Assert.Equal(15, StarterTownGameplayCatalog.GatherPoints.Count);
        Assert.Equal(5, StarterTownGameplayCatalog.ServicePoints.Count);
        Assert.Equal(64, StarterTownGameplayCatalog.Fingerprint.Length);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (StarterTownGameplayCatalog.Point point in StarterTownGameplayCatalog.GatherPoints.Concat(StarterTownGameplayCatalog.ServicePoints))
        {
            Assert.True(ids.Add(point.Id));
            Assert.Equal(4, point.Radius);
            Assert.True(StarterTownGameplayCatalog.TryResolveZone(point.X, point.Z, out StarterTownGameplayCatalog.Zone owner));
            Assert.Equal(point.OwnerZoneId, owner.Id);
            Assert.Equal(point.OwnerZoneName, owner.Name);
            Assert.False(string.IsNullOrWhiteSpace(point.HierarchyPath));
        }
        Assert.All(StarterTownGameplayCatalog.GatherPoints, point => Assert.StartsWith("startertown-", point.Id));
    }

    [Fact]
    public void HalfOpenPartitionsAssignBoundaryToExactlyOneOwner()
    {
        Assert.True(StarterTownGameplayCatalog.TryResolveZone(-255, 0, out StarterTownGameplayCatalog.Zone west));
        Assert.Equal(21, west.Id);
        Assert.True(StarterTownGameplayCatalog.TryResolveZone(-10, 0, out StarterTownGameplayCatalog.Zone east));
        Assert.Equal(23, east.Id);
        Assert.True(StarterTownGameplayCatalog.TryResolveZone(-100, -101, out StarterTownGameplayCatalog.Zone south));
        Assert.Equal(24, south.Id);
        Assert.False(StarterTownGameplayCatalog.TryResolveZone(551, 0, out _));
    }

    [Fact]
    public void EnableFlagRequiresExplicitTrue()
    {
        Assert.True(StarterTownGameplayCatalog.IsEnabled(_ => "true"));
        Assert.True(StarterTownGameplayCatalog.IsEnabled(_ => "TRUE"));
        Assert.False(StarterTownGameplayCatalog.IsEnabled(_ => "1"));
        Assert.False(StarterTownGameplayCatalog.IsEnabled(_ => null));
    }
}
