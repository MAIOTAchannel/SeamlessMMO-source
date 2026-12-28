using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class CutoverPlanArtifactTests
{
    [Fact]
    public async Task StrictArtifact_BindsCatalogSnapshotAndOrdersSourcesByLogicalId()
    {
        string directory = Path.Combine(Path.GetTempPath(), "cutover-artifact-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string items = Copy(directory, "items.json"); string quests = Copy(directory, "quests.json"); string skills = Copy(directory, "skills.json");
            LegacyValidationContext validation = LegacyCatalogLoader.Load(items, quests, skills);
            CutoverPlanArtifact artifact = CutoverPlanArtifact.Create(Guid.NewGuid(), Hash("target"), Hash("batch"),
                new CutoverCatalogReference(items, validation.Identity.ItemsSha256), new CutoverCatalogReference(quests, validation.Identity.QuestsSha256), new CutoverCatalogReference(skills, validation.Identity.SkillsSha256), validation.Identity,
                [Source("z", "sqlite", Path.GetFullPath(Path.Combine(directory, "z.db"))), Source("a", "postgres", "LEGACY_A_CONNECTION")]);
            string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["protocolVersion"] = 1, ["operationId"] = artifact.OperationId.ToString("D"), ["targetIdentitySha256"] = artifact.TargetIdentitySha256,
                ["batchManifestSha256"] = artifact.BatchManifestSha256, ["cutoverPlanSha256"] = artifact.CutoverPlanSha256,
                ["catalogs"] = new Dictionary<string, object?>
                {
                    ["items"] = CatalogJson(items, artifact.ItemsCatalog.RawSha256), ["quests"] = CatalogJson(quests, artifact.QuestsCatalog.RawSha256), ["skills"] = CatalogJson(skills, artifact.SkillsCatalog.RawSha256),
                },
                ["catalogIdentity"] = new Dictionary<string, object?> { ["itemsSha256"] = validation.Identity.ItemsSha256, ["questsSha256"] = validation.Identity.QuestsSha256, ["skillsSha256"] = validation.Identity.SkillsSha256 },
                ["sources"] = artifact.Sources.Select(SourceJson).ToArray(),
            });
            string path = Path.Combine(directory, "plan.json"); await File.WriteAllTextAsync(path, json);

            CutoverPlanArtifact parsed = await CutoverPlanArtifact.LoadAsync(path, CancellationToken.None);

            Assert.Equal(["a", "z"], parsed.Sources.Select(static source => source.LogicalId));
            Assert.Equal(validation.Identity, parsed.LoadValidatedCatalogs().Identity);
            Assert.Equal(artifact.CutoverPlanSha256, parsed.CutoverPlanSha256);
            await File.AppendAllTextAsync(items, " ");
            Assert.Equal("CatalogChanged", Assert.Throws<LegacyMigrationException>(() => parsed.LoadValidatedCatalogs()).Code);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("{\"protocolVersion\":1}")]
    [InlineData("{\"protocolVersion\":1,\"protocolVersion\":1}")]
    public void StrictArtifact_RejectsMissingAndDuplicateFields(string json)
        => Assert.Equal("InvalidCutoverPlan", Assert.Throws<LegacyMigrationException>(() => CutoverPlanArtifact.ParseUtf8(System.Text.Encoding.UTF8.GetBytes(json))).Code);

    [Fact]
    public void StrictArtifact_RejectsNestedUnknownWrongTypesInvalidHashPathAndSourceAliases()
    {
        string directory = Path.Combine(Path.GetTempPath(), "cutover-artifact-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CutoverPlanArtifact artifact = CreateArtifact(directory);
            JsonObject root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["catalogs"]!.AsObject()["items"]!.AsObject()["unknown"] = true;
            AssertInvalid(root);

            string duplicateNested = Serialize(artifact);
            string nestedField = "\"rawSha256\":\"" + artifact.ItemsCatalog.RawSha256 + "\"";
            duplicateNested = duplicateNested.Replace(nestedField, nestedField + "," + nestedField, StringComparison.Ordinal);
            Assert.Equal("InvalidCutoverPlan", Assert.Throws<LegacyMigrationException>(() => CutoverPlanArtifact.ParseUtf8(System.Text.Encoding.UTF8.GetBytes(duplicateNested))).Code);

            root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["protocolVersion"] = "1";
            AssertInvalid(root);

            root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["catalogs"]!.AsObject()["items"]!.AsObject()["path"] = 1;
            AssertInvalid(root);

            root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["targetIdentitySha256"] = "not-a-hash";
            AssertInvalid(root);

            root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["catalogs"]!.AsObject()["items"]!.AsObject()["path"] = "relative-items.json";
            AssertInvalid(root);

            root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["sources"]!.AsArray()[0]!.AsObject()["connectionReference"] = "Host=legacy;Database=progress";
            AssertInvalid(root);

            root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            JsonArray sources = root["sources"]!.AsArray();
            sources[1]!.AsObject()["sourceIdentitySha256"] = sources[0]!.AsObject()["sourceIdentitySha256"]!.GetValue<string>();
            AssertInvalid(root);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void StrictArtifact_EnforcesArtifactAndStringBoundsAndCopiesSources()
    {
        Assert.Equal("InvalidCutoverPlan", Assert.Throws<LegacyMigrationException>(() =>
            CutoverPlanArtifact.ParseUtf8(new byte[CutoverPlanArtifact.MaximumArtifactBytes + 1])).Code);

        string directory = Path.Combine(Path.GetTempPath(), "cutover-artifact-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CutoverPlanArtifact artifact = CreateArtifact(directory);
            JsonObject root = JsonNode.Parse(Serialize(artifact))!.AsObject();
            root["sources"]!.AsArray()[0]!.AsObject()["logicalId"] = new string('x', 4_097);
            AssertInvalid(root);

            CutoverPlanSource[] sourceInput = [Source("original", "sqlite", Path.GetFullPath(Path.Combine(directory, "original.db")))];
            CutoverPlanArtifact copied = CutoverPlanArtifact.Create(Guid.NewGuid(), Hash("target-copy"), Hash("batch-copy"), artifact.ItemsCatalog, artifact.QuestsCatalog, artifact.SkillsCatalog, artifact.CatalogIdentity, sourceInput);
            sourceInput[0] = Source("mutated", "sqlite", Path.GetFullPath(Path.Combine(directory, "mutated.db")));
            Assert.Equal("original", copied.Sources.Single().LogicalId);
            Assert.Throws<NotSupportedException>(() => ((IList<CutoverPlanSource>)copied.Sources)[0] = sourceInput[0]);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static CutoverPlanArtifact CreateArtifact(string directory)
    {
        string items = Copy(directory, "items.json"); string quests = Copy(directory, "quests.json"); string skills = Copy(directory, "skills.json");
        LegacyValidationContext validation = LegacyCatalogLoader.Load(items, quests, skills);
        return CutoverPlanArtifact.Create(Guid.NewGuid(), Hash("target"), Hash("batch"),
            new CutoverCatalogReference(items, validation.Identity.ItemsSha256), new CutoverCatalogReference(quests, validation.Identity.QuestsSha256), new CutoverCatalogReference(skills, validation.Identity.SkillsSha256), validation.Identity,
            [Source("a", "postgres", "LEGACY_A_CONNECTION"), Source("z", "sqlite", Path.GetFullPath(Path.Combine(directory, "z.db")))]);
    }

    private static string Serialize(CutoverPlanArtifact artifact) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["protocolVersion"] = artifact.Version, ["operationId"] = artifact.OperationId.ToString("D"), ["targetIdentitySha256"] = artifact.TargetIdentitySha256,
        ["batchManifestSha256"] = artifact.BatchManifestSha256, ["cutoverPlanSha256"] = artifact.CutoverPlanSha256,
        ["catalogs"] = new Dictionary<string, object?> { ["items"] = CatalogJson(artifact.ItemsCatalog.Path, artifact.ItemsCatalog.RawSha256), ["quests"] = CatalogJson(artifact.QuestsCatalog.Path, artifact.QuestsCatalog.RawSha256), ["skills"] = CatalogJson(artifact.SkillsCatalog.Path, artifact.SkillsCatalog.RawSha256) },
        ["catalogIdentity"] = new Dictionary<string, object?> { ["itemsSha256"] = artifact.CatalogIdentity.ItemsSha256, ["questsSha256"] = artifact.CatalogIdentity.QuestsSha256, ["skillsSha256"] = artifact.CatalogIdentity.SkillsSha256 },
        ["sources"] = artifact.Sources.Select(SourceJson).ToArray(),
    });

    private static void AssertInvalid(JsonObject root)
        => Assert.Equal("InvalidCutoverPlan", Assert.Throws<LegacyMigrationException>(() => CutoverPlanArtifact.ParseUtf8(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString()))).Code);

    private static CutoverPlanSource Source(string id, string kind, string reference)
        => new(id, kind, reference, Hash("identity-" + id), Hash("manifest-" + id), Hash("source-plan-" + id));
    private static Dictionary<string, object?> CatalogJson(string path, string hash) => new() { ["path"] = path, ["rawSha256"] = hash };
    private static Dictionary<string, object?> SourceJson(CutoverPlanSource source) => new()
    { ["logicalId"] = source.LogicalId, ["storeKind"] = source.StoreKind, ["connectionReference"] = source.ConnectionReference, ["sourceIdentitySha256"] = source.SourceIdentitySha256, ["sourceManifestSha256"] = source.SourceManifestSha256, ["planSha256"] = source.PlanSha256 };
    private static string Copy(string directory, string name) { string path=Path.Combine(directory,name); File.Copy(Path.Combine(AppContext.BaseDirectory,name),path); return Path.GetFullPath(path); }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
}
