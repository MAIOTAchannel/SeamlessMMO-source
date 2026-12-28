using System.Collections.Generic;
using NUnit.Framework;
using Seamless.WorldStreaming;

public sealed class WorldStreamingPlannerTests
{
    private const float CellSize = 100f;

    private static HashSet<WorldCellCoord> Cells(params (int X, int Z)[] cells)
    {
        var set = new HashSet<WorldCellCoord>();
        foreach ((int x, int z) in cells)
            set.Add(new WorldCellCoord(x, z));
        return set;
    }

    private static void Plan(double x, double z, HashSet<WorldCellCoord> available, HashSet<WorldCellCoord> current,
        out List<WorldCellCoord> toLoad, out List<WorldCellCoord> toUnload, float load = 150f, float unload = 250f)
    {
        toLoad = new List<WorldCellCoord>();
        toUnload = new List<WorldCellCoord>();
        WorldStreamingPlanner.Plan(x, z, load, unload, CellSize, available, current, toLoad, toUnload);
    }

    [Test]
    public void ToLoad_IsOrderedNearestFirst()
    {
        var available = Cells((0, 0), (1, 0), (2, 0), (-1, 0));

        Plan(90, 50, available, Cells(), out var toLoad, out _);

        // (0,0) は距離 0、(1,0) は 10、(-1,0) は 90、(2,0) は 110。
        Assert.That(toLoad, Is.EqualTo(new[]
        {
            new WorldCellCoord(0, 0), new WorldCellCoord(1, 0), new WorldCellCoord(-1, 0), new WorldCellCoord(2, 0),
        }));
    }

    [Test]
    public void ToLoad_ExcludesCellsMissingFromTheManifest()
    {
        var available = Cells((0, 0));

        Plan(50, 50, available, Cells(), out var toLoad, out _);

        Assert.That(toLoad, Is.EqualTo(new[] { new WorldCellCoord(0, 0) }));
    }

    [Test]
    public void ToLoad_DoesNotRequestCellsAlreadyLoadedOrLoading()
    {
        var available = Cells((0, 0), (1, 0), (2, 0));
        var current = Cells((0, 0), (1, 0));

        Plan(50, 50, available, current, out var toLoad, out _);

        Assert.That(toLoad, Is.EqualTo(new[] { new WorldCellCoord(2, 0) }));
    }

    [Test]
    public void Hysteresis_CellsBetweenLoadAndUnloadRadiusAreKept()
    {
        var available = Cells((0, 0), (3, 0));
        // (3,0) は x=300..400。点 x=50 からの距離は 250。loadRadius(150) の外、unloadRadius(250) ちょうど。
        var current = Cells((0, 0), (3, 0));

        Plan(50, 50, available, current, out var toLoad, out var toUnload);

        Assert.That(toLoad, Is.Empty);
        Assert.That(toUnload, Is.Empty);
    }

    [Test]
    public void ToUnload_ContainsLoadedCellsBeyondUnloadRadiusFarthestFirst()
    {
        var available = Cells((0, 0), (4, 0), (6, 0));
        var current = Cells((0, 0), (4, 0), (6, 0));

        Plan(50, 50, available, current, out _, out var toUnload);

        Assert.That(toUnload, Is.EqualTo(new[] { new WorldCellCoord(6, 0), new WorldCellCoord(4, 0) }));
    }

    [Test]
    public void MovingBackAndForthBetweenRadii_DoesNotThrashLoads()
    {
        var available = Cells((0, 0), (2, 0));
        var current = Cells((0, 0));

        // (2,0) は x=200..300。x=45 から 155 で loadRadius(150) の外側なので読み込まない。
        Plan(45, 50, available, current, out var farLoad, out _);
        // x=55 では距離 145 で読み込み対象。
        Plan(55, 50, available, current, out var nearLoad, out _);

        Assert.That(farLoad, Is.Empty);
        Assert.That(nearLoad, Is.EqualTo(new[] { new WorldCellCoord(2, 0) }));

        // 読み込み後に少し戻っても破棄しない。
        current.Add(new WorldCellCoord(2, 0));
        Plan(45, 50, available, current, out var backLoad, out var backUnload);
        Assert.That(backLoad, Is.Empty);
        Assert.That(backUnload, Is.Empty);
    }

    [Test]
    public void UnloadRadiusNotGreaterThanLoadRadius_Throws()
    {
        Assert.Throws<System.ArgumentException>(() =>
            WorldStreamingPlanner.Plan(0, 0, 100f, 100f, CellSize, Cells(), Cells(), new List<WorldCellCoord>(), new List<WorldCellCoord>()));
    }
}
