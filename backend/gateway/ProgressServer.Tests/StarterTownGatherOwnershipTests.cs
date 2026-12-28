using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class StarterTownGatherOwnershipTests
{
    [Theory]
    [InlineData("startertown-forest-tree-01", 7, 7, "StarterTown", true)]
    [InlineData("startertown-forest-tree-01", 7, 8, "StarterTown", false)]
    [InlineData("startertown-forest-tree-01", 7, 7, "StarterTownWest", false)]
    [InlineData("startertown-forest-tree-01", 7, 7, "Zone_Default", false)]
    [InlineData("forest-tree", 7, 7, "StarterTown", false)]
    [InlineData("forest-tree", 7, 7, "Zone_Default", true)]
    public void ActivePlacementMustOwnStarterTownNode(string nodeId, long sessionEpoch, long activeEpoch, string zoneName, bool expected)
        => Assert.Equal(expected, NormalProgressService.IsValidStarterTownGatherOwner(nodeId, sessionEpoch, activeEpoch, zoneName));
}
