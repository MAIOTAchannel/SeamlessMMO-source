using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class LegacyManifestTests
{
    [Fact]
    public void Manifest_IsOrdinallySortedAndIndependentOfSourceEnumerationOrder()
    {
        LegacyStoredRecord a = TestData.Record("a", 2);
        LegacyStoredRecord b = TestData.Record("b", 1);

        LegacyInspectionReport first = LegacyManifestBuilder.Build("inspect", "Sqlite", "source", [b, a], null);
        LegacyInspectionReport second = LegacyManifestBuilder.Build("inspect", "Sqlite", "source", [a, b], null);

        Assert.Equal(new[] { "a", "b" }, first.Records.Select(static entry => entry.UserId));
        Assert.Equal(first.SourceManifestSha256, second.SourceManifestSha256);
        Assert.Null(first.PlanSha256);
        Assert.True(first.Passed);
        Assert.All(first.Records, static entry => Assert.Null(entry.IsValid));
    }

    [Fact]
    public void SourceManifestHash_ChangesWithRevisionPayloadOrSource()
    {
        string baseline = LegacyManifestBuilder.Build("inspect", "Sqlite", "source", [TestData.Record("a")], null).SourceManifestSha256;

        Assert.NotEqual(baseline, LegacyManifestBuilder.Build("inspect", "Sqlite", "source", [TestData.Record("a", 2)], null).SourceManifestSha256);
        Assert.NotEqual(baseline, LegacyManifestBuilder.Build("inspect", "Sqlite", "source", [TestData.Record("a", payload: "{}")], null).SourceManifestSha256);
        Assert.NotEqual(baseline, LegacyManifestBuilder.Build("inspect", "Sqlite", "other", [TestData.Record("a")], null).SourceManifestSha256);
    }

    [Fact]
    public void DryRunPlanHash_BindsCatalogIdentityAndDerivedPlan()
    {
        LegacyCatalogIdentity identity = TestData.CreateCatalogIdentity();
        LegacyInspectionReport baseline = LegacyManifestBuilder.Build(
            "dry-run", "Sqlite", "source", [TestData.Record("user")], TestData.CreateValidator(), identity);
        LegacyInspectionReport changedCatalog = LegacyManifestBuilder.Build(
            "dry-run", "Sqlite", "source", [TestData.Record("user")], TestData.CreateValidator(),
            identity with { ItemsSha256 = new string('0', 64) });

        Assert.NotNull(baseline.PlanSha256);
        Assert.Equal(baseline.SourceManifestSha256, changedCatalog.SourceManifestSha256);
        Assert.NotEqual(baseline.PlanSha256, changedCatalog.PlanSha256);
        Assert.NotEmpty(baseline.Records[0].Assets);
    }

    [Fact]
    public void DryRun_RecordsValidationFailureWithoutPayloadOrExceptionText()
    {
        LegacyInspectionReport report = LegacyManifestBuilder.Build(
            "dry-run", "Sqlite", "source", [TestData.Record("user", payload: "{\"SchemaVersion\":2}")],
            TestData.CreateValidator(), TestData.CreateCatalogIdentity());

        Assert.False(report.Passed);
        Assert.NotNull(report.PlanSha256);
        LegacyValidationIssue issue = Assert.Single(report.Records[0].Issues);
        Assert.Equal("UnsupportedLegacySchema", issue.Code);
        Assert.DoesNotContain("SchemaVersion", report.Records[0].PayloadSha256, StringComparison.Ordinal);
    }
}
