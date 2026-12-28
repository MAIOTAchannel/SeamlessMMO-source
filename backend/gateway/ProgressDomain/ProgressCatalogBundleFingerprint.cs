using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace GatewayServer;

/// <summary>Progress が判定に使う3カタログの正規化済みフィンガープリント。</summary>
internal static class ProgressCatalogBundleFingerprint
{
    internal static string Create(ItemCatalog items, QuestCatalog quests, SkillCatalog skills)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var writer = new Writer(hash);
        writer.Text("progress-catalog-bundle-v1");
        writer.Text(items.Fingerprint);
        writer.Text(ComponentHash(component => WriteQuestCatalog(component, quests)));
        writer.Text(ComponentHash(component => WriteSkillCatalog(component, skills)));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string ComponentHash(Action<Writer> write)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        write(new Writer(hash));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteQuestCatalog(Writer writer, QuestCatalog catalog)
    {
        writer.Text("quest-catalog-v1");
        writer.Number(catalog.MaxActiveQuests);
        QuestDefinition[] quests = catalog.Quests.OrderBy(value => value.Id, StringComparer.Ordinal).ToArray();
        writer.Number(quests.Length);
        foreach (QuestDefinition quest in quests)
        {
            writer.Text(quest.Id); writer.Text(quest.Title); writer.Text(quest.Summary); writer.Number(quest.RewardExperience);
            writer.Number(quest.Objectives.Count);
            foreach (QuestObjectiveDefinition objective in quest.Objectives)
            {
                writer.Number((int)objective.Kind); writer.Text(objective.TargetId); writer.Number(objective.RequiredCount); writer.Text(objective.Description);
            }
        }
    }

    private static void WriteSkillCatalog(Writer writer, SkillCatalog catalog)
    {
        writer.Text("skill-catalog-v1");
        SkillDefinition[] skills = catalog.Skills.OrderBy(value => value.Id, StringComparer.Ordinal).ToArray();
        writer.Number(skills.Length);
        foreach (SkillDefinition skill in skills)
        {
            writer.Text(skill.Id); writer.Text(skill.Name); writer.Text(skill.Description); writer.Number(skill.RequiredLevel); writer.Number(skill.PointCost);
            writer.Text(skill.ParentSkillId); writer.Number(skill.TreeRow); writer.Number(skill.TreeColumn); writer.Double(skill.CooldownSeconds);
            writer.Number((int)skill.EffectKind); writer.Double(skill.PowerMultiplier); writer.Double(skill.DurationSeconds); writer.Double(skill.Range);
            writer.Double(skill.HalfAngleDeg); writer.Double(skill.ValuePercent); writer.Double(skill.Distance);
        }
    }

    private sealed class Writer(IncrementalHash hash)
    {
        internal void Text(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Number(bytes.Length);
            hash.AppendData(bytes);
        }

        internal void Number(long value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            hash.AppendData(bytes);
        }

        internal void Double(double value) => Number(BitConverter.DoubleToInt64Bits(value == 0d ? 0d : value));
    }
}
