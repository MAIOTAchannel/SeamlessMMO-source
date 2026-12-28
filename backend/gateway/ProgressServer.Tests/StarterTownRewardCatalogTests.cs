using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class StarterTownRewardCatalogTests
{
    [Theory]
    [InlineData("startertown_horn_rabbit", 18)]
    [InlineData("startertown_wild_boar", 26)]
    public void StarterTownEnemiesGrantExperienceWithoutItemDrops(string enemyId, long experience)
    {
        RewardCatalog catalog = RewardCatalog.Load(Path.Combine(AppContext.BaseDirectory, RewardCatalog.DefaultFileName));
        Assert.True(catalog.TryGet(enemyId, out KillRewardDefinition reward));
        Assert.Equal(experience, reward.Experience);
        Assert.False(reward.HasDrop);
    }

    [Fact]
    public void StarterTownSlimeGrantsExperienceAndSlimeJelly()
    {
        RewardCatalog catalog = RewardCatalog.Load(Path.Combine(AppContext.BaseDirectory, RewardCatalog.DefaultFileName));
        Assert.True(catalog.TryGet("startertown_slime", out KillRewardDefinition reward));
        Assert.Equal(12, reward.Experience);
        Assert.True(reward.HasDrop);
        Assert.Equal("slime_jelly", reward.DropItemId);
        Assert.Equal(1, reward.DropDefinitionVersion);
        Assert.Equal(20, reward.DropMaxStack);
    }
}
