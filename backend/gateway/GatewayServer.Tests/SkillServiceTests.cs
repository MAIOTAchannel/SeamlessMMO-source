using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// スキルの解放判定とクールダウンのルール（docs/skill-system-spec.md 3・8 章）を固定するテスト。
///
/// SkillService は時刻を引数で受け取るため、実時間を待たずに経過を検証できる。
/// </summary>
public class SkillServiceTests
{
    private const string User = "user-1";

    /// <summary>テストの基準時刻。実時間には依存しない。</summary>
    private static readonly DateTime Now = new(2026, 8, 11, 12, 0, 0, DateTimeKind.Utc);

    private const string CatalogJson = """
    {
      "skills": [
        { "id": "strike", "name": "強撃", "description": "一撃", "requiredLevel": 1, "cooldownSeconds": 5, "effectKind": "PowerStrike", "powerMultiplier": 1.75, "range": 3.0, "halfAngleDeg": 65.0 },
        { "id": "guard",  "name": "防御", "description": "守り", "requiredLevel": 2, "cooldownSeconds": 10, "effectKind": "Guard", "durationSeconds": 5.0, "valuePercent": 0.50 },
        { "id": "ult",    "name": "奥義", "description": "大技", "requiredLevel": 5, "cooldownSeconds": 30, "effectKind": "Cleave", "powerMultiplier": 2.0, "range": 4.0, "halfAngleDeg": 120.0 }
      ]
    }
    """;

    private static SkillService CreateService()
    {
        Assert.True(SkillCatalog.TryParse(CatalogJson, out SkillCatalog catalog, out string error), error);
        return new SkillService(catalog);
    }

    private static SkillSnapshot Snapshot(SkillService service, string skillId, int level, DateTime now)
    {
        SkillSnapshot? snapshot = service.GetSnapshot(User, skillId, level, now);
        Assert.NotNull(snapshot);
        return snapshot!.Value;
    }

    // -------------------------------------------------------------------------
    // カタログ
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("{}", "skills 配列がありません。")]
    [InlineData("""{ "skills": [ { "id": "", "requiredLevel": 1 } ] }""", "id が空のスキルがあります。")]
    [InlineData("""{ "skills": [ { "id": "a", "requiredLevel": 0 } ] }""", "requiredLevel が 1 未満のスキルがあります: a")]
    [InlineData("""{ "skills": [ { "id": "a", "requiredLevel": 1, "cooldownSeconds": -1 } ] }""", "cooldownSeconds が負のスキルがあります: a")]
    public void Catalog_RejectsBrokenDefinitionsInsteadOfLoadingPartially(string json, string expectedError)
    {
        Assert.False(SkillCatalog.TryParse(json, out SkillCatalog catalog, out string error));
        Assert.Equal(expectedError, error);
        Assert.Empty(catalog.Skills);
    }

    [Fact]
    public void Catalog_RejectsDuplicateSkillIds()
    {
        const string json = """
        { "skills": [ { "id": "dup", "requiredLevel": 1 }, { "id": "dup", "requiredLevel": 2 } ] }
        """;

        Assert.False(SkillCatalog.TryParse(json, out _, out string error));
        Assert.Contains("重複", error);
    }

    [Fact]
    public void EmptyCatalog_DisablesTheSkillSystem()
    {
        var service = new SkillService(SkillCatalog.Empty);

        Assert.False(service.IsEnabled);
        Assert.Empty(service.GetSnapshots(User, level: 99, Now));
        Assert.Equal(SkillCommandResult.UnknownSkill, service.Use(User, "strike", 99, Now));
    }

    // -------------------------------------------------------------------------
    // 解放（検証項目 1・2）
    // -------------------------------------------------------------------------

    [Fact]
    public void Skill_StaysLockedBelowTheRequiredLevel()
    {
        SkillService service = CreateService();

        Assert.False(Snapshot(service, "guard", level: 1, Now).IsUnlocked);
        Assert.Equal(SkillCommandResult.Locked, service.Use(User, "guard", level: 1, Now));
    }

    [Fact]
    public void Skill_UnlocksOnceTheLevelIsReached()
    {
        SkillService service = CreateService();

        Assert.True(Snapshot(service, "guard", level: 2, Now).IsUnlocked);
        Assert.Equal(SkillCommandResult.Changed, service.Use(User, "guard", level: 2, Now));
    }

    [Fact]
    public void GetSnapshots_ReportsUnlockStateForEverySkillInCatalogOrder()
    {
        SkillService service = CreateService();

        IReadOnlyList<SkillSnapshot> snapshots = service.GetSnapshots(User, level: 2, Now);

        Assert.Equal(new[] { "strike", "guard", "ult" }, snapshots.Select(s => s.SkillId).ToArray());
        Assert.True(snapshots[0].IsUnlocked);
        Assert.True(snapshots[1].IsUnlocked);
        Assert.False(snapshots[2].IsUnlocked);
    }

    // -------------------------------------------------------------------------
    // クールダウン（検証項目 3〜6）
    // -------------------------------------------------------------------------

    [Fact]
    public void Use_BlocksReuseUntilTheCooldownExpires()
    {
        SkillService service = CreateService();

        Assert.Equal(SkillCommandResult.Changed, service.Use(User, "strike", 1, Now));
        Assert.Equal(SkillCommandResult.OnCooldown, service.Use(User, "strike", 1, Now.AddSeconds(1)));
        Assert.Equal(SkillCommandResult.OnCooldown, service.Use(User, "strike", 1, Now.AddSeconds(4.9)));
    }

    [Fact]
    public void Use_SucceedsAgainOnceTheCooldownExpires()
    {
        SkillService service = CreateService();
        service.Use(User, "strike", 1, Now);

        Assert.Equal(SkillCommandResult.Changed, service.Use(User, "strike", 1, Now.AddSeconds(5)));
    }

    [Fact]
    public void Cooldown_IsTrackedPerSkill()
    {
        SkillService service = CreateService();
        service.Use(User, "strike", 2, Now);

        // 別スキルは巻き添えでクールダウンにならない。
        Assert.Equal(SkillCommandResult.Changed, service.Use(User, "guard", 2, Now));
    }

    [Fact]
    public void RemainingCooldown_CountsDownAsTimePasses()
    {
        SkillService service = CreateService();
        service.Use(User, "strike", 1, Now);

        Assert.Equal(5d, Snapshot(service, "strike", 1, Now).RemainingCooldownSeconds, 3);
        Assert.Equal(3d, Snapshot(service, "strike", 1, Now.AddSeconds(2)).RemainingCooldownSeconds, 3);
        Assert.Equal(0d, Snapshot(service, "strike", 1, Now.AddSeconds(5)).RemainingCooldownSeconds, 3);
        Assert.Equal(0d, Snapshot(service, "strike", 1, Now.AddSeconds(99)).RemainingCooldownSeconds, 3);
    }

    [Fact]
    public void RemainingCooldown_IsZeroForASkillThatWasNeverUsed()
    {
        SkillService service = CreateService();

        Assert.Equal(0d, Snapshot(service, "strike", 1, Now).RemainingCooldownSeconds);
    }

    // -------------------------------------------------------------------------
    // その他（検証項目 7・8）
    // -------------------------------------------------------------------------

    [Fact]
    public void Use_RejectsUnknownSkills()
    {
        SkillService service = CreateService();

        Assert.Equal(SkillCommandResult.UnknownSkill, service.Use(User, "missing", 99, Now));
        Assert.Null(service.GetSnapshot(User, "missing", 99, Now));
    }

    [Fact]
    public void Cooldown_IsIsolatedPerUser()
    {
        SkillService service = CreateService();
        service.Use(User, "strike", 1, Now);

        Assert.Equal(SkillCommandResult.Changed, service.Use("user-2", "strike", 1, Now));
        Assert.Equal(0d, service.GetSnapshot("user-2", "strike", 1, Now.AddSeconds(5))!.Value.RemainingCooldownSeconds);
    }

    // -------------------------------------------------------------------------
    // スキルバーのスロット割り当て
    // -------------------------------------------------------------------------

    [Fact]
    public void Loadout_StartsEmptyForEveryUser()
    {
        SkillService service = CreateService();

        IReadOnlyList<string> loadout = service.GetLoadout(User);

        Assert.Equal(SkillService.LoadoutSlotCount, loadout.Count);
        Assert.All(loadout, slot => Assert.Equal(string.Empty, slot));
    }

    [Fact]
    public void AssignSlot_PlacesTheSkillAtTheRequestedSlot()
    {
        SkillService service = CreateService();

        Assert.Equal(SkillLoadoutResult.Changed, service.AssignSlot(User, 2, "strike", 1));

        IReadOnlyList<string> loadout = service.GetLoadout(User);
        Assert.Equal("strike", loadout[2]);
        Assert.Equal(string.Empty, loadout[0]);
    }

    [Fact]
    public void AssignSlot_RejectsSlotsOutsideTheBar()
    {
        SkillService service = CreateService();

        Assert.Equal(SkillLoadoutResult.InvalidSlot, service.AssignSlot(User, -1, "strike", 1));
        Assert.Equal(
            SkillLoadoutResult.InvalidSlot,
            service.AssignSlot(User, SkillService.LoadoutSlotCount, "strike", 1));
    }

    [Fact]
    public void AssignSlot_RejectsUnknownAndLockedSkills()
    {
        SkillService service = CreateService();

        Assert.Equal(SkillLoadoutResult.UnknownSkill, service.AssignSlot(User, 0, "missing", 99));
        Assert.Equal(SkillLoadoutResult.Locked, service.AssignSlot(User, 0, "ult", 1));
        Assert.Equal(string.Empty, service.GetLoadout(User)[0]);
    }

    /// <summary>
    /// 同じスキルが 2 つのスロットに並ぶと、どちらのキーで撃てるのか分からなくなる。
    /// 割り当て時に前の位置から外す。
    /// </summary>
    [Fact]
    public void AssignSlot_MovesTheSkillInsteadOfDuplicatingIt()
    {
        SkillService service = CreateService();
        service.AssignSlot(User, 0, "strike", 1);

        service.AssignSlot(User, 4, "strike", 1);

        IReadOnlyList<string> loadout = service.GetLoadout(User);
        Assert.Equal(string.Empty, loadout[0]);
        Assert.Equal("strike", loadout[4]);
    }

    [Fact]
    public void AssignSlot_ClearsTheSlotWhenTheSkillIdIsEmpty()
    {
        SkillService service = CreateService();
        service.AssignSlot(User, 1, "strike", 1);

        Assert.Equal(SkillLoadoutResult.Changed, service.AssignSlot(User, 1, string.Empty, 1));
        Assert.Equal(string.Empty, service.GetLoadout(User)[1]);
    }

    /// <summary>
    /// レベルが下がって未解放になったスキルは、スロットに残しておくと押しても弾かれ続ける。
    /// </summary>
    [Fact]
    public void PruneLockedSlots_RemovesSkillsThatAreNoLongerUnlocked()
    {
        SkillService service = CreateService();
        service.AssignSlot(User, 0, "strike", 5);
        service.AssignSlot(User, 1, "ult", 5);

        IReadOnlyList<int> cleared = service.PruneLockedSlots(User, 1);

        Assert.Equal(new[] { 1 }, cleared);
        Assert.Equal("strike", service.GetLoadout(User)[0]);
        Assert.Equal(string.Empty, service.GetLoadout(User)[1]);
    }

    [Fact]
    public void Loadout_IsIsolatedPerUser()
    {
        SkillService service = CreateService();
        service.AssignSlot(User, 0, "strike", 1);

        Assert.Equal(string.Empty, service.GetLoadout("user-2")[0]);
    }

    [Fact]
    public void Learn_RequiresLevelParentAndPoints_ThenConsumesTheRequiredCost()
    {
        const string treeJson = """
        { "skills": [
          { "id": "root", "requiredLevel": 1, "pointCost": 0, "cooldownSeconds": 1, "effectKind": "PowerStrike", "powerMultiplier": 1.0, "range": 2.0, "halfAngleDeg": 45.0 },
          { "id": "child", "requiredLevel": 2, "pointCost": 1, "parentSkillId": "root", "cooldownSeconds": 1, "effectKind": "Guard", "durationSeconds": 3.0, "valuePercent": 0.2 },
          { "id": "grandchild", "requiredLevel": 3, "pointCost": 2, "parentSkillId": "child", "cooldownSeconds": 1, "effectKind": "Heal", "valuePercent": 0.1 }
        ] }
        """;
        Assert.True(SkillCatalog.TryParse(treeJson, out SkillCatalog catalog, out string error), error);
        var service = new SkillService(catalog);

        Assert.Equal(SkillLearnResult.LevelTooLow, service.Learn(User, "child", 1, 5, out _));
        Assert.Equal(SkillLearnResult.NotEnoughPoints, service.Learn(User, "child", 2, 0, out _));
        Assert.Equal(SkillLearnResult.Changed, service.Learn(User, "child", 2, 1, out int spent));
        Assert.Equal(1, spent);
        Assert.Equal(SkillLearnResult.ParentNotLearned, service.Learn("other", "grandchild", 9, 9, out _));
        Assert.True(Snapshot(service, "child", 2, Now).IsLearned);
        Assert.Equal(6, SkillService.LoadoutSlotCount);
    }
}
