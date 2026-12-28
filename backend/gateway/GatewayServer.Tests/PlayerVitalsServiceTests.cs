using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// パーティ表示に使う生存値の集約ルールを固定するテスト。
///
/// HP はゾーンサーバーが計算するため Gateway は写し取るだけ。上限はレベル由来なので
/// 別経路（StatusService）から入る。その 2 つが噛み合うことを確かめる。
/// </summary>
public class PlayerVitalsServiceTests
{
    private const string User = "user-1";

    [Theory]
    [InlineData(true, 7, 7, true)]
    [InlineData(false, 7, 7, false)]
    [InlineData(true, 6, 7, false)]
    public void PlayerVitalsReportRouteValidator_RejectsDelayedReportsFromRetiredZoneOrTransferGeneration(
        bool isFromCurrentZone,
        int reportedTransferSequence,
        int currentTransferSequence,
        bool expected)
    {
        Assert.Equal(expected, PlayerVitalsReportRouteValidator.IsCurrent(
            isFromCurrentZone,
            reportedTransferSequence,
            currentTransferSequence));
    }

    [Fact]
    public void GetSnapshot_ReturnsZeroesForAnUnknownUser()
    {
        var service = new PlayerVitalsService();

        VitalsSnapshot snapshot = service.GetSnapshot("nobody");

        Assert.Equal(0, snapshot.CurrentHealth);
        Assert.Equal(0, snapshot.MaxHealth);
    }

    [Fact]
    public void ApplyDerivedMaximums_StartsTheUserAtFullHealth()
    {
        var service = new PlayerVitalsService();

        service.ApplyDerivedMaximums(User, maxHealth: 120, maxMana: 60);

        VitalsSnapshot snapshot = service.GetSnapshot(User);
        Assert.Equal(120, snapshot.CurrentHealth);
        Assert.Equal(120, snapshot.MaxHealth);
        Assert.Equal(60, snapshot.CurrentMana);
        Assert.Equal(60, snapshot.MaxMana);
    }

    [Fact]
    public void ReportHealth_TakesTheValueFromTheZone()
    {
        var service = new PlayerVitalsService();
        service.ApplyDerivedMaximums(User, maxHealth: 120, maxMana: 60);

        Assert.True(service.ReportHealth(User, currentHealth: 45, maxHealth: 120));

        Assert.Equal(45, service.GetSnapshot(User).CurrentHealth);
    }

    /// <summary>
    /// 変化していない報告で配信を起こすと、戦闘中は毎回パーティ全員へ配ることになる。
    /// </summary>
    [Fact]
    public void ReportHealth_ReportsNoChangeWhenTheValueIsTheSame()
    {
        var service = new PlayerVitalsService();
        service.ReportHealth(User, currentHealth: 80, maxHealth: 100);

        Assert.False(service.ReportHealth(User, currentHealth: 80, maxHealth: 100));
    }

    [Fact]
    public void ReportHealth_ClampsIntoTheReportedMaximum()
    {
        var service = new PlayerVitalsService();

        service.ReportHealth(User, currentHealth: 250, maxHealth: 100);

        Assert.Equal(100, service.GetSnapshot(User).CurrentHealth);
    }

    /// <summary>
    /// レベルが上がって上限が伸びたとき、失っている HP 量を維持する（例: 100中30HP(損失70) -> 120中50HP）。
    /// </summary>
    [Fact]
    public void ApplyDerivedMaximums_MaintainsLostHealthWhenTheMaximumGrows()
    {
        var service = new PlayerVitalsService();
        service.ApplyDerivedMaximums(User, maxHealth: 100, maxMana: 50);
        service.ReportHealth(User, currentHealth: 30, maxHealth: 100);

        service.ApplyDerivedMaximums(User, maxHealth: 120, maxMana: 60);

        VitalsSnapshot snapshot = service.GetSnapshot(User);
        Assert.Equal(50, snapshot.CurrentHealth);
        Assert.Equal(120, snapshot.MaxHealth);
    }

    /// <summary>
    /// 死亡中（HP 0）の場合は最大 HP が伸びても 0 を維持し、自動蘇生しない。
    /// </summary>
    [Fact]
    public void ApplyDerivedMaximums_DoesNotReviveDeadUserWhenMaximumGrows()
    {
        var service = new PlayerVitalsService();
        service.ApplyDerivedMaximums(User, maxHealth: 100, maxMana: 50);
        service.ReportHealth(User, currentHealth: 0, maxHealth: 100);

        service.ApplyDerivedMaximums(User, maxHealth: 120, maxMana: 60);

        VitalsSnapshot snapshot = service.GetSnapshot(User);
        Assert.Equal(0, snapshot.CurrentHealth);
        Assert.Equal(120, snapshot.MaxHealth);
    }

    [Fact]
    public void ApplyDerivedMaximums_ClampsTheCurrentHealthWhenTheMaximumShrinks()
    {
        var service = new PlayerVitalsService();
        service.ApplyDerivedMaximums(User, maxHealth: 200, maxMana: 60);

        service.ApplyDerivedMaximums(User, maxHealth: 80, maxMana: 40);

        Assert.Equal(80, service.GetSnapshot(User).CurrentHealth);
    }

    [Fact]
    public void Forget_DropsTheUser()
    {
        var service = new PlayerVitalsService();
        service.ApplyDerivedMaximums(User, maxHealth: 100, maxMana: 50);

        service.Forget(User);

        Assert.Equal(0, service.GetSnapshot(User).MaxHealth);
    }
}
