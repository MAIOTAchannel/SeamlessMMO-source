using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Seamless.WorldStreaming;

public sealed class WorldStreamingCoordinatorTests
{
    private static WorldStreamingWorld World(string key, params int[] xs) => new()
    {
        Key = key,
        CellSize = 100f,
        LoadRadius = 150f,
        UnloadRadius = 250f,
        MaxConcurrentLoads = 1,
        Cells = xs.Select(x => new KeyValuePair<WorldCellCoord, string>(new WorldCellCoord(x, 0), $"{key}_cell_{x}")).ToList(),
    };

    [Test]
    public void SetWorld_DuringShutdown_StartsOnlyTheLatestWorldAfterTheOldOneIsFullyGone()
    {
        var ops = new WorldCellStreamingControllerTests.FakeOps { AutoComplete = true };
        var coordinator = new WorldStreamingCoordinator(ops);
        coordinator.SetWorld(World("A", 0));
        coordinator.Tick(50, 50, true, 0);
        coordinator.Tick(50, 50, true, 0.25);
        Assert.That(ops.Live, Is.EquivalentTo(new[] { "A_cell_0" }));

        ops.AutoComplete = false;
        ops.Log.Clear();
        coordinator.SetWorld(World("B", 0));
        coordinator.SetWorld(World("C", 0));

        // A の破棄が終わるまで、A のままで B も C も始まらない。
        coordinator.Tick(50, 50, true, 1);
        Assert.That(coordinator.CurrentKey, Is.EqualTo("A"));
        Assert.That(ops.Log, Is.EqualTo(new[] { "unload A_cell_0" }));

        ops.PendingUnloads["A_cell_0"].Complete(true);
        ops.AutoComplete = true;
        coordinator.Tick(50, 50, true, 2);

        Assert.That(coordinator.CurrentKey, Is.EqualTo("C"));
        Assert.That(ops.Log.Any(l => l.Contains("B_cell")), Is.False, "B must never start");
        Assert.That(ops.Log, Does.Contain("load C_cell_0"));
        Assert.That(ops.Live, Is.EquivalentTo(new[] { "C_cell_0" }));
    }

    [Test]
    public void SetWorld_WhileLoading_OrphansNothingAndReleasesAssetsBeforeTheNextWorld()
    {
        var ops = new WorldCellStreamingControllerTests.FakeOps();
        var coordinator = new WorldStreamingCoordinator(ops);
        coordinator.SetWorld(World("A", 0));
        coordinator.Tick(50, 50, true, 0);

        coordinator.SetWorld(World("B", 0));
        ops.PendingLoads["A_cell_0"].Complete(true);
        ops.PendingUnloads["A_cell_0"].Complete(true);
        Assert.That(ops.Live, Is.Empty);
        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(1));

        coordinator.Tick(50, 50, true, 1);
        Assert.That(coordinator.CurrentKey, Is.EqualTo("B"));
    }

    [Test]
    public void Shutdown_DrainsEverythingAndStartsNothing()
    {
        var ops = new WorldCellStreamingControllerTests.FakeOps { AutoComplete = true };
        var coordinator = new WorldStreamingCoordinator(ops);
        coordinator.SetWorld(World("A", 0));
        coordinator.Tick(50, 50, true, 0);
        coordinator.Tick(50, 50, true, 0.25);

        coordinator.Shutdown();
        coordinator.Tick(50, 50, true, 1);

        Assert.That(coordinator.Current, Is.Null);
        Assert.That(ops.Live, Is.Empty);
        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(1));
    }
}
