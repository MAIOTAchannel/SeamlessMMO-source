using System.Security.Cryptography;
using System.Text;
using GatewayServer;

namespace Seamless.LegacyProgress;

internal sealed record LegacyCatalogIdentity(
    string ItemsSha256,
    string QuestsSha256,
    string SkillsSha256);

internal sealed record LegacyValidationContext(
    LegacyValidator Validator,
    LegacyCatalogIdentity Identity,
    ItemCatalog Items);

internal static class LegacyCatalogLoader
{
    private const long MaxCatalogBytes = 16_777_216;

    internal static LegacyValidationContext Load(
        string itemsPath,
        string questsPath,
        string skillsPath,
        Action? afterParse = null)
    {
        CatalogSnapshot itemsSnapshot = ReadSnapshot(itemsPath);
        CatalogSnapshot questsSnapshot = ReadSnapshot(questsPath);
        CatalogSnapshot skillsSnapshot = ReadSnapshot(skillsPath);

        if (!ItemCatalog.TryParse(itemsSnapshot.Json, out ItemCatalog items, out _))
            throw new LegacyMigrationException("InvalidItemCatalog", "The legacy item catalog could not be loaded.");
        if (!QuestCatalog.TryParse(questsSnapshot.Json, out QuestCatalog quests, out _))
            throw new LegacyMigrationException("InvalidQuestCatalog", "The legacy quest catalog could not be loaded.");
        if (!SkillCatalog.TryParse(skillsSnapshot.Json, out SkillCatalog skills, out _))
            throw new LegacyMigrationException("InvalidSkillCatalog", "The legacy skill catalog could not be loaded.");

        afterParse?.Invoke();
        var identity = new LegacyCatalogIdentity(
            Hash(itemsSnapshot.Bytes),
            Hash(questsSnapshot.Bytes),
            Hash(skillsSnapshot.Bytes));
        return new LegacyValidationContext(new LegacyValidator(items, quests, skills), identity, items);
    }

    private static CatalogSnapshot ReadSnapshot(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxCatalogBytes)
                throw new LegacyMigrationException("InvalidLegacyCatalog", "A legacy catalog is missing or exceeds the supported size.");
            byte[] bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return new CatalogSnapshot(bytes, reader.ReadToEnd());
        }
        catch (LegacyMigrationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LegacyMigrationException("InvalidLegacyCatalog", "A legacy catalog could not be read.", exception);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record CatalogSnapshot(byte[] Bytes, string Json);
}
