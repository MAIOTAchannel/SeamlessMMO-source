using GatewayServer;

var dir = args.Single();
if (!ItemCatalog.TryLoad(Path.Combine(dir, "items.json"), out var items, out var error))
    throw new InvalidDataException(error);
if (!QuestCatalog.TryLoad(Path.Combine(dir, "quests.json"), out var quests, out error))
    throw new InvalidDataException(error);
if (!SkillCatalog.TryLoad(Path.Combine(dir, "skills.json"), out var skills, out error))
    throw new InvalidDataException(error);
Console.WriteLine($"{items.CatalogVersion} {ProgressCatalogBundleFingerprint.Create(items, quests, skills)}");
Console.WriteLine($"{ItemCatalog.Empty.CatalogVersion} {ProgressCatalogBundleFingerprint.Create(ItemCatalog.Empty, QuestCatalog.Empty, SkillCatalog.Empty)}");
