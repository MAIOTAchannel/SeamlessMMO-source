using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Seamless.Tests.EditMode
{
    public sealed class SpatialGridTests
    {
        [Test]
        public void SpatialGrid_QueryRadius_FindsEntitiesWithinRadius()
        {
            var grid = new SpatialGrid(cellSize: 50f);
            grid.Insert(1, new Vector3(0, 0, 0));
            grid.Insert(2, new Vector3(30, 0, 0));
            grid.Insert(3, new Vector3(150, 0, 0)); // 範囲外

            var results = new List<int>();
            grid.QueryRadius(new Vector3(0, 0, 0), radius: 50f, results);

            Assert.IsTrue(results.Contains(1));
            Assert.IsTrue(results.Contains(2));
            Assert.IsFalse(results.Contains(3));
        }

        [Test]
        public void SpatialGrid_QueryRadius_SpansMultipleAdjacentCells()
        {
            var grid = new SpatialGrid(cellSize: 50f);
            // セル境界 (50, 50) を跨ぐ配置
            grid.Insert(1, new Vector3(45, 0, 45));
            grid.Insert(2, new Vector3(55, 0, 55));
            grid.Insert(3, new Vector3(45, 0, 55));
            grid.Insert(4, new Vector3(55, 0, 45));

            var results = new List<int>();
            grid.QueryRadius(new Vector3(50, 0, 50), radius: 20f, results);

            Assert.AreEqual(4, results.Count);
            Assert.IsTrue(results.Contains(1));
            Assert.IsTrue(results.Contains(2));
            Assert.IsTrue(results.Contains(3));
            Assert.IsTrue(results.Contains(4));
        }

        [Test]
        public void SpatialGrid_Clear_EmptiesGrid_AndReusesBuffers()
        {
            var grid = new SpatialGrid(cellSize: 50f);
            grid.Insert(1, new Vector3(10, 0, 10));
            grid.Clear();

            var results = new List<int>();
            grid.QueryRadius(new Vector3(10, 0, 10), radius: 50f, results);
            Assert.AreEqual(0, results.Count);

            // 再利用して追加
            grid.Insert(2, new Vector3(20, 0, 20));
            grid.QueryRadius(new Vector3(20, 0, 20), radius: 50f, results);
            Assert.AreEqual(1, results.Count);
            Assert.AreEqual(2, results[0]);
        }
    }
}
