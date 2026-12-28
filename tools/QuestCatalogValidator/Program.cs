using GatewayServer;

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    Console.WriteLine("Usage: QuestCatalogValidator <quests.json>");
    return 0;
}

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: QuestCatalogValidator <quests.json>");
    return 2;
}

try
{
    if (!QuestCatalog.TryLoad(args[0], out QuestCatalog catalog, out string error))
    {
        Console.Error.WriteLine($"INVALID: {error}");
        return 1;
    }

    Console.WriteLine($"VALID: {catalog.Quests.Count} quests; maxActiveQuests={catalog.MaxActiveQuests}");
    return 0;
}
catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine($"INVALID: Cannot read catalog ({exception.GetType().Name}).");
    return 1;
}
