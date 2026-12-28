using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Seamless.WorldStreaming;

public sealed class WorldCellStreamingControllerTests
{
    private const float CellSize = 100f;

    internal sealed class FakeOperation : IWorldCellOperation
    {
        private readonly List<Action> _callbacks = new();
        public bool IsDone { get; private set; }
        public bool Succeeded { get; private set; }
        public Action<bool> Completed;

        public void OnDone(Action callback)
        {
            if (IsDone) callback();
            else _callbacks.Add(callback);
        }

        public void Complete(bool succeeded)
        {
            if (IsDone) return;
            Succeeded = succeeded;
            IsDone = true;
            Completed?.Invoke(succeeded);
            foreach (Action callback in _callbacks.ToList()) callback();
            _callbacks.Clear();
        }
    }

    /// <summary>読み込み・破棄の要求と、実際に存在するシーンを記録する偽実装。</summary>
    internal sealed class FakeOps : IWorldCellSceneOps
    {
        public readonly List<string> Log = new();
        public readonly HashSet<string> Live = new();
        public readonly Dictionary<string, FakeOperation> PendingLoads = new();
        public readonly Dictionary<string, FakeOperation> PendingUnloads = new();
        public bool AutoComplete;
        public bool ReturnNullOnLoad;
        public int FailNextLoads;
        public int UnloadUnusedCalls;

        public IWorldCellOperation BeginLoad(string path)
        {
            Log.Add("load " + path);
            if (ReturnNullOnLoad) return null;
            var operation = new FakeOperation();
            operation.Completed = ok => { if (ok) Live.Add(path); PendingLoads.Remove(path); };
            PendingLoads[path] = operation;
            if (AutoComplete)
            {
                bool fail = FailNextLoads > 0;
                if (fail) FailNextLoads--;
                operation.Complete(!fail);
            }
            return operation;
        }

        public IWorldCellOperation BeginUnload(string path)
        {
            Log.Add("unload " + path);
            if (!Live.Contains(path)) return null;
            var operation = new FakeOperation();
            operation.Completed = _ => { Live.Remove(path); PendingUnloads.Remove(path); };
            PendingUnloads[path] = operation;
            if (AutoComplete) operation.Complete(true);
            return operation;
        }

        public void UnloadUnusedAssets() => UnloadUnusedCalls++;
    }

    private static string PathOf(int x, int z = 0) => $"cell_{x}_{z}";

    private static WorldCellStreamingController Create(FakeOps ops, int maxLoads, float load, float unload, params int[] xs) =>
        new(CellSize, load, unload, maxLoads, xs.Select(x => new KeyValuePair<WorldCellCoord, string>(new WorldCellCoord(x, 0), PathOf(x))), ops);

    [Test]
    public void Tick_LoadsNearestCellsWithinTheConcurrencyLimit()
    {
        var ops = new FakeOps();
        var controller = Create(ops, 1, 150f, 250f, 0, 1, 2);

        controller.Tick(50, 50, true, 0);
        Assert.That(ops.Log, Is.EqualTo(new[] { "load cell_0_0" }));

        ops.PendingLoads[PathOf(0)].Complete(true);
        controller.Tick(50, 50, true, 0.25);
        Assert.That(ops.Log, Is.EqualTo(new[] { "load cell_0_0", "load cell_1_0" }));
        Assert.That(controller.LoadedCount, Is.EqualTo(1));
    }

    [Test]
    public void Shutdown_WhileLoading_UnloadsTheCellAfterItCompletesAndLeavesNothingBehind()
    {
        var ops = new FakeOps();
        var controller = Create(ops, 1, 150f, 250f, 0, 1);
        controller.Tick(50, 50, true, 0);

        controller.RequestShutdown(); // SetManifest や OnDestroy と同じ経路
        Assert.That(controller.IsIdle, Is.False);

        // 完了通知だけで進む。Tick は呼ばない。
        ops.PendingLoads[PathOf(0)].Complete(true);
        Assert.That(ops.Live, Does.Contain(PathOf(0)));
        Assert.That(ops.PendingUnloads.ContainsKey(PathOf(0)), Is.True, "the completed load must be unloaded");
        Assert.That(controller.IsIdle, Is.False);

        ops.PendingUnloads[PathOf(0)].Complete(true);
        Assert.That(ops.Live, Is.Empty);
        Assert.That(controller.IsIdle, Is.True);
    }

    [Test]
    public void Shutdown_WhileLoadFails_ReachesIdleWithoutRetry()
    {
        var ops = new FakeOps();
        var controller = Create(ops, 1, 150f, 250f, 0);
        controller.Tick(50, 50, true, 0);
        controller.RequestShutdown();

        ops.PendingLoads[PathOf(0)].Complete(false);
        controller.Tick(50, 50, true, 100);

        Assert.That(controller.IsIdle, Is.True);
        Assert.That(ops.Log.Count(l => l.StartsWith("load")), Is.EqualTo(1));
    }

    [Test]
    public void Shutdown_UnloadsLoadedCellsAndNeverStartsNewLoads()
    {
        var ops = new FakeOps { AutoComplete = true };
        var controller = Create(ops, 2, 150f, 250f, 0, 1, 5);
        controller.Tick(50, 50, true, 0);
        Assert.That(ops.Live, Is.EquivalentTo(new[] { PathOf(0), PathOf(1) }));

        ops.AutoComplete = false;
        controller.RequestShutdown();
        controller.Tick(550, 50, true, 1); // 新しい位置に必要なセルがあっても読み込まない
        Assert.That(ops.Log.Count(l => l == "load cell_5_0"), Is.EqualTo(0));
        Assert.That(controller.IsIdle, Is.False);

        foreach (FakeOperation operation in ops.PendingUnloads.Values.ToList())
            operation.Complete(true);
        Assert.That(controller.IsIdle, Is.True);
        Assert.That(ops.Live, Is.Empty);
    }

    [Test]
    public void FailedLoad_IsRetriedWithExponentialBackoffCappedAtThirtySeconds()
    {
        var ops = new FakeOps();
        var controller = Create(ops, 1, 150f, 250f, 0);
        double now = 0;
        var delays = new List<double>();
        controller.Tick(50, 50, true, now);
        for (int attempt = 1; attempt <= 7; attempt++)
        {
            double failedAt = now;
            ops.PendingLoads[PathOf(0)].Complete(false);
            // 失敗を検知させ、待ち時間の間は再試行しないことを確認する。
            controller.Tick(50, 50, true, now);
            int loadsBefore = ops.Log.Count;
            double step = 0.25;
            while (ops.Log.Count == loadsBefore)
            {
                now += step;
                controller.Tick(50, 50, true, now);
                Assert.That(now - failedAt, Is.LessThan(40d));
            }
            delays.Add(Math.Round(now - failedAt, 2));
        }

        Assert.That(delays, Is.EqualTo(new[] { 1d, 2d, 4d, 8d, 16d, 30d, 30d }));
    }

    [Test]
    public void BeginLoadReturningNull_CountsAsAFailureAndIsRetriedLater()
    {
        var ops = new FakeOps { ReturnNullOnLoad = true };
        var controller = Create(ops, 1, 150f, 250f, 0);

        controller.Tick(50, 50, true, 0);
        controller.Tick(50, 50, true, 0.5);
        Assert.That(ops.Log.Count, Is.EqualTo(1));

        ops.ReturnNullOnLoad = false;
        controller.Tick(50, 50, true, 1.0);
        Assert.That(ops.Log.Count, Is.EqualTo(2));
    }

    [Test]
    public void InitialSetIsNotReadyWhileANeededCellFailedAndBecomesReadyOnceAfterTheRetrySucceeds()
    {
        var ops = new FakeOps { AutoComplete = true, FailNextLoads = 1 };
        var controller = Create(ops, 1, 150f, 250f, 0);
        int readyEvents = 0;
        controller.InitialSetReady += () => readyEvents++;

        controller.Tick(50, 50, true, 0);
        controller.Tick(50, 50, true, 0.5);
        Assert.That(controller.IsInitialSetReady, Is.False, "the needed cell has not loaded");
        Assert.That(readyEvents, Is.EqualTo(0));

        controller.Tick(50, 50, true, 1.0);
        Assert.That(controller.IsInitialSetReady, Is.False, "still waiting for the retry delay");
        controller.Tick(50, 50, true, 1.5);
        controller.Tick(50, 50, true, 1.75);
        Assert.That(controller.IsInitialSetReady, Is.True);
        Assert.That(readyEvents, Is.EqualTo(1));
        controller.Tick(50, 50, true, 2.0);
        Assert.That(readyEvents, Is.EqualTo(1));
    }

    [Test]
    public void InitialSetIsNotReadyUntilThePositionIsKnownAndIsReadyWhenNoCellIsNeeded()
    {
        var ops = new FakeOps { AutoComplete = true };
        var controller = Create(ops, 1, 150f, 250f, 10);

        controller.Tick(0, 0, false, 0);
        Assert.That(controller.IsInitialSetReady, Is.False);

        controller.Tick(50, 50, true, 0.25); // 半径内にセルなし
        Assert.That(controller.IsInitialSetReady, Is.True);
    }

    [Test]
    public void UnloadIsStartedBeforeLoad_AndACellBeingUnloadedIsNotReloadedUntilItFinishes()
    {
        var ops = new FakeOps { AutoComplete = true };
        var controller = Create(ops, 1, 150f, 250f, 0, 4);
        controller.Tick(50, 50, true, 0);
        Assert.That(ops.Live, Is.EquivalentTo(new[] { PathOf(0) }));

        ops.AutoComplete = false;
        ops.Log.Clear();
        controller.Tick(450, 50, true, 1);
        Assert.That(ops.Log, Is.EqualTo(new[] { "unload cell_0_0", "load cell_4_0" }));

        // 破棄が終わる前に戻っても、cell_0_0 は読み込まない。
        ops.PendingLoads[PathOf(4)].Complete(true);
        ops.Log.Clear();
        controller.Tick(50, 50, true, 2);
        Assert.That(ops.Log.Contains("load cell_0_0"), Is.False);

        ops.PendingUnloads[PathOf(0)].Complete(true);
        controller.Tick(50, 50, true, 3);
        Assert.That(ops.Log.Contains("load cell_0_0"), Is.True);
    }

    [Test]
    public void UnloadUnusedAssets_RunsOnceAfterEnoughCellsWereUnloadedAndNothingIsPending()
    {
        var ops = new FakeOps { AutoComplete = true };
        var controller = Create(ops, 8, 1000f, 1200f, 0, 1, 2, 3, 4, 5, 6, 7);
        controller.Tick(350, 50, true, 0);
        controller.Tick(350, 50, true, 0.25);
        Assert.That(controller.LoadedCount, Is.EqualTo(8));

        controller.Tick(100000, 50, true, 1);
        controller.Tick(100000, 50, true, 2);

        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(1));
        controller.Tick(100000, 50, true, 3);
        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(1));
    }

    [Test]
    public void Shutdown_CallsUnloadUnusedAssetsOnceAfterTheLastCellIsGone_EvenBelowTheThreshold()
    {
        var ops = new FakeOps { AutoComplete = true };
        var controller = Create(ops, 2, 150f, 250f, 0, 1);
        controller.Tick(50, 50, true, 0);
        controller.Tick(50, 50, true, 0.25);
        Assert.That(controller.LoadedCount, Is.EqualTo(2));

        ops.AutoComplete = false;
        controller.RequestShutdown();
        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(0), "cells are still being unloaded");
        var pending = ops.PendingUnloads.Values.ToList();
        pending[0].Complete(true);
        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(0), "one cell is still being unloaded");
        pending[1].Complete(true);

        // Tick を呼ばなくても、完了通知だけで1回呼ばれる。
        Assert.That(controller.IsIdle, Is.True);
        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(1));
    }

    [Test]
    public void Shutdown_WhileLoading_AlsoReleasesAfterTheOrphanedLoadIsUnloaded()
    {
        var ops = new FakeOps();
        var controller = Create(ops, 1, 150f, 250f, 0);
        controller.Tick(50, 50, true, 0);
        controller.RequestShutdown();

        ops.PendingLoads[PathOf(0)].Complete(true);
        ops.PendingUnloads[PathOf(0)].Complete(true);

        Assert.That(ops.UnloadUnusedCalls, Is.EqualTo(1));
    }

    [Test]
    public void FailedCellInBackoff_IsNotRetriedAfterLeavingTheLoadRange()
    {
        var ops = new FakeOps();
        var controller = Create(ops, 1, 150f, 250f, 0);
        controller.Tick(50, 50, true, 0);
        ops.PendingLoads[PathOf(0)].Complete(false);
        controller.Tick(50, 50, true, 0.1); // 失敗を検知。再試行は 1 秒後
        Assert.That(ops.Log.Count, Is.EqualTo(1));

        controller.Tick(1000, 50, true, 0.5); // 範囲外へ出る
        controller.Tick(1000, 50, true, 5);   // 待ち時間を過ぎても読み込まない
        controller.Tick(1000, 50, true, 50);
        Assert.That(ops.Log.Count, Is.EqualTo(1));

        controller.Tick(50, 50, true, 51); // 戻れば読み込む
        Assert.That(ops.Log.Count, Is.EqualTo(2));
    }
}
