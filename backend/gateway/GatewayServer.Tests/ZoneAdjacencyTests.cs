using Xunit;

namespace GatewayServer.Tests;

public class ZoneAdjacencyTests
{
    [Fact]
    public void IsAdjacentOrUnspecified_AdjacentZones_ReturnsTrue()
    {
        // Zone_Default and Zone_HauntedVillage are registered as adjacent
        Assert.True(ZoneAdjacency.IsAdjacentOrUnspecified("Zone_Default", "Zone_HauntedVillage"));
        Assert.True(ZoneAdjacency.IsAdjacentOrUnspecified("Zone_HauntedVillage", "Zone_Default"));
    }

    [Fact]
    public void IsAdjacentOrUnspecified_SameZone_ReturnsFalse()
    {
        // Should never relay to self
        Assert.False(ZoneAdjacency.IsAdjacentOrUnspecified("Zone_Default", "Zone_Default"));
    }

    [Fact]
    public void IsAdjacentOrUnspecified_NonAdjacentZones_ReturnsFalse()
    {
        // Zone_Default is adjacent to Zone_Load2, but not Zone_Load3 (Zone_Load2 <-> Zone_Load3)
        Assert.False(ZoneAdjacency.IsAdjacentOrUnspecified("Zone_Default", "Zone_Load3"));
        Assert.False(ZoneAdjacency.IsAdjacentOrUnspecified("Zone_Default", "Zone_Load4"));
    }

    [Fact]
    public void IsAdjacentOrUnspecified_UnregisteredZone_ReturnsTrueForFallback()
    {
        // Unknown zones fallback to true to maintain compatibility
        Assert.True(ZoneAdjacency.IsAdjacentOrUnspecified("Zone_UnknownCustom", "Zone_Default"));
    }

    [Theory]
    [InlineData("StarterTown", "StarterTownWest")]
    [InlineData("StarterTown", "StarterTownEast")]
    [InlineData("StarterTown", "StarterTownSouth")]
    [InlineData("StarterTownSouth", "StarterTownWest")]
    [InlineData("StarterTownSouth", "StarterTownEast")]
    public void IsAdjacentOrUnspecified_StarterTownStage3RegisteredPairs_AreBidirectional(string zoneA, string zoneB)
    {
        Assert.True(ZoneAdjacency.IsAdjacentOrUnspecified(zoneA, zoneB));
        Assert.True(ZoneAdjacency.IsAdjacentOrUnspecified(zoneB, zoneA));
    }

    [Theory]
    [InlineData("StarterTownWest", "StarterTownEast")]
    [InlineData("StarterTownWest", "Zone_Default")]
    [InlineData("StarterTownEast", "Zone_Default")]
    public void IsAdjacentOrUnspecified_StarterTownStage3UnregisteredPairs_AreRejected(string zoneA, string zoneB)
    {
        Assert.False(ZoneAdjacency.IsAdjacentOrUnspecified(zoneA, zoneB));
        Assert.False(ZoneAdjacency.IsAdjacentOrUnspecified(zoneB, zoneA));
    }

    [Theory]
    [InlineData("StarterTownWest", "StarterTownEast")]
    [InlineData("StarterTownEast", "StarterTownWest")]
    [InlineData("StarterTown", "StarterTown")]
    public void IsNamedStarterTownTransferAllowed_RejectsNonAdjacentFamilyTargets(string sourceZone, string targetZone)
    {
        Assert.False(ZoneAdjacency.IsNamedStarterTownTransferAllowed(sourceZone, targetZone));
    }

    [Theory]
    [InlineData("StarterTown", "StarterTownWest")]
    [InlineData("StarterTownSouth", "StarterTownEast")]
    public void IsNamedStarterTownTransferAllowed_PreservesAdjacentAndNonFamilyRoutes(string sourceZone, string targetZone)
    {
        Assert.True(ZoneAdjacency.IsNamedStarterTownTransferAllowed(sourceZone, targetZone));
    }
}
