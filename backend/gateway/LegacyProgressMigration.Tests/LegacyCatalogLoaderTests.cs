using System.Security.Cryptography;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class LegacyCatalogLoaderTests
{
    [Fact]
    public void FileReplacementAfterParseCannotMixValidatorAndCatalogIdentity()
    {
        string directory = Path.Combine(Path.GetTempPath(), "legacy-catalog-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string items = CopyCatalog(directory, "items.json");
            string quests = CopyCatalog(directory, "quests.json");
            string skills = CopyCatalog(directory, "skills.json");
            byte[] originalItems = File.ReadAllBytes(items);
            string replacement = File.ReadAllText(items).Replace("\"maxStack\": 10", "\"maxStack\": 9", StringComparison.Ordinal);

            LegacyValidationContext context = LegacyCatalogLoader.Load(
                items,
                quests,
                skills,
                () => File.WriteAllText(items, replacement));

            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(originalItems)), context.Identity.ItemsSha256);
            Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(items))), context.Identity.ItemsSha256);
            LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(TestData.ValidJson);
            LegacyInventorySlotV1 slot = Assert.IsType<LegacyInventorySlotV1>(Assert.Single(snapshot.Inventory!.Slots!));
            LegacyValidationResult validation = context.Validator.Validate(
                "user-a",
                7,
                snapshot with { Inventory = snapshot.Inventory with { Slots = [slot with { Count = 10 }] } });
            LegacyAssetIdentity potion = Assert.Single(validation.Assets, static asset => asset.ItemId == "potion_small");
            Assert.Equal(10, potion.Quantity);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private static string CopyCatalog(string directory, string fileName)
    {
        string destination = Path.Combine(directory, fileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, fileName), destination);
        return destination;
    }
}
