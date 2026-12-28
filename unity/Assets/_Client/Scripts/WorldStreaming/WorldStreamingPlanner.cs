using System;
using System.Collections.Generic;

namespace Seamless.WorldStreaming
{
    /// <summary>
    /// 現在位置から、読み込むセルと破棄するセルを決める。Unity API に依存しない。
    /// loadRadius と unloadRadius の間のセルは現状を維持する（ヒステリシス）。
    /// </summary>
    public static class WorldStreamingPlanner
    {
        /// <param name="available">マニフェストに存在するセル。</param>
        /// <param name="current">読み込み済み、読み込み中、破棄中のセル。</param>
        /// <param name="toLoad">loadRadius 以内で未読み込みのセル。近い順（同距離は X、Z の昇順）。</param>
        /// <param name="toUnload">unloadRadius の外にある読み込み済みのセル。遠い順（同距離は X、Z の昇順）。</param>
        public static void Plan(
            double x,
            double z,
            float loadRadius,
            float unloadRadius,
            float cellSize,
            IReadOnlyCollection<WorldCellCoord> available,
            IReadOnlyCollection<WorldCellCoord> current,
            List<WorldCellCoord> toLoad,
            List<WorldCellCoord> toUnload)
        {
            if (available == null) throw new ArgumentNullException(nameof(available));
            if (current == null) throw new ArgumentNullException(nameof(current));
            if (toLoad == null) throw new ArgumentNullException(nameof(toLoad));
            if (toUnload == null) throw new ArgumentNullException(nameof(toUnload));
            if (!(unloadRadius > loadRadius))
                throw new ArgumentException("unloadRadius must be greater than loadRadius.", nameof(unloadRadius));

            toLoad.Clear();
            toUnload.Clear();
            var currentSet = current as ISet<WorldCellCoord> ?? new HashSet<WorldCellCoord>(current);
            var availableSet = available as ISet<WorldCellCoord> ?? new HashSet<WorldCellCoord>(available);

            var near = new List<WorldCellCoord>();
            WorldCellGrid.CollectWithin(x, z, loadRadius, cellSize, near);
            var loadDistance = new Dictionary<WorldCellCoord, double>();
            foreach (WorldCellCoord cell in near)
                if (availableSet.Contains(cell) && !currentSet.Contains(cell))
                {
                    toLoad.Add(cell);
                    loadDistance[cell] = WorldCellGrid.DistanceToCell(cell, x, z, cellSize);
                }
            toLoad.Sort((a, b) => Compare(a, b, loadDistance[a], loadDistance[b], 1));

            var unloadDistance = new Dictionary<WorldCellCoord, double>();
            foreach (WorldCellCoord cell in current)
            {
                double distance = WorldCellGrid.DistanceToCell(cell, x, z, cellSize);
                if (distance > unloadRadius)
                {
                    toUnload.Add(cell);
                    unloadDistance[cell] = distance;
                }
            }
            toUnload.Sort((a, b) => Compare(a, b, unloadDistance[a], unloadDistance[b], -1));
        }

        private static int Compare(WorldCellCoord a, WorldCellCoord b, double distanceA, double distanceB, int distanceSign)
        {
            int byDistance = distanceA.CompareTo(distanceB) * distanceSign;
            if (byDistance != 0) return byDistance;
            int byX = a.X.CompareTo(b.X);
            return byX != 0 ? byX : a.Z.CompareTo(b.Z);
        }
    }
}
