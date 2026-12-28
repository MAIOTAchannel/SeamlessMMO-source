using GatewayServer;

namespace GatewayServerTests;

/// <summary>
/// 実際に配布される検証用カタログ（ガント 48 番 / backend/gateway/GatewayServer/quests.json）が、
/// エネミー定義およびゾーン名と噛み合っていることを確認するテスト。
///
/// カタログの targetId がエネミー側の EnemyId とずれていても実行時は静かに進行しないだけなので、
/// ここで固定して取りこぼしを防ぐ。
/// </summary>
public class QuestCatalogFileTests
{
    /// <summary>unity/Assets/_Shared/Enemy/Definitions/*.asset の enemyId と一致させること。</summary>
    private static readonly string[] KnownEnemyIds = { "enemy01", "enemy02", "enemy03", "enemy_trail_guardian", "startertown_slime" };

    /// <summary>ゾーンサーバーのシーンが登録するゾーン名と一致させること。</summary>
    private static readonly string[] KnownZoneNames = { "Zone_Default", "Zone_2" };

    private static QuestCatalog LoadShippedCatalog()
    {
        string path = Path.Combine(AppContext.BaseDirectory, QuestCatalog.DefaultFileName);
        Assert.True(File.Exists(path), $"検証用カタログが出力先にありません: {path}");
        Assert.True(QuestCatalog.TryLoad(path, out QuestCatalog catalog, out string error), error);
        return catalog;
    }

    [Fact]
    public void ShippedCatalog_LoadsAndContainsExistingAndAdventureQuests()
    {
        QuestCatalog catalog = LoadShippedCatalog();

        Assert.Equal(6, catalog.Quests.Count);
        Assert.Equal(
            new[] { "q_slime_hunt", "q_startertown_exploration", "q_archer_hunt", "q_border_patrol", "q_trail_preparation", "q_trail_guardian" },
            catalog.Quests.Select(quest => quest.Id).ToArray());
        Assert.True(catalog.MaxActiveQuests >= 3, "検証用クエストを全部同時に受注できる必要があります。");
    }

    [Fact]
    public void ShippedCatalog_ReferencesOnlyKnownEnemiesAndZones()
    {
        QuestCatalog catalog = LoadShippedCatalog();

        foreach (QuestDefinition quest in catalog.Quests)
        {
            foreach (QuestObjectiveDefinition objective in quest.Objectives)
            {
                switch (objective.Kind)
                {
                    case QuestObjectiveKind.Kill:
                        Assert.Contains(objective.TargetId, KnownEnemyIds);
                        break;
                    case QuestObjectiveKind.VisitZone:
                        Assert.Contains(objective.TargetId, KnownZoneNames);
                        break;
                    case QuestObjectiveKind.Gather:
                        Assert.Contains(objective.TargetId, new[] { "material_iron_ore", "material_fiber", "material_herb" });
                        break;
                    case QuestObjectiveKind.Craft:
                        Assert.Contains(objective.TargetId, new[] { "recipe_trail_armor", "recipe_field_potion" });
                        break;
                    case QuestObjectiveKind.Equip:
                        Assert.Equal("armor_trail", objective.TargetId);
                        break;
                    default:
                        Assert.Fail($"未知の目的種別です: {quest.Id} / {objective.Kind}");
                        break;
                }
            }
        }
    }

    [Fact]
    public void ShippedCatalog_AdventureQuestsShareRequesterAndUseClaimedPrerequisiteMetadata()
    {
        QuestCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGet("q_trail_preparation", out QuestDefinition preparation));
        Assert.True(catalog.TryGet("q_trail_guardian", out QuestDefinition guardian));

        Assert.Equal("trail_village_requester", preparation.RequesterNodeId);
        Assert.Equal(preparation.RequesterNodeId, guardian.RequesterNodeId);
        Assert.False(preparation.CanAbandon);
        Assert.False(guardian.CanAbandon);
        Assert.Equal("q_trail_preparation", guardian.PrerequisiteQuestId);
        Assert.Equal("準備を報告する", guardian.UnavailableReason);
        Assert.Equal(50, preparation.RewardExperience);
        Assert.Equal(50, guardian.RewardExperience);
    }

    /// <summary>
    /// この作品の中核はシームレスなゾーン移動なので、検証用クエストのどれかは必ず
    /// 境界を跨がないと達成できない構成にしておく。
    /// </summary>
    [Fact]
    public void ShippedCatalog_ForcesAtLeastOneCrossZoneObjective()
    {
        QuestCatalog catalog = LoadShippedCatalog();

        Assert.Contains(
            catalog.Quests,
            quest => quest.Objectives.Any(objective =>
                objective.Kind == QuestObjectiveKind.VisitZone &&
                objective.TargetId != "Zone_Default"));
    }

    /// <summary>
    /// 検証用カタログを実際に走らせて、受注から報酬受取まで一巡できることを確認します。
    /// </summary>
    [Fact]
    public void ShippedCatalog_CompletesTheCrossZoneQuestEndToEnd()
    {
        var service = new QuestService(LoadShippedCatalog());
        const string user = "verifier";

        Assert.Equal(QuestCommandResult.Changed, service.Accept(user, "q_border_patrol"));

        service.ApplyZoneVisit(user, "Zone_2");
        service.ApplyKill(user, "enemy03");

        QuestSnapshot? snapshot = service.GetSnapshot(user, "q_border_patrol");
        Assert.NotNull(snapshot);
        Assert.Equal(QuestStatus.Completed, snapshot!.Status);

        Assert.Equal(
            QuestCommandResult.Changed,
            service.Claim(user, "q_border_patrol", out int granted, out int total));
        Assert.Equal(200, granted);
        Assert.Equal(200, total);
    }
}
