using GatewayServer;

namespace GatewayServerTests;

public class GatherServiceTests
{
    [Theory]
    [InlineData("forest-tree", "material_wood")]
    [InlineData("iron-vein", "material_iron_ore")]
    [InlineData("herb-patch", "material_herb")]
    [InlineData("fiber-bush", "material_fiber")]
    [InlineData("crystal-vein", "material_crystal")]
    public void GatherNode_ResolvesToItsConfiguredMaterial(string nodeId, string expectedMaterialId)
    {
        Assert.True(GatherService.TryResolveNode(nodeId, out string materialId));
        Assert.Equal(expectedMaterialId, materialId);
    }

    [Fact]
    public void GatherNode_RejectsUnknownNode()
    {
        Assert.False(GatherService.TryResolveNode("unknown-node", out _));
    }

    [Theory]
    [InlineData("material_wood")]
    [InlineData("material_iron_ore")]
    [InlineData("material_herb")]
    [InlineData("material_fiber")]
    [InlineData("material_crystal")]
    public void Gather_GrantsOnlyWhitelistedMaterials(string materialId)
    {
        var service = new GatherService();
        var now = new DateTime(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(GatherResult.Granted, service.TryGather("user", materialId, now, out float remaining));
        Assert.Equal(0f, remaining);
    }

    [Fact]
    public void Gather_RejectsUnknownMaterialsAndThrottlesTheSameMaterialPerUser()
    {
        var service = new GatherService();
        var now = new DateTime(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(GatherResult.UnknownMaterial, service.TryGather("user", "sword_basic", now, out _));
        Assert.Equal(GatherResult.Granted, service.TryGather("user", "material_wood", now, out _));
        Assert.Equal(GatherResult.OnCooldown, service.TryGather("user", "material_wood", now.AddSeconds(1), out float remaining));
        Assert.InRange(remaining, 0.9f, 1.1f);
        Assert.Equal(GatherResult.Granted, service.TryGather("user", "material_herb", now.AddSeconds(1), out _));
        Assert.Equal(GatherResult.Granted, service.TryGather("other", "material_wood", now.AddSeconds(1), out _));
        Assert.Equal(GatherResult.Granted, service.TryGather("user", "material_wood", now.AddSeconds(2), out _));
    }
}
