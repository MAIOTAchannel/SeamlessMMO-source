using System;
using System.Collections.Generic;

namespace Seamless.WorldStreaming
{
    /// <summary>セルシーンの読み込みや破棄の1回分の操作。</summary>
    public interface IWorldCellOperation
    {
        bool IsDone { get; }
        /// <summary>完了後、読み込みならシーンが読み込まれていること。破棄なら常に true。</summary>
        bool Succeeded { get; }
        /// <summary>完了時に呼ぶ。すでに完了していれば即座に呼ぶ。</summary>
        void OnDone(Action callback);
    }

    /// <summary>セルシーンの読み込みと破棄。Unity 実装と、テスト用の偽実装を差し替えられる。</summary>
    public interface IWorldCellSceneOps
    {
        /// <summary>読み込みを始める。始められないときは null。</summary>
        IWorldCellOperation BeginLoad(string scenePath);
        /// <summary>破棄を始める。すでに読み込まれていなければ完了済みの操作を返す。</summary>
        IWorldCellOperation BeginUnload(string scenePath);
        void UnloadUnusedAssets();
    }

    /// <summary>
    /// セルの読み込み、破棄、失敗時の再試行の状態遷移。Unity API に依存しない。
    /// 終了要求後は新しい読み込みをせず、読み込み中のセルも完了したら必ず破棄する（孤立させない）。
    /// </summary>
    public sealed class WorldCellStreamingController
    {
        public const int UnloadedSceneSweepThreshold = 8;
        public const double MaxRetryDelaySeconds = 30d;

        private enum CellState { None, Loading, Loaded, Unloading }

        private sealed class Cell
        {
            public WorldCellCoord Coord;
            public string Path;
            public CellState State;
            public IWorldCellOperation Operation;
            public bool UnloadWhenLoaded;
            public int Failures;
            public double RetryAt;
        }

        private readonly float _cellSize;
        private readonly float _loadRadius;
        private readonly float _unloadRadius;
        private readonly int _maxConcurrentLoads;
        private readonly IWorldCellSceneOps _ops;
        private readonly Dictionary<WorldCellCoord, Cell> _cells = new();
        private readonly HashSet<WorldCellCoord> _available = new();
        private readonly HashSet<WorldCellCoord> _current = new();
        private readonly List<WorldCellCoord> _toLoad = new();
        private readonly List<WorldCellCoord> _toUnload = new();
        private readonly List<WorldCellCoord> _needed = new();
        private double _lastNow;
        private int _unloadedSinceSweep;

        public WorldCellStreamingController(float cellSize, float loadRadius, float unloadRadius, int maxConcurrentLoads,
            IEnumerable<KeyValuePair<WorldCellCoord, string>> cells, IWorldCellSceneOps ops)
        {
            _cellSize = cellSize;
            _loadRadius = loadRadius;
            _unloadRadius = unloadRadius > loadRadius ? unloadRadius : loadRadius + cellSize;
            _maxConcurrentLoads = Math.Max(1, maxConcurrentLoads);
            _ops = ops ?? throw new ArgumentNullException(nameof(ops));
            foreach (KeyValuePair<WorldCellCoord, string> pair in cells)
            {
                _cells[pair.Key] = new Cell { Coord = pair.Key, Path = pair.Value };
                _available.Add(pair.Key);
            }
        }

        public bool IsInitialSetReady { get; private set; }
        public event Action InitialSetReady;
        public bool IsShuttingDown { get; private set; }
        public int LoadedCount => Count(CellState.Loaded);
        public int LoadingCount => Count(CellState.Loading);
        public int UnloadingCount => Count(CellState.Unloading);
        /// <summary>終了要求済みで、読み込み済み・読み込み中・破棄中のセルがすべて片付いた。</summary>
        public bool IsIdle => IsShuttingDown && LoadedCount == 0 && LoadingCount == 0 && UnloadingCount == 0;

        public bool IsLoaded(WorldCellCoord coord) => _cells.TryGetValue(coord, out Cell cell) && cell.State == CellState.Loaded;

        public void Tick(double x, double z, bool positionValid, double now)
        {
            _lastNow = now;
            Poll();
            if (!IsShuttingDown && positionValid)
                Plan(x, z, now);
            EvaluateSweep();
        }

        // 破棄が済んだ直後（完了通知を含む）に評価する。終了中は閾値に関係なく、片付け終えたら1回呼ぶ。
        private void EvaluateSweep()
        {
            if (LoadingCount != 0 || UnloadingCount != 0 || _unloadedSinceSweep == 0)
                return;
            if (IsShuttingDown ? LoadedCount != 0 : _unloadedSinceSweep < UnloadedSceneSweepThreshold)
                return;
            _unloadedSinceSweep = 0;
            _ops.UnloadUnusedAssets();
        }

        /// <summary>以後の新規読み込みを止め、すべてのセルを破棄する。完了は操作の完了通知で自動的に進む。</summary>
        public void RequestShutdown()
        {
            if (IsShuttingDown)
                return;
            IsShuttingDown = true;
            foreach (Cell cell in Snapshot())
            {
                if (cell.State == CellState.Loaded)
                    BeginUnload(cell);
                else if (cell.State == CellState.Loading)
                {
                    cell.UnloadWhenLoaded = true;
                    Watch(cell);
                }
                else if (cell.State == CellState.Unloading)
                    Watch(cell);
            }
            EvaluateSweep();
        }

        private int Count(CellState state)
        {
            int count = 0;
            foreach (Cell cell in _cells.Values)
                if (cell.State == state)
                    count++;
            return count;
        }

        private List<Cell> Snapshot() => new(_cells.Values);

        // 終了中は Update に頼らず、操作の完了通知で状態を進める。
        private void Watch(Cell cell) => cell.Operation?.OnDone(Poll);

        private void Poll()
        {
            foreach (Cell cell in Snapshot())
            {
                if (cell.Operation == null || !cell.Operation.IsDone)
                    continue;
                IWorldCellOperation operation = cell.Operation;
                cell.Operation = null;
                if (cell.State == CellState.Loading)
                    OnLoadDone(cell, operation.Succeeded);
                else if (cell.State == CellState.Unloading)
                {
                    cell.State = CellState.None;
                    _unloadedSinceSweep++;
                }
            }
            EvaluateSweep();
        }

        private void OnLoadDone(Cell cell, bool succeeded)
        {
            if (!succeeded)
            {
                RegisterFailure(cell);
                return;
            }
            cell.Failures = 0;
            cell.State = CellState.Loaded;
            // 終了要求や世代交代の後に完了した読み込みは、必ず破棄する。
            if (IsShuttingDown || cell.UnloadWhenLoaded)
            {
                cell.UnloadWhenLoaded = false;
                BeginUnload(cell);
            }
        }

        private void RegisterFailure(Cell cell)
        {
            cell.State = CellState.None;
            cell.UnloadWhenLoaded = false;
            cell.Failures++;
            double delay = Math.Min(MaxRetryDelaySeconds, Math.Pow(2d, cell.Failures - 1));
            cell.RetryAt = _lastNow + delay;
        }

        private void BeginUnload(Cell cell)
        {
            IWorldCellOperation operation = _ops.BeginUnload(cell.Path);
            if (operation == null)
            {
                cell.State = CellState.None;
                _unloadedSinceSweep++;
                return;
            }
            cell.State = CellState.Unloading;
            cell.Operation = operation;
            if (IsShuttingDown)
                Watch(cell);
            if (operation.IsDone)
                Poll();
        }

        private void BeginLoad(Cell cell, double now)
        {
            IWorldCellOperation operation = _ops.BeginLoad(cell.Path);
            if (operation == null)
            {
                RegisterFailure(cell);
                cell.RetryAt = now + Math.Min(MaxRetryDelaySeconds, Math.Pow(2d, cell.Failures - 1));
                return;
            }
            cell.State = CellState.Loading;
            cell.Operation = operation;
        }

        private void Plan(double x, double z, double now)
        {
            _current.Clear();
            foreach (Cell cell in _cells.Values)
                if (cell.State != CellState.None)
                    _current.Add(cell.Coord);

            WorldStreamingPlanner.Plan(x, z, _loadRadius, _unloadRadius, _cellSize, _available, _current, _toLoad, _toUnload);

            // 破棄を先に始め、その後で読み込む。破棄中のセルは再読み込みしない（Planner が現在集合として除外する）。
            foreach (WorldCellCoord coord in _toUnload)
            {
                Cell cell = _cells[coord];
                if (cell.State == CellState.Loaded)
                    BeginUnload(cell);
            }
            foreach (WorldCellCoord coord in _toLoad)
            {
                if (LoadingCount >= _maxConcurrentLoads)
                    break;
                Cell cell = _cells[coord];
                if (cell.State == CellState.None && now >= cell.RetryAt)
                    BeginLoad(cell, now);
            }

            if (!IsInitialSetReady)
                CheckInitialSet(x, z);
        }

        // 必要なセルが1つでも未読み込み（失敗して再試行待ちを含む）の間は ready にしない。
        private void CheckInitialSet(double x, double z)
        {
            _needed.Clear();
            WorldCellGrid.CollectWithin(x, z, _loadRadius, _cellSize, _needed);
            foreach (WorldCellCoord coord in _needed)
                if (_cells.TryGetValue(coord, out Cell cell) && cell.State != CellState.Loaded)
                    return;
            IsInitialSetReady = true;
            InitialSetReady?.Invoke();
        }
    }
}
