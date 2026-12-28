using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// クエスト進行のルール（docs/quest-system-spec.md 3・4 章）を固定するテスト。
/// ガント 49 番「クエストの検証」の自動化部分にあたる。
/// </summary>
public class QuestServiceTests
{
    private const string User = "user-1";

    private const string CatalogJson = """
    {
      "maxActiveQuests": 2,
      "quests": [
        {
          "id": "q_slime",
          "title": "スライム退治",
          "summary": "スライムを3体倒す。",
          "rewardExperience": 100,
          "objectives": [
            { "kind": "kill", "targetId": "enemy01", "requiredCount": 3, "description": "スライムを倒す" }
          ]
        },
        {
          "id": "q_archer",
          "title": "弓兵の掃討",
          "summary": "アーチャーを2体倒す。",
          "rewardExperience": 150,
          "objectives": [
            { "kind": "kill", "targetId": "enemy02", "requiredCount": 2, "description": "アーチャーを倒す" }
          ]
        },
        {
          "id": "q_patrol",
          "title": "国境巡回",
          "summary": "Zone_2 へ行き、ガーディアンを1体倒す。",
          "rewardExperience": 200,
          "objectives": [
            { "kind": "visitZone", "targetId": "Zone_2", "requiredCount": 99, "description": "Zone_2 へ到達する" },
            { "kind": "kill", "targetId": "enemy03", "requiredCount": 1, "description": "ガーディアンを倒す" }
          ]
        }
      ]
    }
    """;

    private const string AdventureCatalogJson = """
    {
      "maxActiveQuests": 5,
      "requesterNodeIds": ["trail_village_requester"],
      "quests": [
        {
          "id": "q_legacy",
          "rewardExperience": 7,
          "objectives": [
            { "kind": "kill", "targetId": "enemy02", "requiredCount": 1 }
          ]
        },
        {
          "id": "q_trail_preparation",
          "requesterNodeId": "trail_village_requester",
          "canAbandon": false,
          "rewardExperience": 50,
          "objectives": [
            { "kind": "gather", "targetId": "material_iron_ore", "requiredCount": 3 },
            { "kind": "gather", "targetId": "material_fiber", "requiredCount": 2 },
            { "kind": "kill", "targetId": "enemy01", "requiredCount": 2 },
            { "kind": "craft", "targetId": "recipe_trail_armor", "requiredCount": 1 },
            { "kind": "equip", "targetId": "armor_trail", "requiredCount": 1 }
          ]
        },
        {
          "id": "q_trail_guardian",
          "requesterNodeId": "trail_village_requester",
          "prerequisiteQuestId": "q_trail_preparation",
          "unavailableReason": "準備を報告する",
          "canAbandon": false,
          "rewardExperience": 50,
          "objectives": [
            { "kind": "kill", "targetId": "enemy_trail_guardian", "requiredCount": 1 }
          ]
        }
      ]
    }
    """;

    private static QuestService CreateService()
    {
        Assert.True(QuestCatalog.TryParse(CatalogJson, out QuestCatalog catalog, out string error), error);
        return new QuestService(catalog);
    }

    private static QuestService CreateAdventureService()
    {
        Assert.True(QuestCatalog.TryParse(AdventureCatalogJson, out QuestCatalog catalog, out string error), error);
        return new QuestService(catalog);
    }

    private static QuestSnapshot Snapshot(QuestService service, string questId)
    {
        QuestSnapshot? snapshot = service.GetSnapshot(User, questId);
        Assert.NotNull(snapshot);
        return snapshot!;
    }

    // -------------------------------------------------------------------------
    // カタログ
    // -------------------------------------------------------------------------

    [Fact]
    public void Catalog_VisitZoneObjectiveIsForcedToASingleStep()
    {
        QuestService service = CreateService();

        QuestSnapshot patrol = Snapshot(service, "q_patrol");

        // requiredCount に 99 を書いても、到達は「行ったかどうか」の2値に丸める。
        Assert.Equal(1, patrol.Objectives[0].Required);
    }

    [Theory]
    [InlineData("{}", "quests 配列がありません。")]
    [InlineData("""{ "quests": [ { "id": "a", "objectives": [] } ] }""", "目的が 1 つもありません: a")]
    [InlineData("""{ "quests": [ { "id": "a", "objectives": [ { "kind": "bogus", "targetId": "x", "requiredCount": 1 } ] } ] }""", "未知の目的種別です: a / bogus")]
    [InlineData("""{ "quests": [ { "id": "a", "objectives": [ { "kind": "kill", "targetId": "x", "requiredCount": 0 } ] } ] }""", "requiredCount が 0 以下の目的があります: a / x")]
    public void Catalog_RejectsBrokenDefinitionsInsteadOfLoadingPartially(string json, string expectedError)
    {
        Assert.False(QuestCatalog.TryParse(json, out QuestCatalog catalog, out string error));
        Assert.Equal(expectedError, error);
        Assert.Empty(catalog.Quests);
    }

    [Fact]
    public void Catalog_RejectsDuplicateQuestIds()
    {
        const string json = """
        { "quests": [
          { "id": "dup", "objectives": [ { "kind": "kill", "targetId": "x", "requiredCount": 1 } ] },
          { "id": "dup", "objectives": [ { "kind": "kill", "targetId": "y", "requiredCount": 1 } ] }
        ] }
        """;

        Assert.False(QuestCatalog.TryParse(json, out _, out string error));
        Assert.Contains("重複", error);
    }

    [Fact]
    public void Catalog_RejectsUndefinedRequesterNodesAndCyclicPrerequisites()
    {
        const string undefinedRequester = """
        { "requesterNodeIds": ["known"], "quests": [
          { "id": "a", "requesterNodeId": "missing", "objectives": [ { "kind": "kill", "targetId": "x", "requiredCount": 1 } ] }
        ] }
        """;
        const string cyclicPrerequisites = """
        { "quests": [
          { "id": "a", "prerequisiteQuestId": "b", "objectives": [ { "kind": "kill", "targetId": "x", "requiredCount": 1 } ] },
          { "id": "b", "prerequisiteQuestId": "a", "objectives": [ { "kind": "kill", "targetId": "y", "requiredCount": 1 } ] }
        ] }
        """;

        Assert.False(QuestCatalog.TryParse(undefinedRequester, out _, out string requesterError));
        Assert.Contains("未定義の依頼人 Node", requesterError);
        Assert.False(QuestCatalog.TryParse(cyclicPrerequisites, out _, out string prerequisiteError));
        Assert.Contains("循環", prerequisiteError);
    }

    [Fact]
    public void Catalog_RejectsUnknownPrerequisiteQuestIds()
    {
        const string json = """
        { "quests": [
          { "id": "a", "prerequisiteQuestId": "missing", "objectives": [ { "kind": "kill", "targetId": "x", "requiredCount": 1 } ] }
        ] }
        """;

        Assert.False(QuestCatalog.TryParse(json, out _, out string error));
        Assert.Contains("前提クエストが未定義", error);
    }

    // -------------------------------------------------------------------------
    // 受注していないクエストは進行しない
    // -------------------------------------------------------------------------

    [Fact]
    public void ApplyKill_DoesNothingBeforeTheQuestIsAccepted()
    {
        QuestService service = CreateService();

        Assert.Empty(service.ApplyKill(User, "enemy01"));

        QuestSnapshot slime = Snapshot(service, "q_slime");
        Assert.Equal(QuestStatus.Available, slime.Status);
        Assert.Equal(0, slime.Objectives[0].Progress);
    }

    // -------------------------------------------------------------------------
    // 進行と達成
    // -------------------------------------------------------------------------

    [Fact]
    public void ApplyKill_AdvancesProgressAndCompletesAtTheRequiredCount()
    {
        QuestService service = CreateService();
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_slime"));

        Assert.Equal(new[] { "q_slime" }, service.ApplyKill(User, "enemy01"));
        Assert.Equal(1, Snapshot(service, "q_slime").Objectives[0].Progress);
        Assert.Equal(QuestStatus.Active, Snapshot(service, "q_slime").Status);

        service.ApplyKill(User, "enemy01");
        service.ApplyKill(User, "enemy01");

        QuestSnapshot slime = Snapshot(service, "q_slime");
        Assert.Equal(3, slime.Objectives[0].Progress);
        Assert.Equal(QuestStatus.Completed, slime.Status);
    }

    [Fact]
    public void ApplyKill_DoesNotOvershootTheRequiredCount()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");

        for (int i = 0; i < 10; i++)
            service.ApplyKill(User, "enemy01");

        Assert.Equal(3, Snapshot(service, "q_slime").Objectives[0].Progress);
    }

    [Fact]
    public void ApplyKill_ReportsNoChangeOnceTheObjectiveIsSatisfied()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");
        for (int i = 0; i < 3; i++)
            service.ApplyKill(User, "enemy01");

        // 満了後は「変化したクエスト」に含めない（無駄な再配信を避けるため）。
        Assert.Empty(service.ApplyKill(User, "enemy01"));
    }

    [Fact]
    public void ApplyKill_IgnoresUnrelatedEnemyTypes()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");

        Assert.Empty(service.ApplyKill(User, "enemy02"));
        Assert.Equal(0, Snapshot(service, "q_slime").Objectives[0].Progress);
    }

    [Fact]
    public void MultiObjectiveQuest_CompletesOnlyWhenEveryObjectiveIsSatisfied()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_patrol");

        Assert.Equal(new[] { "q_patrol" }, service.ApplyZoneVisit(User, "Zone_2"));
        Assert.Equal(QuestStatus.Active, Snapshot(service, "q_patrol").Status);

        Assert.Equal(new[] { "q_patrol" }, service.ApplyKill(User, "enemy03"));

        QuestSnapshot patrol = Snapshot(service, "q_patrol");
        Assert.Equal(QuestStatus.Completed, patrol.Status);
        Assert.Equal(1, patrol.Objectives[0].Progress);
        Assert.Equal(1, patrol.Objectives[1].Progress);
    }

    [Fact]
    public void ApplyZoneVisit_IgnoresZonesThatAreNotTheObjective()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_patrol");

        Assert.Empty(service.ApplyZoneVisit(User, "Zone_Default"));
        Assert.Equal(0, Snapshot(service, "q_patrol").Objectives[0].Progress);
    }

    [Fact]
    public void ApplyZoneVisit_IsIdempotentAcrossRepeatedTransfers()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_patrol");

        Assert.Single(service.ApplyZoneVisit(User, "Zone_2"));
        // 境界を行き来しても二重計上されない。
        Assert.Empty(service.ApplyZoneVisit(User, "Zone_2"));
        Assert.Equal(1, Snapshot(service, "q_patrol").Objectives[0].Progress);
    }

    // -------------------------------------------------------------------------
    // 受注・放棄・受取
    // -------------------------------------------------------------------------

    [Fact]
    public void Accept_RejectsUnknownQuestsAndDoubleAcceptance()
    {
        QuestService service = CreateService();

        Assert.Equal(QuestCommandResult.UnknownQuest, service.Accept(User, "q_missing"));
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_slime"));
        Assert.Equal(QuestCommandResult.InvalidState, service.Accept(User, "q_slime"));
    }

    [Fact]
    public void Accept_RejectsBeyondTheActiveQuestLimit()
    {
        QuestService service = CreateService();

        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_slime"));
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_archer"));
        Assert.Equal(QuestCommandResult.TooManyActive, service.Accept(User, "q_patrol"));
    }

    [Fact]
    public void Accept_FreesASlotAfterCompletionSoTheLimitCountsActiveOnly()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");
        service.Accept(User, "q_archer");
        for (int i = 0; i < 3; i++)
            service.ApplyKill(User, "enemy01");

        // 達成済みは受注枠を占有しない。
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_patrol"));
    }

    [Fact]
    public void Abandon_ResetsProgressAndAllowsReacceptance()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");
        service.ApplyKill(User, "enemy01");

        Assert.Equal(QuestCommandResult.Changed, service.Abandon(User, "q_slime"));

        QuestSnapshot afterAbandon = Snapshot(service, "q_slime");
        Assert.Equal(QuestStatus.Available, afterAbandon.Status);
        Assert.Equal(0, afterAbandon.Objectives[0].Progress);

        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_slime"));
        Assert.Equal(0, Snapshot(service, "q_slime").Objectives[0].Progress);
    }

    [Fact]
    public void Abandon_RejectsQuestsThatAreNotActive()
    {
        QuestService service = CreateService();

        Assert.Equal(QuestCommandResult.InvalidState, service.Abandon(User, "q_slime"));

        service.Accept(User, "q_slime");
        for (int i = 0; i < 3; i++)
            service.ApplyKill(User, "enemy01");

        // 達成済みを放棄できると報酬を取り消せてしまうので拒否する。
        Assert.Equal(QuestCommandResult.InvalidState, service.Abandon(User, "q_slime"));
    }

    [Fact]
    public void Claim_GrantsRewardOnceAndBlocksReacceptance()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");
        for (int i = 0; i < 3; i++)
            service.ApplyKill(User, "enemy01");

        Assert.Equal(
            QuestCommandResult.Changed,
            service.Claim(User, "q_slime", out int granted, out int total));
        Assert.Equal(100, granted);
        Assert.Equal(100, total);
        Assert.Equal(QuestStatus.Claimed, Snapshot(service, "q_slime").Status);

        Assert.Equal(QuestCommandResult.InvalidState, service.Claim(User, "q_slime", out _, out _));
        Assert.Equal(QuestCommandResult.InvalidState, service.Accept(User, "q_slime"));
        Assert.Equal(100, service.GetTotalExperience(User));
    }

    [Fact]
    public void Claim_RejectsQuestsThatAreNotCompleted()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");

        Assert.Equal(QuestCommandResult.InvalidState, service.Claim(User, "q_slime", out _, out _));
        Assert.Equal(0, service.GetTotalExperience(User));
    }

    // -------------------------------------------------------------------------
    // 冒険導入クエスト（VS-02）
    // -------------------------------------------------------------------------

    [Fact]
    public void AdventureObjectiveKinds_KeepExistingEnumValues()
    {
        Assert.Equal(0, (int)QuestObjectiveKind.Kill);
        Assert.Equal(1, (int)QuestObjectiveKind.VisitZone);
        Assert.Equal(2, (int)QuestObjectiveKind.Gather);
        Assert.Equal(3, (int)QuestObjectiveKind.Craft);
        Assert.Equal(4, (int)QuestObjectiveKind.Equip);
    }

    [Fact]
    public void AdventurePreparation_TracksAllFiveObjectivesInAnyOrderAfterAcceptance()
    {
        QuestService service = CreateAdventureService();
        Assert.Equal(
            QuestCommandResult.Changed,
            service.Accept(User, "q_trail_preparation", "trail_village_requester"));

        Assert.Single(service.ApplyCraft(User, "recipe_trail_armor", succeeded: true));
        Assert.Single(service.ApplyEquip(User, "armor_trail", succeeded: true));
        Assert.Single(service.ApplyGather(User, "material_fiber", succeeded: true));
        Assert.Single(service.ApplyGather(User, "material_fiber", succeeded: true));
        Assert.Single(service.ApplyKill(User, "enemy01"));
        Assert.Single(service.ApplyKill(User, "enemy01"));
        for (int i = 0; i < 3; i++)
            Assert.Single(service.ApplyGather(User, "material_iron_ore", succeeded: true));

        QuestSnapshot preparation = Snapshot(service, "q_trail_preparation");
        Assert.Equal(QuestStatus.Completed, preparation.Status);
        Assert.Equal(new[] { 3, 2, 2, 1, 1 }, preparation.Objectives.Select(objective => objective.Progress));
    }

    [Fact]
    public void AdventureEvents_IgnorePreAcceptanceFailuresAndWrongTargets()
    {
        QuestService service = CreateAdventureService();

        Assert.Empty(service.ApplyGather(User, "material_iron_ore", succeeded: true));
        Assert.Empty(service.ApplyCraft(User, "recipe_trail_armor", succeeded: true));
        Assert.Empty(service.ApplyEquip(User, "armor_trail", succeeded: true));
        Assert.Empty(service.ApplyKill(User, "enemy01"));

        Assert.Equal(
            QuestCommandResult.Changed,
            service.Accept(User, "q_trail_preparation", "trail_village_requester"));
        Assert.Empty(service.ApplyGather(User, "material_iron_ore", succeeded: false));
        Assert.Empty(service.ApplyCraft(User, "recipe_trail_armor", succeeded: false));
        Assert.Empty(service.ApplyEquip(User, "armor_trail", succeeded: false));
        Assert.Empty(service.ApplyKill(User, "enemy01", succeeded: false));
        Assert.Empty(service.ApplyGather(User, "not_iron", succeeded: true));
        Assert.Empty(service.ApplyCraft(User, "not_trail_recipe", succeeded: true));
        Assert.Empty(service.ApplyEquip(User, "not_trail_armor", succeeded: true));
        Assert.Empty(service.ApplyKill(User, "enemy02"));

        QuestSnapshot preparation = Snapshot(service, "q_trail_preparation");
        Assert.Equal(QuestStatus.Active, preparation.Status);
        Assert.All(preparation.Objectives, objective => Assert.Equal(0, objective.Progress));
    }

    [Fact]
    public void AdventureRequesterAndPrerequisite_RequireTheSameRequesterAndClaimedPreparation()
    {
        QuestService service = CreateAdventureService();

        QuestSnapshot guardianBeforePreparation = Snapshot(service, "q_trail_guardian");
        Assert.Equal(QuestStatus.Available, guardianBeforePreparation.Status);
        Assert.False(guardianBeforePreparation.CanAccept);
        Assert.False(guardianBeforePreparation.CanAbandon);
        Assert.Equal("trail_village_requester", guardianBeforePreparation.RequesterNodeId);
        Assert.Equal("準備を報告する", guardianBeforePreparation.UnavailableReason);
        Assert.Equal(guardianBeforePreparation.Objectives[0].Description, guardianBeforePreparation.NextObjective);
        Assert.Equal(QuestCommandResult.InvalidState, service.Accept(User, "q_trail_guardian", "trail_village_requester"));
        Assert.Equal(QuestCommandResult.InvalidState, service.Accept(User, "q_trail_preparation", "other_requester"));
        Assert.Equal(QuestCommandResult.InvalidState, service.Accept(User, "q_trail_preparation"));
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_trail_preparation", "trail_village_requester"));

        for (int i = 0; i < 3; i++)
            service.ApplyGather(User, "material_iron_ore", succeeded: true);
        for (int i = 0; i < 2; i++)
        {
            service.ApplyGather(User, "material_fiber", succeeded: true);
            service.ApplyKill(User, "enemy01");
        }
        service.ApplyCraft(User, "recipe_trail_armor", succeeded: true);
        service.ApplyEquip(User, "armor_trail", succeeded: true);

        Assert.Equal(
            QuestCommandResult.InvalidState,
            service.Claim(User, "q_trail_preparation", "other_requester", out _, out _));
        Assert.Equal(
            QuestCommandResult.Changed,
            service.Claim(User, "q_trail_preparation", "trail_village_requester", out int preparationGranted, out int total));
        Assert.Equal(50, preparationGranted);
        Assert.Equal(50, total);

        QuestSnapshot guardianAfterPreparation = Snapshot(service, "q_trail_guardian");
        Assert.True(guardianAfterPreparation.CanAccept);
        Assert.Equal(string.Empty, guardianAfterPreparation.UnavailableReason);
        Assert.Equal("trail_village_requester", guardianAfterPreparation.RequesterNodeId);
        Assert.Equal(guardianAfterPreparation.Objectives[0].Description, guardianAfterPreparation.NextObjective);
        Assert.Equal(QuestCommandResult.InvalidState, service.Accept(User, "q_trail_guardian", "other_requester"));
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_trail_guardian", "trail_village_requester"));
    }

    [Fact]
    public void AdventureQuests_CannotBeAbandonedWhileLegacyQuestStillCan()
    {
        QuestService service = CreateAdventureService();
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_legacy"));
        Assert.Equal(QuestCommandResult.Changed, service.Abandon(User, "q_legacy"));

        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_trail_preparation", "trail_village_requester"));
        Assert.Equal(QuestCommandResult.InvalidState, service.Abandon(User, "q_trail_preparation"));

        QuestService guardianService = CreateAdventureService();
        CompleteAndClaimPreparation(guardianService);
        Assert.Equal(QuestCommandResult.Changed, guardianService.Accept(User, "q_trail_guardian", "trail_village_requester"));
        Assert.Equal(QuestCommandResult.InvalidState, guardianService.Abandon(User, "q_trail_guardian"));
    }

    [Fact]
    public void AdventureGuardianKill_GrantsBodyExperienceOnceAndQuestRewardsOnce()
    {
        QuestService service = CreateAdventureService();
        CompleteAndClaimPreparation(service);
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_trail_guardian", "trail_village_requester"));

        Assert.Equal(new[] { "q_trail_guardian" }, service.ApplyGuardianKill(User, "guardian:42:7"));
        Assert.Equal(80, service.GetTotalExperience(User));
        Assert.Empty(service.ApplyGuardianKill(User, "guardian:42:7"));
        Assert.Equal(80, service.GetTotalExperience(User));
        Assert.Equal(QuestStatus.Completed, Snapshot(service, "q_trail_guardian").Status);

        Assert.Equal(
            QuestCommandResult.InvalidState,
            service.Claim(User, "q_trail_guardian", "other_requester", out _, out _));
        Assert.Equal(
            QuestCommandResult.Changed,
            service.Claim(User, "q_trail_guardian", "trail_village_requester", out int granted, out int total));
        Assert.Equal(50, granted);
        Assert.Equal(130, total);
        Assert.Equal(
            QuestCommandResult.InvalidState,
            service.Claim(User, "q_trail_guardian", "trail_village_requester", out _, out _));

        // 別 spawn の撃破は本体 EXP だけを改めて得られる。受取済みクエスト報酬は増えない。
        Assert.Empty(service.ApplyGuardianKill(User, "guardian:42:8"));
        Assert.Equal(160, service.GetTotalExperience(User));
    }

    private static void CompleteAndClaimPreparation(QuestService service)
    {
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_trail_preparation", "trail_village_requester"));
        for (int i = 0; i < 3; i++)
            service.ApplyGather(User, "material_iron_ore", succeeded: true);
        for (int i = 0; i < 2; i++)
        {
            service.ApplyGather(User, "material_fiber", succeeded: true);
            service.ApplyKill(User, "enemy01");
        }
        service.ApplyCraft(User, "recipe_trail_armor", succeeded: true);
        service.ApplyEquip(User, "armor_trail", succeeded: true);
        Assert.Equal(
            QuestCommandResult.Changed,
            service.Claim(User, "q_trail_preparation", "trail_village_requester", out _, out _));
    }

    [Fact]
    public void TrailRecovery_UsesEvidenceAsAMonotonicMinimum_NotAnIncrement()
    {
        QuestService service = CreateAdventureService();
        Assert.Equal(QuestCommandResult.Changed, service.Accept(User, "q_trail_preparation", "trail_village_requester"));
        service.ApplyGather(User, "material_iron_ore", succeeded: true);

        service.ApplyTrailRecovery(User, ironOre: 2, fiber: 1, hasTrailArmor: false, trailArmorEquipped: false);
        QuestSnapshot first = Snapshot(service, "q_trail_preparation");
        Assert.Equal(2, first.Objectives[0].Progress);
        Assert.Equal(1, first.Objectives[1].Progress);

        // 同じ復旧を何度行っても、所持数を加算扱いにして目的を先取りしない。
        service.ApplyTrailRecovery(User, ironOre: 2, fiber: 1, hasTrailArmor: false, trailArmorEquipped: false);
        QuestSnapshot second = Snapshot(service, "q_trail_preparation");
        Assert.Equal(2, second.Objectives[0].Progress);
        Assert.Equal(1, second.Objectives[1].Progress);

        service.ApplyTrailRecovery(User, ironOre: 0, fiber: 0, hasTrailArmor: true, trailArmorEquipped: true);
        QuestSnapshot armor = Snapshot(service, "q_trail_preparation");
        Assert.Equal(3, armor.Objectives[0].Progress);
        Assert.Equal(2, armor.Objectives[1].Progress);
        Assert.Equal(1, armor.Objectives[3].Progress);
        Assert.Equal(1, armor.Objectives[4].Progress);
    }

    // -------------------------------------------------------------------------
    // ユーザーの分離
    // -------------------------------------------------------------------------

    [Fact]
    public void Progress_IsIsolatedPerUser()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_slime");
        service.Accept("user-2", "q_slime");

        service.ApplyKill(User, "enemy01");

        Assert.Equal(1, Snapshot(service, "q_slime").Objectives[0].Progress);
        Assert.Equal(0, service.GetSnapshot("user-2", "q_slime")!.Objectives[0].Progress);
    }

    [Fact]
    public void GetAllSnapshots_ReturnsEveryQuestIncludingUnaccepted()
    {
        QuestService service = CreateService();
        service.Accept(User, "q_archer");

        IReadOnlyList<QuestSnapshot> snapshots = service.GetAllSnapshots(User);

        Assert.Equal(3, snapshots.Count);
        Assert.Equal(QuestStatus.Active, snapshots.Single(s => s.QuestId == "q_archer").Status);
        Assert.Equal(QuestStatus.Available, snapshots.Single(s => s.QuestId == "q_slime").Status);
    }

    [Fact]
    public void EmptyCatalog_DisablesTheQuestSystem()
    {
        var service = new QuestService(QuestCatalog.Empty);

        Assert.False(service.IsEnabled);
        Assert.Empty(service.GetAllSnapshots(User));
        Assert.Equal(QuestCommandResult.UnknownQuest, service.Accept(User, "q_slime"));
    }
}
