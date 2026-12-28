using GatewayServer;

namespace GatewayServerTests;

public class CompendiumServiceTests
{
    [Fact]
    public void DiscoveryAndKills_AreScopedToTheUser()
    {
        Assert.True(ItemCatalog.TryParse("""{ "items": [{ "id": "jelly", "name": "ゼリー", "category": "material", "maxStack": 10 }] }""", out ItemCatalog catalog, out string error), error);
        var service = new CompendiumService();
        Assert.True(catalog.TryGet("jelly", out ItemDefinition item));
        service.DiscoverItem("one", item);
        service.RecordKill("one", "Enemy01_Slime");

        Assert.Contains(service.GetSnapshots("one", catalog.Items), entry => !entry.IsEnemy && entry.IsDiscovered);
        Assert.Contains(service.GetSnapshots("one", catalog.Items), entry => entry.IsEnemy && entry.KillCount == 1);
        Assert.DoesNotContain(service.GetSnapshots("two", catalog.Items), entry => entry.IsEnemy);
    }
}
