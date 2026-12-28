using System.Text.Json;
using GatewayServer;
using Seamless.LegacyProgress;

return await LegacyMigrationCli.RunAsync(args);

internal static class LegacyMigrationCli
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length > 0 && args[0] is "status" or "freeze" or "apply" or "rollback-freeze")
            return await CutoverCli.RunAsync(args);
        if (args.Length > 0 && args[0] is "guild-status" or "guild-dry-run" or "guild-freeze" or "guild-apply" or "guild-rollback-freeze")
            return await GuildCutoverCli.RunAsync(args);
        LegacyMigrationOptions options;
        try
        {
            options = LegacyMigrationOptions.Parse(args);
        }
        catch (LegacyMigrationException exception)
        {
            Console.Error.WriteLine(exception.Code + ": " + exception.Message);
            Console.Error.WriteLine(LegacyMigrationOptions.Usage);
            return 2;
        }

        try
        {
            await using ILegacyProgressReader reader = options.CreateReader();
            IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(
                new LegacyReadLimits(options.MaxRecords, options.MaxPayloadBytes, options.MaxTotalPayloadBytes), CancellationToken.None);
            LegacyValidationContext? validation = options.Mode == "dry-run" ? LoadValidator(options) : null;
            LegacyInspectionReport report = LegacyManifestBuilder.Build(
                options.Mode,
                reader.SourceKind,
                reader.SourceIdentitySha256,
                records,
                validation?.Validator,
                validation?.Identity);
            string json = JsonSerializer.Serialize(report, JsonOptions);
            if (options.OutputPath is null) Console.WriteLine(json);
            else await WriteNewFileAsync(options.OutputPath, json, CancellationToken.None);
            return report.Passed ? 0 : 1;
        }
        catch (LegacyMigrationException exception)
        {
            Console.Error.WriteLine(exception.Code + ": " + exception.Message);
            return 1;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("UnexpectedFailure: The legacy source could not be inspected.");
            return 1;
        }
    }

    private static LegacyValidationContext LoadValidator(LegacyMigrationOptions options)
        => LegacyCatalogLoader.Load(options.ItemCatalogPath, options.QuestCatalogPath, options.SkillCatalogPath);

    internal static async Task WriteNewFileAsync(string path, string contents, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        try
        {
            await using FileStream stream = new(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(contents.AsMemory(), cancellationToken);
        }
        catch (IOException exception)
        {
            throw new LegacyMigrationException("OutputUnavailable", "The output file could not be created; existing files are not overwritten.", exception);
        }
    }
}

internal static class GuildCutoverCli
{
    private const string TargetConnectionVariable = "PROGRESS_POSTGRES_CONNECTION_STRING";
    private const string Usage = "Usage: LegacyProgressMigration <guild-status|guild-dry-run|guild-freeze|guild-apply|guild-rollback-freeze> --plan parent.json --guild-plan guild.json --journal guild.journal [--output new-file].";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args)
    {
        GuildCutoverCliOptions options;
        try { options = GuildCutoverCliOptions.Parse(args); }
        catch (LegacyMigrationException exception)
        {
            Console.Error.WriteLine(exception.Code);
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            if (options.OutputPath is not null && File.Exists(options.OutputPath))
                throw new LegacyMigrationException("OutputUnavailable", "The output file already exists.");
            string? target = Environment.GetEnvironmentVariable(TargetConnectionVariable);
            if (string.IsNullOrWhiteSpace(target))
                throw new LegacyMigrationException("TargetUnavailable", "The canonical target is unavailable.");

            (CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild) = await GuildCutoverPlanArtifact.LoadBoundAsync(options.PlanPath, options.GuildPlanPath, CancellationToken.None);
            await using GuildCutoverArtifactExecutionContext context = GuildCutoverPlanArtifactFactory.Create(parent, guild);
            var coordinator = new GuildCutoverCoordinator(target);
            GuildCutoverCoordinatorStatus status = await coordinator.StatusAsync(parent, guild, context.CoordinatorSources, options.JournalPath, CancellationToken.None);
            GuildCliResult result = await ExecuteAsync(options.Mode, target, coordinator, context, status, options.JournalPath);
            string output = JsonSerializer.Serialize(CreateOutput(result, context, status), JsonOptions);
            Console.WriteLine(result.Code);
            if (options.OutputPath is not null)
            {
                try { await LegacyMigrationCli.WriteNewFileAsync(options.OutputPath, output, CancellationToken.None); }
                catch (LegacyMigrationException exception) when (exception.Code == "OutputUnavailable")
                {
                    Console.Error.WriteLine("OutputAfterOperation");
                    return 3;
                }
            }
            return 0;
        }
        catch (LegacyMigrationException exception)
        {
            Console.Error.WriteLine(exception.Code);
            return ExitCode(exception.Code);
        }
        catch
        {
            Console.Error.WriteLine("Unavailable");
            return 3;
        }
    }

    private static async Task<GuildCliResult> ExecuteAsync(
        string mode,
        string target,
        GuildCutoverCoordinator coordinator,
        GuildCutoverArtifactExecutionContext context,
        GuildCutoverCoordinatorStatus status,
        string journalPath)
    {
        switch (mode)
        {
            case "guild-status":
                return await StatusResultAsync(target, context, status);
            case "guild-freeze":
                if (status.SchemaVersion != 1) throw new LegacyMigrationException("GuildFreezeRequiresV1", "Guild fencing requires the exact V1 parent cutover.");
                if (status.Phase == "RecoveryRequired") throw new LegacyMigrationException("RecoveryRequired", "The guild fence status requires recovery.");
                await coordinator.FreezeAsync(context.ParentArtifact, context.GuildArtifact, context.CoordinatorSources, journalPath, CancellationToken.None);
                return new GuildCliResult("Frozen", null);
            case "guild-rollback-freeze":
                if (status.SchemaVersion != 1 || status.Phase == "ForwardRequired") throw new LegacyMigrationException("RollbackDenied", "The parent player cutover has advanced.");
                await coordinator.RollbackAsync(context.ParentArtifact, context.GuildArtifact, context.CoordinatorSources, journalPath, CancellationToken.None);
                return new GuildCliResult("RolledBack", null);
            case "guild-dry-run":
                RequireV3Forward(status);
                await using (var importer = new CanonicalGuildImporter(target))
                {
                    CanonicalGuildImportStatus inspected = await importer.InspectAsync(context.ParentArtifact, context.GuildArtifact, context.ImporterSources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
                    return new GuildCliResult(inspected.State is "Pending" or "Importing" ? "DryRunReady" : "ReadyAlreadyApplied", inspected);
                }
            case "guild-apply":
                RequireV3Forward(status);
                await using (var importer = new CanonicalGuildImporter(target))
                {
                    CanonicalGuildImportStatus inspected = await importer.InspectAsync(context.ParentArtifact, context.GuildArtifact, context.ImporterSources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
                    if (inspected.State == "Ready") return new GuildCliResult("ReadyAlreadyApplied", inspected);
                    CanonicalGuildImportResult applied = await importer.ImportAsync(context.ParentArtifact, context.GuildArtifact, context.ImporterSources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
                    return new GuildCliResult(applied.Outcome == "AlreadyApplied" ? "ReadyAlreadyApplied" : "Applied", new CanonicalGuildImportStatus("Ready", applied.ImportedGuilds + applied.ExistingGuilds, applied.ImportedGuilds + applied.ExistingGuilds));
                }
            default:
                throw new LegacyMigrationException("InvalidArguments", "The guild cutover command is invalid.");
        }
    }

    private static async Task<GuildCliResult> StatusResultAsync(string target, GuildCutoverArtifactExecutionContext context, GuildCutoverCoordinatorStatus status)
    {
        if (status.Phase != "ForwardRequired") return new GuildCliResult(status.Phase, null);
        if (status.SchemaVersion is 1 or 2) return new GuildCliResult("ForwardRequiredV" + status.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), null);
        if (status.SchemaVersion != 3) return new GuildCliResult("RecoveryRequired", null);
        await using var importer = new CanonicalGuildImporter(target);
        CanonicalGuildImportStatus inspected = await importer.InspectAsync(context.ParentArtifact, context.GuildArtifact, context.ImporterSources, new LegacyReadLimits(), new LegacyReadLimits(), CancellationToken.None);
        return new GuildCliResult(inspected.State, inspected);
    }

    private static void RequireV3Forward(GuildCutoverCoordinatorStatus status)
    {
        if (status.Phase == "RecoveryRequired") throw new LegacyMigrationException("RecoveryRequired", "The guild cutover status requires recovery.");
        if (status.SchemaVersion != 3) throw new LegacyMigrationException("GuildApplyRequiresV3", "Guild import requires exact canonical V3.");
        if (status.Phase != "ForwardRequired") throw new LegacyMigrationException("CutoverOperationConflict", "The parent player cutover must be completed before guild import.");
    }

    private static Dictionary<string, object?> CreateOutput(GuildCliResult result, GuildCutoverArtifactExecutionContext context, GuildCutoverCoordinatorStatus status)
        => new(StringComparer.Ordinal)
        {
            ["code"] = result.Code,
            ["protocolVersion"] = GuildCutoverPlanArtifact.ProtocolVersion,
            ["schemaVersion"] = status.SchemaVersion,
            ["parentOperationId"] = context.ParentArtifact.OperationId.ToString("D"),
            ["guildOperationId"] = context.GuildArtifact.GuildOperationId.ToString("D"),
            ["targetIdentitySha256"] = context.GuildArtifact.TargetIdentitySha256,
            ["parentCutoverPlanSha256"] = context.ParentArtifact.CutoverPlanSha256,
            ["guildPlanSha256"] = context.GuildArtifact.GuildPlanSha256,
            ["sourceManifestSha256"] = context.GuildArtifact.GuildBatchManifestSha256,
            ["batchManifestSha256"] = context.GuildArtifact.GuildPlanSha256,
            ["parentOperationPhase"] = status.Phase,
            ["importState"] = result.Import?.State,
            ["guildCount"] = result.Import?.GuildCount,
            ["markerCount"] = result.Import?.MarkerCount,
        };

    private static int ExitCode(string code) => code is
        "RecoveryRequired" or "JournalUnavailable" or "JournalCorrupt" or "TargetUnavailable" or "CutoverLockLost" or "CutoverBusy" or
        "InvalidTargetConnection" or "MissingPostgresConnection" or "InvalidPostgresConnection" or "LegacySourceUnavailable" or "OutputAfterOperation" ? 3 : 1;

    private sealed record GuildCliResult(string Code, CanonicalGuildImportStatus? Import);

    private sealed record GuildCutoverCliOptions(string Mode, string PlanPath, string GuildPlanPath, string JournalPath, string? OutputPath)
    {
        internal static GuildCutoverCliOptions Parse(string[] args)
        {
            if (args.Length < 7 || args[0] is not ("guild-status" or "guild-dry-run" or "guild-freeze" or "guild-apply" or "guild-rollback-freeze")) throw Invalid();
            string? plan = null; string? guildPlan = null; string? journal = null; string? output = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 1; index < args.Length; index += 2)
            {
                if (index + 1 >= args.Length || !names.Add(args[index])) throw Invalid();
                switch (args[index])
                {
                    case "--plan": plan = ResolvePath(args[index + 1]); break;
                    case "--guild-plan": guildPlan = ResolvePath(args[index + 1]); break;
                    case "--journal": journal = ResolvePath(args[index + 1]); break;
                    case "--output": output = ResolvePath(args[index + 1]); break;
                    default: throw Invalid();
                }
            }
            if (plan is null || guildPlan is null || journal is null) throw Invalid();
            return new GuildCutoverCliOptions(args[0], plan, guildPlan, journal, output);
        }

        private static string ResolvePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            try { return Path.GetFullPath(value); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { throw Invalid(); }
        }

        private static LegacyMigrationException Invalid() => new("InvalidArguments", "The guild cutover command arguments are invalid.");
    }
}

internal static class CutoverCli
{
    private const string TargetConnectionVariable = "PROGRESS_POSTGRES_CONNECTION_STRING";
    private const string Usage = "Usage: LegacyProgressMigration <status|freeze|apply|rollback-freeze> --plan strict-json --journal path [--output new-file].";

    internal static async Task<int> RunAsync(string[] args)
    {
        CutoverCliOptions options;
        try { options = CutoverCliOptions.Parse(args); }
        catch (LegacyMigrationException exception)
        {
            Console.Error.WriteLine(exception.Code);
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            if (options.OutputPath is not null && File.Exists(options.OutputPath))
                throw new LegacyMigrationException("OutputUnavailable", "The output file already exists.");
            string? target = Environment.GetEnvironmentVariable(TargetConnectionVariable);
            if (string.IsNullOrWhiteSpace(target)) throw new LegacyMigrationException("TargetUnavailable", "The canonical target is unavailable.");
            CutoverPlanArtifact artifact = await CutoverPlanArtifact.LoadAsync(options.PlanPath, CancellationToken.None);
            await using CutoverArtifactExecutionContext context = CutoverPlanArtifactFactory.Create(artifact);
            var coordinator = new CutoverCoordinator(target);
            string code;
            switch (options.Mode)
            {
                case "freeze":
                    await coordinator.FreezeAsync(context.Claim, context.CoordinatorSources, options.JournalPath, CancellationToken.None);
                    code = "Frozen";
                    break;
                case "rollback-freeze":
                    await coordinator.RollbackFreezeAsync(context.Claim, context.CoordinatorSources, options.JournalPath, CancellationToken.None);
                    code = "RolledBack";
                    break;
                case "apply":
                    await using (var importer = new CanonicalProgressImporter(target))
                    {
                        CutoverCoordinatorStatus applyStatus = await coordinator.StatusAsync(context.Claim, context.CoordinatorSources, options.JournalPath, CancellationToken.None);
                        if (applyStatus.OperationPhase == "Completed")
                        {
                            await VerifyCompletedAsync(importer, context);
                            code = "AlreadyApplied";
                        }
                        else
                        {
                            if (applyStatus.OperationPhase != "Frozen") throw new LegacyMigrationException("CutoverOperationConflict", "The operation is not Frozen.");
                            CanonicalImportResult result = await importer.ImportAsync(context.Claim, context.ImportSources, context.Validation, new LegacyReadLimits(), CancellationToken.None);
                            code = result.Outcome;
                        }
                    }
                    break;
                case "status":
                    CutoverCoordinatorStatus status = await coordinator.StatusAsync(context.Claim, context.CoordinatorSources, options.JournalPath, CancellationToken.None);
                    if (status.OperationPhase == "Completed")
                    {
                        await using var importer = new CanonicalProgressImporter(target);
                        await VerifyCompletedAsync(importer, context);
                        code = "Completed";
                    }
                    else code = status.OperationPhase ?? status.TargetState;
                    break;
                default:
                    throw new LegacyMigrationException("InvalidArguments", "The cutover command is invalid.");
            }
            string output = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["code"] = code, ["protocolVersion"] = CutoverPlanArtifact.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["operationId"] = context.Claim.OperationId.ToString("D"), ["targetIdentitySha256"] = context.Claim.TargetIdentitySha256,
                ["cutoverPlanSha256"] = context.Claim.CutoverPlanSha256, ["batchManifestSha256"] = context.Claim.BatchManifestSha256,
            });
            Console.WriteLine(code);
            if (options.OutputPath is not null)
            {
                try { await LegacyMigrationCli.WriteNewFileAsync(options.OutputPath, output, CancellationToken.None); }
                catch (LegacyMigrationException exception) when (exception.Code == "OutputUnavailable")
                {
                    Console.Error.WriteLine("OutputUnavailable");
                    return 3;
                }
            }
            return 0;
        }
        catch (LegacyMigrationException exception)
        {
            Console.Error.WriteLine(exception.Code);
            return ExitCode(exception.Code);
        }
        catch
        {
            Console.Error.WriteLine("Unavailable");
            return 3;
        }
    }

    private static int ExitCode(string code) => code is
        "RecoveryRequired" or "JournalUnavailable" or "JournalCorrupt" or "TargetUnavailable" or "CutoverLockLost" or
        "InvalidTargetConnection" or "MissingPostgresConnection" or "InvalidPostgresConnection" or "LegacySourceUnavailable" ? 3 : 1;

    private static async Task VerifyCompletedAsync(CanonicalProgressImporter importer, CutoverArtifactExecutionContext context)
    {
        try
        {
            _ = await importer.VerifyAppliedAsync(context.Claim, context.ImportSources, context.Validation, new LegacyReadLimits(), CancellationToken.None);
        }
        catch (LegacyMigrationException exception) when (exception.Code == "ImportVerificationFailed")
        {
            throw new LegacyMigrationException("RecoveryRequired", "The completed cutover no longer matches its reviewed snapshot.", exception);
        }
    }

    private sealed record CutoverCliOptions(string Mode, string PlanPath, string JournalPath, string? OutputPath)
    {
        internal static CutoverCliOptions Parse(string[] args)
        {
            if (args.Length < 5 || args[0] is not ("status" or "freeze" or "apply" or "rollback-freeze"))
                throw Invalid();
            string? plan = null;
            string? journal = null;
            string? output = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 1; index < args.Length; index += 2)
            {
                if (index + 1 >= args.Length || !names.Add(args[index])) throw Invalid();
                string value = args[index + 1];
                switch (args[index])
                {
                    case "--plan": plan = ResolvePath(value); break;
                    case "--journal": journal = ResolvePath(value); break;
                    case "--output": output = ResolvePath(value); break;
                    default: throw Invalid();
                }
            }
            if (plan is null || journal is null) throw Invalid();
            return new CutoverCliOptions(args[0], plan, journal, output);
        }

        private static string ResolvePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            try { return Path.GetFullPath(value); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { throw Invalid(); }
        }

        private static LegacyMigrationException Invalid() => new("InvalidArguments", "The cutover command arguments are invalid.");
    }
}

internal sealed record LegacyMigrationOptions
{
    internal const string PostgresConnectionVariable = "LEGACY_PROGRESS_POSTGRES_CONNECTION_STRING";
    internal const string Usage = "Usage: LegacyProgressMigration <inspect|dry-run> --store <sqlite|postgres> [--sqlite-path path] [--output new-file] [--items path] [--quests path] [--skills path] [--max-records 1..1000000] [--max-payload-bytes 1..16777216] [--max-total-payload-bytes 1..1073741824]. PostgreSQL credentials are read only from LEGACY_PROGRESS_POSTGRES_CONNECTION_STRING.";

    internal required string Mode { get; init; }
    internal required string Store { get; init; }
    internal string? SqlitePath { get; init; }
    internal string? OutputPath { get; init; }
    internal string ItemCatalogPath { get; init; } = Path.Combine(AppContext.BaseDirectory, ItemCatalog.DefaultFileName);
    internal string QuestCatalogPath { get; init; } = Path.Combine(AppContext.BaseDirectory, QuestCatalog.DefaultFileName);
    internal string SkillCatalogPath { get; init; } = Path.Combine(AppContext.BaseDirectory, SkillCatalog.DefaultFileName);
    internal int MaxRecords { get; init; } = 100_000;
    internal int MaxPayloadBytes { get; init; } = 1_048_576;
    internal long MaxTotalPayloadBytes { get; init; } = 268_435_456;

    internal static LegacyMigrationOptions Parse(string[] args)
    {
        if (args.Length < 3 || args[0] is not ("inspect" or "dry-run"))
            throw new LegacyMigrationException("InvalidArguments", "The first argument must be inspect or dry-run.");

        string? store = null;
        string? sqlitePath = null;
        string? output = null;
        string? items = null;
        string? quests = null;
        string? skills = null;
        int maxRecords = 100_000;
        int maxPayloadBytes = 1_048_576;
        long maxTotalPayloadBytes = 268_435_456;
        for (int index = 1; index < args.Length; index++)
        {
            string name = args[index];
            if (++index >= args.Length) throw new LegacyMigrationException("InvalidArguments", "An option value is missing.");
            string value = args[index];
            switch (name)
            {
                case "--store": store = value; break;
                case "--sqlite-path": sqlitePath = value; break;
                case "--output": output = ResolvePath(value); break;
                case "--items": items = ResolvePath(value); break;
                case "--quests": quests = ResolvePath(value); break;
                case "--skills": skills = ResolvePath(value); break;
                case "--max-records": maxRecords = ParseRange(name, value, 1, LegacyReadLimits.AbsoluteMaxRecords); break;
                case "--max-payload-bytes": maxPayloadBytes = ParseRange(name, value, 1, LegacyReadLimits.AbsoluteMaxPayloadBytes); break;
                case "--max-total-payload-bytes": maxTotalPayloadBytes = ParseLongRange(name, value, 1, LegacyReadLimits.AbsoluteMaxTotalPayloadBytes); break;
                default: throw new LegacyMigrationException("InvalidArguments", "An unknown option was supplied.");
            }
        }

        if (store is not ("sqlite" or "postgres"))
            throw new LegacyMigrationException("InvalidArguments", "--store must be sqlite or postgres.");
        if (store == "sqlite" && string.IsNullOrWhiteSpace(sqlitePath))
            throw new LegacyMigrationException("InvalidArguments", "--sqlite-path is required for SQLite.");
        if (store == "postgres" && sqlitePath is not null)
            throw new LegacyMigrationException("InvalidArguments", "--sqlite-path cannot be used for PostgreSQL.");

        return new LegacyMigrationOptions
        {
            Mode = args[0],
            Store = store,
            SqlitePath = sqlitePath is null ? null : ResolvePath(sqlitePath),
            OutputPath = output,
            ItemCatalogPath = items ?? Path.Combine(AppContext.BaseDirectory, ItemCatalog.DefaultFileName),
            QuestCatalogPath = quests ?? Path.Combine(AppContext.BaseDirectory, QuestCatalog.DefaultFileName),
            SkillCatalogPath = skills ?? Path.Combine(AppContext.BaseDirectory, SkillCatalog.DefaultFileName),
            MaxRecords = maxRecords,
            MaxPayloadBytes = maxPayloadBytes,
            MaxTotalPayloadBytes = maxTotalPayloadBytes,
        };
    }

    internal ILegacyProgressReader CreateReader()
        => Store == "sqlite"
            ? new SqliteLegacyProgressReader(SqlitePath!)
            : new PostgresLegacyProgressReader(Environment.GetEnvironmentVariable(PostgresConnectionVariable) ?? string.Empty);

    private static int ParseRange(string name, string value, int minimum, int maximum)
        => int.TryParse(value, out int parsed) && parsed >= minimum && parsed <= maximum
            ? parsed
            : throw new LegacyMigrationException("InvalidArguments", name + " is outside the supported range.");

    private static long ParseLongRange(string name, string value, long minimum, long maximum)
        => long.TryParse(value, out long parsed) && parsed >= minimum && parsed <= maximum
            ? parsed
            : throw new LegacyMigrationException("InvalidArguments", name + " is outside the supported range.");

    private static string ResolvePath(string value)
    {
        try { return Path.GetFullPath(value); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LegacyMigrationException("InvalidArguments", "A supplied path is invalid.", exception);
        }
    }
}
