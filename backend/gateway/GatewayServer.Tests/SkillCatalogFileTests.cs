using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// 実際に配布されるカタログ（backend/gateway/GatewayServer/skills.json）の整合性を検証するテスト。
/// docs/skill-system-spec.md 4 章に対応する。
/// </summary>
public class SkillCatalogFileTests
{
    private static SkillCatalog LoadShippedCatalog()
    {
        string path = Path.Combine(AppContext.BaseDirectory, SkillCatalog.DefaultFileName);
        Assert.True(File.Exists(path), $"検証用カタログが出力先にありません: {path}");
        Assert.True(SkillCatalog.TryLoad(path, out SkillCatalog catalog, out string error), error);
        return catalog;
    }

    [Fact]
    public void ShippedCatalog_LoadsAndIsNotEmpty()
    {
        SkillCatalog catalog = LoadShippedCatalog();

        Assert.NotEmpty(catalog.Skills);
        Assert.Equal(10, catalog.Skills.Count);
    }

    /// <summary>
    /// レベル 1 で使えるスキルが 1 つも無いと、実機で最初に何も試せなくなる。
    /// </summary>
    [Fact]
    public void ShippedCatalog_HasAtLeastOneSkillAvailableAtLevelOne()
    {
        SkillCatalog catalog = LoadShippedCatalog();

        Assert.Contains(catalog.Skills, skill => skill.RequiredLevel == 1);
    }

    [Fact]
    public void ShippedCatalog_HasPositiveCooldownsSoTheGateIsObservable()
    {
        SkillCatalog catalog = LoadShippedCatalog();

        Assert.All(catalog.Skills, skill => Assert.True(skill.CooldownSeconds > 0d, $"{skill.Id} のクールダウンが 0 です。"));
    }

    /// <summary>
    /// 配布カタログを実際に走らせて、解放 → 使用 → クールダウン → 再使用まで一巡できることを確認します。
    /// </summary>
    [Fact]
    public void ShippedCatalog_CompletesUnlockUseCooldownCycleEndToEnd()
    {
        SkillCatalog catalog = LoadShippedCatalog();
        var service = new SkillService(catalog);
        var now = new DateTime(2026, 8, 11, 12, 0, 0, DateTimeKind.Utc);
        const string user = "verifier";

        SkillDefinition first = catalog.Skills.First(skill => skill.RequiredLevel == 1);

        Assert.Equal(SkillCommandResult.Changed, service.Use(user, first.Id, level: 1, now));
        Assert.Equal(SkillCommandResult.OnCooldown, service.Use(user, first.Id, level: 1, now));
        Assert.Equal(
            SkillCommandResult.Changed,
            service.Use(user, first.Id, level: 1, now.AddSeconds(first.CooldownSeconds)));
    }

    /// <summary>
    /// 上位スキルの必要レベルが、到達し得ない値になっていないことを確認します。
    /// </summary>
    [Fact]
    public void ShippedCatalog_RequiredLevelsStayWithinAReachableRange()
    {
        SkillCatalog catalog = LoadShippedCatalog();

        Assert.All(catalog.Skills, skill => Assert.InRange(skill.RequiredLevel, 1, 20));
    }
}
