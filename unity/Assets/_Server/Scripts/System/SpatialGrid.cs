using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 2D 空間グリッド（XZ平面）。
/// Interest Refresh での全ペア総当たり（O(N^2)）を局所セル検索（O(N)）へ抑え、
/// コレクションの再利用によって GC アロケーションを最小化します（#26 対応）。
/// </summary>
public sealed class SpatialGrid
{
    private readonly float _cellSize;
    private readonly float _invCellSize;
    private readonly Dictionary<long, List<int>> _cells = new();
    private readonly List<List<int>> _freePool = new();

    public SpatialGrid(float cellSize = 50f)
    {
        _cellSize = Mathf.Max(10f, cellSize);
        _invCellSize = 1f / _cellSize;
    }

    public void Clear()
    {
        foreach (var list in _cells.Values)
        {
            list.Clear();
            _freePool.Add(list);
        }
        _cells.Clear();
    }

    private static long CellKey(int cx, int cz) => ((long)cx << 32) | (uint)cz;

    public void Insert(int entityId, Vector3 position)
    {
        int cx = Mathf.FloorToInt(position.x * _invCellSize);
        int cz = Mathf.FloorToInt(position.z * _invCellSize);
        long key = CellKey(cx, cz);

        if (!_cells.TryGetValue(key, out List<int> list))
        {
            int poolCount = _freePool.Count;
            if (poolCount > 0)
            {
                list = _freePool[poolCount - 1];
                _freePool.RemoveAt(poolCount - 1);
            }
            else
            {
                list = new List<int>(8);
            }
            _cells[key] = list;
        }

        list.Add(entityId);
    }

    /// <summary>
    /// 指定した球（XZ 平面の円）に重なるセル内の全エンティティ ID を results に収集します。
    /// </summary>
    public void QueryRadius(Vector3 center, float radius, List<int> results)
    {
        int minCx = Mathf.FloorToInt((center.x - radius) * _invCellSize);
        int maxCx = Mathf.FloorToInt((center.x + radius) * _invCellSize);
        int minCz = Mathf.FloorToInt((center.z - radius) * _invCellSize);
        int maxCz = Mathf.FloorToInt((center.z + radius) * _invCellSize);

        for (int cx = minCx; cx <= maxCx; cx++)
        {
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                if (_cells.TryGetValue(CellKey(cx, cz), out List<int> list))
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        results.Add(list[i]);
                    }
                }
            }
        }
    }
}
