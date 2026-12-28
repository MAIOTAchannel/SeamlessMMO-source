using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Seamless.Gameplay;
using UnityEditor;
using UnityEngine;

[TestFixture]
public sealed class StarterTownZoneStage4Tests
{
    [Test]
    public void GameplayCatalog_HasUniquePlacedPointsWithExactCanonicalOwners()
    {
        Assert.That(StarterTownGameplayCatalog.GatherPoints.Count, Is.EqualTo(15));
        Assert.That(StarterTownGameplayCatalog.ServicePoints.Count, Is.EqualTo(5));
        var points = StarterTownGameplayCatalog.GatherPoints.Concat(StarterTownGameplayCatalog.ServicePoints).ToArray();
        Assert.That(points.Select(point => point.Id).Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(20));
        Assert.That(points.Select(point => point.HierarchyPath).Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(20));
        foreach (StarterTownGameplayCatalog.Point point in points)
        {
            Assert.That(point.Radius, Is.EqualTo(4));
            Assert.That(StarterTownGameplayCatalog.TryResolveZone(point.X, point.Z, out StarterTownGameplayCatalog.Zone owner), Is.True);
            Assert.That(owner.Id, Is.EqualTo(point.OwnerZoneId), point.Id);
            Assert.That(owner.Name, Is.EqualTo(point.OwnerZoneName), point.Id);
        }
        Assert.That(StarterTownGameplayCatalog.GatherPoints.Select(point => point.MaterialId)
            .Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(5));
        Assert.That(StarterTownGameplayCatalog.ServicePoints.Select(point => point.Kind)
            .OrderBy(kind => kind, StringComparer.Ordinal), Is.EqualTo(new[] { "Crafting", "Guild", "Quest", "Quest", "Shop" }));
    }

    [Test]
    public void InstalledGameplay_ValidatesSceneBindingsWhenStage4ManifestExists()
    {
        string manifest = Path.GetFullPath(Path.Combine(Application.dataPath, "..", StarterTownZoneStage4Installer.ManifestPath));
        if (!File.Exists(manifest)) Assert.Ignore("Stage 4 has not been installed in this checkout.");

        // The local build selection (ProjectSettings/SeamlessBuildSettings.json) is ignored by Git and other tests
        // rewrite EditorBuildSettings, so apply the Stage 3 selection for this check and restore both afterwards.
        string settingsPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", BuildSettingsStore.SettingsPath));
        byte[] previousSettings = File.Exists(settingsPath) ? File.ReadAllBytes(settingsPath) : null;
        EditorBuildSettingsScene[] previousScenes = EditorBuildSettings.scenes;
        try
        {
            StarterTownZoneStage3Installer.ConfigureBuildSceneLists();
            Assert.DoesNotThrow(StarterTownZoneStage4Installer.ValidateInstalledStage4);
        }
        finally
        {
            EditorBuildSettings.scenes = previousScenes;
            if (previousSettings != null)
                File.WriteAllBytes(settingsPath, previousSettings);
            else if (File.Exists(settingsPath))
                File.Delete(settingsPath);
        }
    }

    [Test]
    public void GameplayOptIn_IsExplicitAndDefaultsOff()
    {
        Assert.That(StarterTownGameplayCatalog.IsEnabled(_ => null), Is.False);
        Assert.That(StarterTownGameplayCatalog.IsEnabled(_ => "true"), Is.True);
        Assert.That(StarterTownGameplayCatalog.IsEnabled(_ => "false"), Is.False);
    }
}
