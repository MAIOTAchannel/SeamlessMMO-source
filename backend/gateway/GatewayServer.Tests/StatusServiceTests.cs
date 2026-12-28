using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// 経験値・レベルと派生ステータスの計算ルール（docs/status-system-spec.md 3・7 章）を固定するテスト。
/// </summary>
public class StatusServiceTests
{
    private const string User = "user-1";

    [Fact]
    public void NewUser_StartsAtLevel1WithNoExperience()
    {
        var service = new StatusService();

        StatusSnapshot snapshot = service.GetSnapshot(User);

        Assert.Equal(1, snapshot.Level);
        Assert.Equal(0, snapshot.Experience);
        Assert.Equal(0, snapshot.UnspentSkillPoints);
        Assert.Equal(100, snapshot.ExperienceToNextLevel); // 100 * Level(1)
        Assert.Equal(100, snapshot.MaxHealth);
        Assert.Equal(10, snapshot.Attack);
    }

    [Fact]
    public void GrantExperience_BelowThresholdDoesNotLevelUp()
    {
        var service = new StatusService();

        StatusSnapshot snapshot = service.GrantExperience(User, 50);

        Assert.Equal(1, snapshot.Level);
        Assert.Equal(50, snapshot.Experience);
    }

    [Fact]
    public void GrantExperience_CrossingThresholdLevelsUpAndCarriesOverTheRemainder()
    {
        var service = new StatusService();

        StatusSnapshot snapshot = service.GrantExperience(User, 130); // 100 で Lv2、30 繰り越し

        Assert.Equal(2, snapshot.Level);
        Assert.Equal(30, snapshot.Experience);
        Assert.Equal(200, snapshot.ExperienceToNextLevel); // 100 * Level(2)
        Assert.Equal(1, snapshot.UnspentSkillPoints);
    }

    [Fact]
    public void GrantExperience_MultipleLevelsAtOnceStepsThroughEachThreshold()
    {
        var service = new StatusService();

        // Lv1→2 に100、Lv2→3 に200、計300 でちょうど Lv3・EXP0。
        StatusSnapshot snapshot = service.GrantExperience(User, 300);

        Assert.Equal(3, snapshot.Level);
        Assert.Equal(0, snapshot.Experience);
        Assert.Equal(2, snapshot.UnspentSkillPoints);
    }

    [Fact]
    public void GrantExperience_AccumulatesAcrossMultipleCalls()
    {
        var service = new StatusService();

        service.GrantExperience(User, 60);
        StatusSnapshot snapshot = service.GrantExperience(User, 60);

        Assert.Equal(2, snapshot.Level);
        Assert.Equal(20, snapshot.Experience); // 60+60=120 → Lv2 へ100消費、20繰り越し
    }

    [Fact]
    public void GrantExperience_IgnoresNonPositiveAmounts()
    {
        var service = new StatusService();
        service.GrantExperience(User, 50);

        StatusSnapshot snapshot = service.GrantExperience(User, 0);

        Assert.Equal(50, snapshot.Experience);
    }

    [Fact]
    public void DerivedStats_ScaleLinearlyWithLevel()
    {
        var service = new StatusService();
        service.GrantExperience(User, 300); // Lv3 まで上げる

        StatusSnapshot snapshot = service.GetSnapshot(User);

        Assert.Equal(3, snapshot.Level);
        Assert.Equal(100 + 2 * 20, snapshot.MaxHealth);
        Assert.Equal(10 + 2 * 2, snapshot.Attack);
    }

    [Fact]
    public void Progress_IsIsolatedPerUser()
    {
        var service = new StatusService();
        service.GrantExperience(User, 150);
        service.GrantExperience("user-2", 10);

        Assert.Equal(2, service.GetSnapshot(User).Level);
        Assert.Equal(1, service.GetSnapshot("user-2").Level);
        Assert.Equal(10, service.GetSnapshot("user-2").Experience);
    }
}
