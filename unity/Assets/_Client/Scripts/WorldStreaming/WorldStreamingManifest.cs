using System;
using System.Collections.Generic;
using UnityEngine;

namespace Seamless.WorldStreaming
{
    /// <summary>分割済みワールドの Base シーンとセルシーンの一覧。WorldCellSplitter が生成する。</summary>
    public sealed class WorldStreamingManifest : ScriptableObject
    {
        public const string ResourceFolder = "WorldStreaming";
        /// <summary>Base シーン名の接尾辞。Base シーン名は「元シーン名 + この値」。</summary>
        public const string BaseSceneSuffix = "_Base";

        [Serializable]
        public sealed class CellEntry
        {
            public int X;
            public int Z;
            public string ScenePath;
            public Bounds WorldBounds;
            public int ObjectCount;
        }

        public string SourceScenePath;
        public string BaseScenePath;
        public float CellSize = 128f;
        public float LoadRadius = 320f;
        public float UnloadRadius = 400f;
        public int MaxConcurrentLoads = 1;
        public CellEntry[] Cells = Array.Empty<CellEntry>();
        /// <summary>元シーンファイルの SHA-256。生成物が古いかどうかの判定に使う。</summary>
        public string SourceHash;

        public static string BaseSceneNameFor(string sourceSceneName) => sourceSceneName + BaseSceneSuffix;

        public Dictionary<WorldCellCoord, CellEntry> BuildCellIndex()
        {
            var index = new Dictionary<WorldCellCoord, CellEntry>();
            if (Cells != null)
                foreach (CellEntry cell in Cells)
                    if (cell != null && !string.IsNullOrEmpty(cell.ScenePath))
                        index[new WorldCellCoord(cell.X, cell.Z)] = cell;
            return index;
        }
    }
}
