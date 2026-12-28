using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Seamless.Tests.EditMode
{
    /// <summary>
    /// <see cref="SpatiallyDistributedSelector"/> の挙動を、最適化前の実装（<see cref="Reference"/>）と
    /// 突き合わせます。最適化の主眼は「定常状態で読まれない計算を省く」ことなので、
    /// 選ばれる EntityId とその順序が一致し続けることが唯一の受け入れ条件です。
    /// </summary>
    public sealed class SpatiallyDistributedSelectorTests
    {
        private static List<(int EntityId, float SqrDistance, Vector3 Position)> BuildCandidates(
            System.Random random, int count)
        {
            var candidates = new List<(int EntityId, float SqrDistance, Vector3 Position)>(count);
            for (int i = 0; i < count; i++)
            {
                var position = new Vector3(
                    (float)(random.NextDouble() * 200.0 - 100.0),
                    0f,
                    (float)(random.NextDouble() * 200.0 - 100.0));
                candidates.Add((100 + i, position.sqrMagnitude, position));
            }

            return candidates;
        }

        [Test]
        public void Select_KeepsCurrentlyVisibleInAscendingEntityIdOrder()
        {
            var candidates = new List<(int EntityId, float SqrDistance, Vector3 Position)>
            {
                (30, 9f, new Vector3(3, 0, 0)),
                (10, 1f, new Vector3(1, 0, 0)),
                (20, 4f, new Vector3(2, 0, 0)),
            };

            var selected = new SpatiallyDistributedSelector()
                .Select(candidates, count: 3, new HashSet<int> { 10, 20, 30 });

            CollectionAssert.AreEqual(new[] { 10, 20, 30 }, selected);
        }

        [Test]
        public void Select_PicksNearestFirstWhenNothingIsVisibleYet()
        {
            var candidates = new List<(int EntityId, float SqrDistance, Vector3 Position)>
            {
                (10, 100f, new Vector3(10, 0, 0)),
                (20, 4f, new Vector3(2, 0, 0)),
                (30, 25f, new Vector3(5, 0, 0)),
            };

            var selected = new SpatiallyDistributedSelector()
                .Select(candidates, count: 1, new HashSet<int>());

            CollectionAssert.AreEqual(new[] { 20 }, selected);
        }

        [Test]
        public void Select_ReturnsEmptyForNonPositiveCountOrNoCandidates()
        {
            var selector = new SpatiallyDistributedSelector();
            var candidates = BuildCandidates(new System.Random(1), 4);

            Assert.IsEmpty(selector.Select(candidates, count: 0, new HashSet<int>()));
            Assert.IsEmpty(selector.Select(
                new List<(int EntityId, float SqrDistance, Vector3 Position)>(),
                count: 5,
                new HashSet<int>()));
        }

        [Test]
        public void Select_MatchesReferenceImplementationAcrossRandomInputs()
        {
            var random = new System.Random(20260906);
            var selector = new SpatiallyDistributedSelector();

            for (int trial = 0; trial < 400; trial++)
            {
                int candidateCount = random.Next(0, 24);
                var candidates = BuildCandidates(random, candidateCount);

                // 表示継続の集合は 0 件から候補全件まで振る。枠より多い場合が「縮小して選び直す」経路。
                var currentlyVisible = new HashSet<int>();
                foreach (var candidate in candidates)
                {
                    if (random.NextDouble() < 0.5)
                        currentlyVisible.Add(candidate.EntityId);
                }

                int count = random.Next(0, candidateCount + 3);

                CollectionAssert.AreEqual(
                    Reference(candidates, count, currentlyVisible),
                    selector.Select(candidates, count, currentlyVisible),
                    "trial {0}: candidates={1} count={2} visible={3}",
                    trial, candidateCount, count, currentlyVisible.Count);
            }
        }

        /// <summary>
        /// 最適化前の実装をそのまま写したもの。比較対象としてのみ使うので、
        /// 呼び出しごとのアロケーションも当時のまま残しています。
        /// </summary>
        private static List<int> Reference(
            List<(int EntityId, float SqrDistance, Vector3 Position)> candidates,
            int count,
            HashSet<int> currentlyVisible)
        {
            var result = new List<int>(Mathf.Max(0, count));
            if (count <= 0 || candidates.Count == 0)
                return result;

            var selected = new bool[candidates.Count];
            var retainedIndices = new List<int>();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (currentlyVisible.Contains(candidates[i].EntityId))
                    retainedIndices.Add(i);
            }

            if (retainedIndices.Count > count)
            {
                var retainedCandidates =
                    new List<(int EntityId, float SqrDistance, Vector3 Position)>(retainedIndices.Count);
                foreach (int index in retainedIndices)
                    retainedCandidates.Add(candidates[index]);

                return Reference(retainedCandidates, count, new HashSet<int>());
            }

            retainedIndices.Sort((left, right) =>
                candidates[left].EntityId.CompareTo(candidates[right].EntityId));
            foreach (int index in retainedIndices)
            {
                selected[index] = true;
                result.Add(candidates[index].EntityId);
            }

            var minimumSqrDistances = new float[candidates.Count];
            for (int i = 0; i < candidates.Count; i++)
            {
                minimumSqrDistances[i] = float.PositiveInfinity;
                foreach (int retainedIndex in retainedIndices)
                {
                    float sqrDistance =
                        (candidates[i].Position - candidates[retainedIndex].Position).sqrMagnitude;
                    if (sqrDistance < minimumSqrDistances[i])
                        minimumSqrDistances[i] = sqrDistance;
                }
            }

            int selectionCount = Mathf.Min(count, candidates.Count);
            while (result.Count < selectionCount)
            {
                int bestIndex = -1;
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (selected[i])
                        continue;

                    float score = result.Count == 0
                        ? -candidates[i].SqrDistance
                        : minimumSqrDistances[i];
                    float bestScore = bestIndex < 0
                        ? float.NegativeInfinity
                        : result.Count == 0
                            ? -candidates[bestIndex].SqrDistance
                            : minimumSqrDistances[bestIndex];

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

                selected[bestIndex] = true;
                result.Add(candidates[bestIndex].EntityId);
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (selected[i])
                        continue;

                    float sqrDistance =
                        (candidates[i].Position - candidates[bestIndex].Position).sqrMagnitude;
                    if (sqrDistance < minimumSqrDistances[i])
                        minimumSqrDistances[i] = sqrDistance;
                }
            }

            return result;
        }
    }
}
