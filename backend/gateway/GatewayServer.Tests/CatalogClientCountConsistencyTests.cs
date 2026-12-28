using System.Text.RegularExpressions;

namespace GatewayServer.Tests;

/// <summary>
/// catalog（quests.json / items.json / skills.json）の件数と Unity client の固定件数
/// (<c>Client.cs</c> の <c>internal const int Catalog*Count</c>) の連動を CI で検出する。
/// remote の full snapshot は Gateway が catalog 全件を配り、client は Begin packet の件数を
/// この定数と照合するため、片方だけ更新すると v2 経路の admission が黙って失敗する。
/// </summary>
public sealed class CatalogClientCountConsistencyTests
{
    private static readonly Regex ClientConstant = new(@"internal const int Catalog(?<name>\w+)Count = (?<value>\d+);", RegexOptions.Compiled);

    [Fact]
    public void CatalogJsonCountsMatchUnityClientConstants()
    {
        Assert.True(QuestCatalog.TryLoad("quests.json", out QuestCatalog quests, out string questError), questError);
        Assert.True(ItemCatalog.TryLoad("items.json", out ItemCatalog items, out string itemError), itemError);
        Assert.True(SkillCatalog.TryLoad("skills.json", out SkillCatalog skills, out string skillError), skillError);

        // GatewayServer の full snapshot (kind == 1) が Begin に載せる件数と同じ導出で数える。
        var expected = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Quest"] = quests.Quests.Count,
            ["QuestObjective"] = quests.Quests.Sum(quest => quest.Objectives.Count),
            ["Item"] = items.Items.Count,
            ["Recipe"] = items.Recipes.Count,
            ["RecipeIngredient"] = items.Recipes.Sum(recipe => recipe.Ingredients.Count),
            ["Skill"] = skills.Skills.Count,
        };

        string clientPath = FindRepositoryFile(Path.Combine("unity", "Assets", "_Client", "Scripts", "Client.cs"));
        Dictionary<string, int> actual = ClientConstant.Matches(File.ReadAllText(clientPath))
            .ToDictionary(match => match.Groups["name"].Value, match => int.Parse(match.Groups["value"].Value), StringComparer.Ordinal);

        Assert.Equal(expected.Keys.OrderBy(x => x, StringComparer.Ordinal), actual.Keys.OrderBy(x => x, StringComparer.Ordinal));
        foreach ((string name, int count) in expected)
            Assert.True(actual[name] == count,
                $"Client.Catalog{name}Count = {actual[name]} ですが catalog は {count} 件です。quests.json / items.json / skills.json を変えたら " +
                "unity/Assets/_Client/Scripts/Client.cs の定数と RedisRealtimeIntegrationTests の期待値も更新してください。");
    }

    private static string FindRepositoryFile(string relativePath)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("リポジトリ内に見つかりません: " + relativePath);
    }
}
