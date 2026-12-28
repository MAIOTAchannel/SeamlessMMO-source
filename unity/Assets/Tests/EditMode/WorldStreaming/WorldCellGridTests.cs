using System.Collections.Generic;
using NUnit.Framework;
using Seamless.WorldStreaming;

public sealed class WorldCellGridTests
{
    [TestCase(0.0, 0.0, 0, 0)]
    [TestCase(127.999, 127.999, 0, 0)]
    [TestCase(128.0, 128.0, 1, 1)]
    [TestCase(-0.001, -0.001, -1, -1)]
    [TestCase(-128.0, -128.0, -1, -1)]
    [TestCase(-128.001, 256.0, -2, 2)]
    public void FromWorld_UsesFloorIncludingNegativeAndBoundaryCoordinates(double x, double z, int expectedX, int expectedZ)
    {
        WorldCellCoord cell = WorldCellGrid.FromWorld(x, z, 128f);

        Assert.That(cell, Is.EqualTo(new WorldCellCoord(expectedX, expectedZ)));
    }

    [Test]
    public void ToString_UsesUnderscoreSeparatedCoordinates()
    {
        Assert.That(new WorldCellCoord(-1, 2).ToString(), Is.EqualTo("-1_2"));
    }

    [Test]
    public void DistanceToCell_IsZeroInsideAndMeasuresNearestEdgeOutside()
    {
        var cell = new WorldCellCoord(0, 0);

        Assert.That(WorldCellGrid.DistanceToCell(cell, 64, 64, 128f), Is.EqualTo(0d));
        Assert.That(WorldCellGrid.DistanceToCell(cell, 128, 64, 128f), Is.EqualTo(0d));
        Assert.That(WorldCellGrid.DistanceToCell(cell, 138, 64, 128f), Is.EqualTo(10d).Within(1e-9));
        // 角からの距離は斜めの最短距離。
        Assert.That(WorldCellGrid.DistanceToCell(cell, 131, 132, 128f), Is.EqualTo(5d).Within(1e-9));
        Assert.That(WorldCellGrid.DistanceToCell(cell, -3, 64, 128f), Is.EqualTo(3d).Within(1e-9));
    }

    [Test]
    public void CollectWithin_ZeroRadiusReturnsOnlyTheContainingCell()
    {
        var result = new List<WorldCellCoord>();

        WorldCellGrid.CollectWithin(10, 10, 0f, 128f, result);

        Assert.That(result, Is.EquivalentTo(new[] { new WorldCellCoord(0, 0) }));
    }

    [Test]
    public void CollectWithin_ZeroRadiusOnBoundaryReturnsEveryTouchingCell()
    {
        var result = new List<WorldCellCoord>();

        WorldCellGrid.CollectWithin(128, 128, 0f, 128f, result);

        Assert.That(result, Is.EquivalentTo(new[]
        {
            new WorldCellCoord(0, 0), new WorldCellCoord(1, 0), new WorldCellCoord(0, 1), new WorldCellCoord(1, 1),
        }));
    }

    [Test]
    public void CollectWithin_UsesRectangleDistanceNotCellCenter()
    {
        var result = new List<WorldCellCoord>();

        // 点 (120, 64) から右隣のセル (1,0) の矩形までは 8。中心までは 72 なので、中心判定なら落ちる。
        WorldCellGrid.CollectWithin(120, 64, 10f, 128f, result);

        Assert.That(result.Contains(new WorldCellCoord(1, 0)), Is.True);
        Assert.That(result.Contains(new WorldCellCoord(2, 0)), Is.False);
    }

    [Test]
    public void CollectWithin_ExcludesCornerCellsOutsideTheCircle()
    {
        var result = new List<WorldCellCoord>();

        // 点 (120, 120)、半径 10：角の (1,1) までの距離は 8*sqrt(2)=11.3 > 10 なので含まない。
        WorldCellGrid.CollectWithin(120, 120, 10f, 128f, result);

        Assert.That(result, Is.EquivalentTo(new[]
        {
            new WorldCellCoord(0, 0), new WorldCellCoord(1, 0), new WorldCellCoord(0, 1),
        }));
    }

    [Test]
    public void CollectWithin_HandlesNegativeCoordinates()
    {
        var result = new List<WorldCellCoord>();

        WorldCellGrid.CollectWithin(-5, -5, 10f, 128f, result);

        Assert.That(result, Is.EquivalentTo(new[]
        {
            new WorldCellCoord(-1, -1), new WorldCellCoord(0, -1), new WorldCellCoord(-1, 0), new WorldCellCoord(0, 0),
        }));
    }

    [TestCase(0f)]
    [TestCase(-1f)]
    public void InvalidCellSize_Throws(float cellSize)
    {
        Assert.Throws<System.ArgumentOutOfRangeException>(() => WorldCellGrid.FromWorld(0, 0, cellSize));
    }
}
