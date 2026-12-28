using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 距離つき候補の中から、指定件数を「閲覧者の至近距離に偏らないよう」空間的に散らして選びます。
/// 最寄りを一人確保した後は、選択済みの候補群から最も離れているものを反復して選びます。
/// </summary>
/// <remarks>
/// interest 再計算はフレームごと・ビューワーごとに走るため、作業用の配列とリストは
/// インスタンスで使い回します。したがって 1 インスタンスを複数スレッドから同時に使うことはできません。
/// また <see cref="Select"/> の戻り値も使い回される共有バッファなので、次の呼び出しまでに読み切ってください。
/// </remarks>
public sealed class SpatiallyDistributedSelector
{
    private readonly List<int> _result = new();
    private readonly List<(int EntityId, int Index)> _retained = new();
    private readonly List<(int EntityId, float SqrDistance, Vector3 Position)> _retainedCandidates = new();
    private bool[] _selected = Array.Empty<bool>();
    private float[] _minimumSqrDistances = Array.Empty<float>();

    /// <param name="candidates">選択対象。EntityId は候補内で一意であることを前提とします。</param>
    /// <param name="count">選び出す件数の上限。</param>
    /// <param name="currentlyVisible">いま表示中の EntityId 集合。枠に収まる限り優先して残します。</param>
    /// <returns>選ばれた EntityId。呼び出しごとに使い回される共有バッファです。</returns>
    public List<int> Select(
        List<(int EntityId, float SqrDistance, Vector3 Position)> candidates,
        int count,
        HashSet<int> currentlyVisible)
    {
        _retained.Clear();
        for (int i = 0; i < candidates.Count; i++)
        {
            if (currentlyVisible.Contains(candidates[i].EntityId))
                _retained.Add((candidates[i].EntityId, i));
        }

        // 人数設定が縮小された場合だけ、現在表示中の集合から分散した部分集合を選び直す。
        if (_retained.Count > count)
        {
            _retainedCandidates.Clear();
            for (int i = 0; i < _retained.Count; i++)
                _retainedCandidates.Add(candidates[_retained[i].Index]);

            // 確保済み 0 件で選び直すため、この先 _retained は参照されない。
            return SelectFrom(_retainedCandidates, count, 0);
        }

        // EntityId 昇順。ValueTuple の既定比較子を使い、比較デリゲートの確保を避ける。
        _retained.Sort();
        return SelectFrom(candidates, count, _retained.Count);
    }

    /// <summary>
    /// 本体。確保済みの候補は <see cref="_retained"/> の先頭 <paramref name="retainedCount"/> 件が指します。
    /// </summary>
    private List<int> SelectFrom(
        List<(int EntityId, float SqrDistance, Vector3 Position)> candidates,
        int count,
        int retainedCount)
    {
        _result.Clear();
        int candidateCount = candidates.Count;
        if (count <= 0 || candidateCount == 0)
            return _result;

        if (_selected.Length < candidateCount)
            _selected = new bool[Mathf.NextPowerOfTwo(candidateCount)];
        else
            Array.Clear(_selected, 0, candidateCount);

        for (int i = 0; i < retainedCount; i++)
        {
            int index = _retained[i].Index;
            _selected[index] = true;
            _result.Add(candidates[index].EntityId);
        }

        int selectionCount = Mathf.Min(count, candidateCount);

        // 定常状態では表示継続だけで枠が埋まる。そのとき以下の最近傍距離は一度も読まれないので、
        // ここで打ち切って「候補数 × 確保数」の距離計算（密集時に 1 ビューワー数千回）を丸ごと省く。
        if (_result.Count >= selectionCount)
            return _result;

        if (_minimumSqrDistances.Length < candidateCount)
            _minimumSqrDistances = new float[Mathf.NextPowerOfTwo(candidateCount)];

        for (int i = 0; i < candidateCount; i++)
        {
            float minimum = float.PositiveInfinity;
            Vector3 position = candidates[i].Position;
            for (int r = 0; r < retainedCount; r++)
            {
                float sqrDistance = (position - candidates[_retained[r].Index].Position).sqrMagnitude;
                if (sqrDistance < minimum)
                    minimum = sqrDistance;
            }

            _minimumSqrDistances[i] = minimum;
        }

        while (_result.Count < selectionCount)
        {
            int bestIndex = -1;
            for (int i = 0; i < candidateCount; i++)
            {
                if (_selected[i])
                    continue;

                float score = _result.Count == 0
                    ? -candidates[i].SqrDistance
                    : _minimumSqrDistances[i];
                float bestScore = bestIndex < 0
                    ? float.NegativeInfinity
                    : _result.Count == 0
                        ? -candidates[bestIndex].SqrDistance
                        : _minimumSqrDistances[bestIndex];

                if (bestIndex < 0 ||
                    score > bestScore ||
                    (Mathf.Approximately(score, bestScore) &&
                     candidates[i].EntityId < candidates[bestIndex].EntityId))
                {
                    bestIndex = i;
                }
            }

            if (bestIndex < 0)
                break;

            _selected[bestIndex] = true;
            _result.Add(candidates[bestIndex].EntityId);
            for (int i = 0; i < candidateCount; i++)
            {
                if (_selected[i])
                    continue;

                float sqrDistance = (candidates[i].Position - candidates[bestIndex].Position).sqrMagnitude;
                if (sqrDistance < _minimumSqrDistances[i])
                    _minimumSqrDistances[i] = sqrDistance;
            }
        }

        return _result;
    }
}
