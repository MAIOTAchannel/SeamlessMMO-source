using System;
using System.Collections.Generic;

namespace Seamless.WorldStreaming
{
    /// <summary>1つのワールドのストリーミング設定。マニフェストから作る。</summary>
    public sealed class WorldStreamingWorld
    {
        public object Key;
        public float CellSize;
        public float LoadRadius;
        public float UnloadRadius;
        public int MaxConcurrentLoads = 1;
        public List<KeyValuePair<WorldCellCoord, string>> Cells = new();

        public static WorldStreamingWorld FromManifest(WorldStreamingManifest manifest)
        {
            if (manifest == null)
                return null;
            float loadRadius = manifest.LoadRadius;
            float unloadRadius = manifest.UnloadRadius;
            if (MobilePlatform.IsMobileDevice)
            {
                // スマホでは同時に読み込むセルを減らす（草が数千個ずつ入るセルがあるため）。
                // 読み込み半径は 1.5 セル分まで、破棄半径はヒステリシス幅を保って詰める。
                loadRadius = Math.Min(loadRadius, manifest.CellSize * 1.5f);
                unloadRadius = Math.Min(unloadRadius, loadRadius + manifest.CellSize * 0.625f);
            }

            var world = new WorldStreamingWorld
            {
                Key = manifest,
                CellSize = manifest.CellSize,
                LoadRadius = loadRadius,
                UnloadRadius = unloadRadius,
                MaxConcurrentLoads = manifest.MaxConcurrentLoads,
            };
            foreach (KeyValuePair<WorldCellCoord, WorldStreamingManifest.CellEntry> pair in manifest.BuildCellIndex())
                world.Cells.Add(new KeyValuePair<WorldCellCoord, string>(pair.Key, pair.Value.ScenePath));
            return world;
        }
    }

    /// <summary>
    /// ワールドの切り替えを調停する。切り替え要求は最新の1件だけを保持し、
    /// 現在のワールドのセルがすべて片付いてから次のワールドを開始する（途中の要求は開始しない）。
    /// </summary>
    public sealed class WorldStreamingCoordinator
    {
        private readonly IWorldCellSceneOps _ops;
        private WorldStreamingWorld _pending;
        private bool _hasPending;

        public WorldStreamingCoordinator(IWorldCellSceneOps ops)
        {
            _ops = ops ?? throw new ArgumentNullException(nameof(ops));
        }

        public WorldCellStreamingController Current { get; private set; }
        public object CurrentKey { get; private set; }
        public event Action InitialSetReady;

        public bool IsInitialSetReady => Current != null && !Current.IsShuttingDown && Current.IsInitialSetReady;

        /// <summary>ワールドを切り替える。null なら何も読み込まない状態にする。</summary>
        public void SetWorld(WorldStreamingWorld world)
        {
            _pending = world;
            _hasPending = true;
            Current?.RequestShutdown();
            Update();
        }

        /// <summary>破棄時など、以後のワールドをすべて止める。</summary>
        public void Shutdown() => SetWorld(null);

        /// <summary>旧ワールドが片付いていれば、保留中のワールドを開始する。</summary>
        public void Update()
        {
            if (!_hasPending || (Current != null && !Current.IsIdle))
                return;
            _hasPending = false;
            Current = null;
            CurrentKey = null;
            WorldStreamingWorld world = _pending;
            _pending = null;
            if (world == null)
                return;
            var controller = new WorldCellStreamingController(world.CellSize, world.LoadRadius, world.UnloadRadius,
                world.MaxConcurrentLoads, world.Cells, _ops);
            controller.InitialSetReady += () =>
            {
                if (Current == controller)
                    InitialSetReady?.Invoke();
            };
            Current = controller;
            CurrentKey = world.Key;
        }

        public void Tick(double x, double z, bool positionValid, double now)
        {
            Update();
            if (Current != null && !Current.IsShuttingDown)
                Current.Tick(x, z, positionValid, now);
        }
    }
}
