using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class StarterTownZonePartitionTests
{
    private readonly List<Object> _created = new();

    [TearDown]
    public void TearDown()
    {
        foreach (Object item in _created)
            Object.DestroyImmediate(item);
        _created.Clear();
    }

    [Test]
    public void Manifest_UsesMeasuredFinalSeamsZeroOriginsAndSafeCapsuleCenters()
    {
        Assert.That(StarterTownZonePartitionGenerator.ValidateManifest(), Is.Empty);
        Assert.That(StarterTownZonePartitionGenerator.Manifest.Select(zone => zone.ZoneName), Is.EqualTo(new[]
        {
            "StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth",
        }));
        Assert.That(StarterTownZonePartitionGenerator.Manifest.Select(zone => zone.ZoneIntId), Is.EqualTo(new[] { 21, 22, 23, 24 }));
        Assert.That(StarterTownZonePartitionGenerator.Manifest.All(zone => zone.Origin == Vector3.zero), Is.True);

        StarterTownZonePartitionGenerator.ZoneDefinition town = Zone("StarterTown");
        StarterTownZonePartitionGenerator.ZoneDefinition west = Zone("StarterTownWest");
        StarterTownZonePartitionGenerator.ZoneDefinition east = Zone("StarterTownEast");
        StarterTownZonePartitionGenerator.ZoneDefinition south = Zone("StarterTownSouth");
        Assert.That(west.MaxX, Is.EqualTo(-255f));
        Assert.That(town.MinX, Is.EqualTo(-255f));
        Assert.That(town.MaxX, Is.EqualTo(-10f));
        Assert.That(east.MinX, Is.EqualTo(-10f));
        Assert.That(town.MinZ, Is.EqualTo(-100f));
        Assert.That(south.MaxZ, Is.EqualTo(-100f));
        Assert.That(town.ScenePath, Does.EndWith("/StarterTownCore.unity"));
        Assert.That(west.ScenePath, Does.EndWith("/StarterTownWest.unity"));
        Assert.That(town.SafeSpawnPosition, Is.EqualTo(new Vector3(-34f, 15.1903086f, 33f)));
        Assert.That(west.SafeSpawnPosition, Is.EqualTo(new Vector3(-295f, 32.76586f, 90f)));
        Assert.That(east.SafeSpawnPosition, Is.EqualTo(new Vector3(15f, 16.02765f, 35f)));
        Assert.That(south.SafeSpawnPosition, Is.EqualTo(new Vector3(-25f, 19.0096989f, -170f)));
    }

    [Test]
    public void Manifest_TilesEveryInteriorPointAndAssignsBothJunctionsExactlyOnce()
    {
        IReadOnlyList<StarterTownZonePartitionGenerator.ZoneDefinition> zones = StarterTownZonePartitionGenerator.Manifest;
        for (float x = -549.5f; x < 550f; x += 5f)
        for (float z = -599.5f; z < 650f; z += 5f)
            Assert.That(zones.Count(zone => zone.Contains(new Vector2(x, z))), Is.EqualTo(1), $"({x}, {z})");

        // Half-open ownership makes each three-way junction deterministic.
        Assert.That(zones.Single(zone => zone.Contains(new Vector2(-255f, -100f))).ZoneName, Is.EqualTo("StarterTown"));
        Assert.That(zones.Single(zone => zone.Contains(new Vector2(-10f, -100f))).ZoneName, Is.EqualTo("StarterTownEast"));
        Assert.That(zones.Count(zone => zone.Contains(new Vector2(-550f, -600f))), Is.EqualTo(1));
        Assert.That(zones.Count(zone => zone.Contains(new Vector2(549.999f, 649.999f))), Is.EqualTo(1));
    }

    [Test]
    public void DirectedBoundaryTopology_CoversFiveAdjacentPairsAndDisablesNpcTransferByDesign()
    {
        IReadOnlyList<StarterTownZonePartitionGenerator.BoundaryDefinition> boundaries =
            StarterTownZonePartitionGenerator.CreateBoundaryDefinitions();
        Assert.That(boundaries.Count, Is.EqualTo(10));
        Assert.That(boundaries.Select(boundary => boundary.SourceZoneName + ">" + boundary.TargetZoneName), Is.EquivalentTo(new[]
        {
            "StarterTown>StarterTownWest", "StarterTownWest>StarterTown",
            "StarterTown>StarterTownEast", "StarterTownEast>StarterTown",
            "StarterTown>StarterTownSouth", "StarterTownSouth>StarterTown",
            "StarterTownSouth>StarterTownWest", "StarterTownWest>StarterTownSouth",
            "StarterTownSouth>StarterTownEast", "StarterTownEast>StarterTownSouth",
        }));
        Assert.That(boundaries.All(boundary => boundary.Size.y >= StarterTownZonePartitionGenerator.BoundaryHeightMeters), Is.True);
        Assert.That(boundaries.All(boundary => boundary.Center.y == 100f && boundary.Size.y == 400f), Is.True);
        Assert.That(boundaries.Count(boundary => boundary.SourceZoneName == "StarterTown"), Is.EqualTo(3));
        Assert.That(boundaries.Count(boundary => boundary.SourceZoneName == "StarterTownWest"), Is.EqualTo(2));
        Assert.That(boundaries.Count(boundary => boundary.SourceZoneName == "StarterTownEast"), Is.EqualTo(2));
        Assert.That(boundaries.Count(boundary => boundary.SourceZoneName == "StarterTownSouth"), Is.EqualTo(3));

        // Junction trigger faces may meet, but a source zone must not have two different targets
        // occupying the same positive-area XZ volume.
        foreach (IGrouping<string, StarterTownZonePartitionGenerator.BoundaryDefinition> source in boundaries.GroupBy(boundary => boundary.SourceZoneName))
        {
            StarterTownZonePartitionGenerator.BoundaryDefinition[] values = source.ToArray();
            for (int left = 0; left < values.Length; left++)
            for (int right = left + 1; right < values.Length; right++)
                Assert.That(PositivePlanarOverlap(values[left], values[right]), Is.False,
                    $"{source.Key}: {values[left].TargetZoneName} overlaps {values[right].TargetZoneName}");
        }

        // Sweep a production-size (0.5m radius) capsule center through both three-way junctions.
        // This verifies trigger-volume coverage only; runtime multi-face transfer arbitration is Stage 3.
        AssertJunctionCoverage(boundaries, -255f, "StarterTownWest");
        AssertJunctionCoverage(boundaries, -10f, "StarterTownEast");
    }

    [Test]
    public void ColliderClassification_UsesChildWorldBoundsRatherThanZeroRootPivot()
    {
        GameObject root = Create("pivot-at-origin");
        root.isStatic = true;
        GameObject child = Create("far-east-collider");
        child.transform.SetParent(root.transform, false);
        child.transform.position = new Vector3(300f, 0f, 200f);
        BoxCollider collider = child.AddComponent<BoxCollider>();
        collider.size = new Vector3(10f, 10f, 10f);

        Assert.That(root.transform.position, Is.EqualTo(Vector3.zero));
        Assert.That(StarterTownZonePartitionGenerator.ShouldRetainStaticCollider(collider, Zone("StarterTownEast"), 0f), Is.True);
        Assert.That(StarterTownZonePartitionGenerator.ShouldRetainStaticCollider(collider, Zone("StarterTown"), 0f), Is.False);
    }

    [Test]
    public void ColliderClassification_UsesExplicitThirtyMeterHaloAndNeverStripsTerrainCollider()
    {
        GameObject nearRoot = Create("near-halo");
        nearRoot.isStatic = true;
        nearRoot.transform.position = new Vector3(-286f, 0f, 0f); // 31 m west of StarterTown's -255 seam; bounds reaches halo.
        BoxCollider near = nearRoot.AddComponent<BoxCollider>();
        near.size = new Vector3(2f, 2f, 2f);
        Assert.That(StarterTownZonePartitionGenerator.ShouldRetainStaticCollider(near, Zone("StarterTown")), Is.True);
        Assert.That(StarterTownZonePartitionGenerator.ShouldRetainStaticCollider(near, Zone("StarterTown"), 29f), Is.False);

        GameObject terrainObject = Create("terrain-collider");
        TerrainCollider terrain = terrainObject.AddComponent<TerrainCollider>();
        Assert.That(StarterTownZonePartitionGenerator.ShouldRetainStaticCollider(terrain, Zone("StarterTownWest"), 0f), Is.True);
    }

    private StarterTownZonePartitionGenerator.ZoneDefinition Zone(string name) =>
        StarterTownZonePartitionGenerator.Manifest.Single(zone => zone.ZoneName == name);

    private GameObject Create(string name)
    {
        var value = new GameObject(name);
        _created.Add(value);
        return value;
    }

    private static bool PositivePlanarOverlap(
        StarterTownZonePartitionGenerator.BoundaryDefinition left,
        StarterTownZonePartitionGenerator.BoundaryDefinition right)
    {
        Bounds a = new(left.Center, left.Size);
        Bounds b = new(right.Center, right.Size);
        return Mathf.Min(a.max.x, b.max.x) > Mathf.Max(a.min.x, b.min.x) &&
               Mathf.Min(a.max.z, b.max.z) > Mathf.Max(a.min.z, b.min.z);
    }

    private static void AssertJunctionCoverage(
        IReadOnlyList<StarterTownZonePartitionGenerator.BoundaryDefinition> boundaries,
        float seamX,
        string sideZone)
    {
        const float radius = 0.5f;
        float townSide = sideZone == "StarterTownWest" ? 1f : -1f;
        float townX = seamX + townSide * 3f;
        float sideX = seamX - townSide * 3f;
        float middleX = townX;
        // The four 3m sweeps approach the junction from each source-side quadrant. Expanding
        // the trigger by the capsule radius catches the same center path PlayerMovement can enter.
        AssertSweep(boundaries, seamX, "StarterTown", sideZone,
            new Vector2(townX, -99f), new Vector2(sideX, -99f), radius);
        AssertSweep(boundaries, seamX, sideZone, "StarterTown",
            new Vector2(sideX, -99f), new Vector2(townX, -99f), radius);
        AssertSweep(boundaries, seamX, "StarterTownSouth", "StarterTown",
            new Vector2(middleX, -103f), new Vector2(middleX, -97f), radius);
        AssertSweep(boundaries, seamX, "StarterTown", "StarterTownSouth",
            new Vector2(middleX, -97f), new Vector2(middleX, -103f), radius);
        AssertSweep(boundaries, seamX, "StarterTownSouth", sideZone,
            new Vector2(townX, -101f), new Vector2(sideX, -101f), radius);
        AssertSweep(boundaries, seamX, sideZone, "StarterTownSouth",
            new Vector2(sideX, -101f), new Vector2(townX, -101f), radius);
    }

    private static void AssertSweep(
        IReadOnlyList<StarterTownZonePartitionGenerator.BoundaryDefinition> boundaries,
        float seamX,
        string source,
        string target,
        Vector2 start,
        Vector2 end,
        float capsuleRadius)
    {
        StarterTownZonePartitionGenerator.BoundaryDefinition boundary = boundaries.Single(value =>
            value.SourceZoneName == source && value.TargetZoneName == target);
        Bounds bounds = new(boundary.Center, boundary.Size);
        bounds.Expand(new Vector3(capsuleRadius * 2f, 0f, capsuleRadius * 2f));
        Assert.That(SegmentIntersectsPlanarBounds(start, end, bounds), Is.True,
            $"x={seamX}: {source}>{target} has a capsule-sized junction gap.");
    }

    private static bool SegmentIntersectsPlanarBounds(Vector2 start, Vector2 end, Bounds bounds)
    {
        Vector2 delta = end - start;
        float first = 0f;
        float last = 1f;
        return Clip(start.x, delta.x, bounds.min.x, bounds.max.x, ref first, ref last) &&
               Clip(start.y, delta.y, bounds.min.z, bounds.max.z, ref first, ref last);
    }

    private static bool Clip(float start, float delta, float min, float max, ref float first, ref float last)
    {
        if (Mathf.Approximately(delta, 0f))
            return start >= min && start <= max;
        float enter = (min - start) / delta;
        float exit = (max - start) / delta;
        if (enter > exit)
            (enter, exit) = (exit, enter);
        first = Mathf.Max(first, enter);
        last = Mathf.Min(last, exit);
        return first <= last;
    }
}
