using System;
using System.Collections.Generic;

namespace Seamless.WorldStreaming
{
    /// <summary>ワールド座標の XZ グリッドセルの座標。</summary>
    public readonly struct WorldCellCoord : IEquatable<WorldCellCoord>
    {
        public WorldCellCoord(int x, int z)
        {
            X = x;
            Z = z;
        }

        public int X { get; }
        public int Z { get; }

        public bool Equals(WorldCellCoord other) => X == other.X && Z == other.Z;
        public override bool Equals(object obj) => obj is WorldCellCoord other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Z);
        public override string ToString() => $"{X}_{Z}";
    }

    /// <summary>セル座標とワールド座標の変換、および円と近いセルの列挙。Unity API に依存しない。</summary>
    public static class WorldCellGrid
    {
        public static WorldCellCoord FromWorld(double x, double z, float cellSize)
        {
            ValidateCellSize(cellSize);
            return new WorldCellCoord((int)Math.Floor(x / cellSize), (int)Math.Floor(z / cellSize));
        }

        /// <summary>点からセルの矩形（閉区間）までの最短距離。点が矩形内なら 0。</summary>
        public static double DistanceToCell(WorldCellCoord cell, double x, double z, float cellSize)
        {
            ValidateCellSize(cellSize);
            double minX = (double)cell.X * cellSize;
            double minZ = (double)cell.Z * cellSize;
            double dx = Math.Max(Math.Max(minX - x, 0d), x - (minX + cellSize));
            double dz = Math.Max(Math.Max(minZ - z, 0d), z - (minZ + cellSize));
            return Math.Sqrt(dx * dx + dz * dz);
        }

        /// <summary>
        /// 矩形までの最短距離が radius 以下のセルをすべて result へ追加する。
        /// 中心ではなく矩形で判定するので、大きなセルでも境界の手前で読み込める。
        /// </summary>
        public static void CollectWithin(double x, double z, float radius, float cellSize, ICollection<WorldCellCoord> result)
        {
            ValidateCellSize(cellSize);
            if (result == null)
                throw new ArgumentNullException(nameof(result));
            if (radius < 0f || double.IsNaN(x) || double.IsNaN(z))
                return;

            // 矩形は閉区間なので、境界ちょうどの点は下側のセルにも触れる。余分な候補は距離判定で落ちる。
            int minX = (int)Math.Ceiling((x - radius) / cellSize) - 1;
            int maxX = (int)Math.Floor((x + radius) / cellSize);
            int minZ = (int)Math.Ceiling((z - radius) / cellSize) - 1;
            int maxZ = (int)Math.Floor((z + radius) / cellSize);
            for (int cx = minX; cx <= maxX; cx++)
            for (int cz = minZ; cz <= maxZ; cz++)
            {
                var cell = new WorldCellCoord(cx, cz);
                if (DistanceToCell(cell, x, z, cellSize) <= radius)
                    result.Add(cell);
            }
        }

        private static void ValidateCellSize(float cellSize)
        {
            if (!(cellSize > 0f) || float.IsInfinity(cellSize))
                throw new ArgumentOutOfRangeException(nameof(cellSize), "cellSize must be a positive finite value.");
        }
    }
}
