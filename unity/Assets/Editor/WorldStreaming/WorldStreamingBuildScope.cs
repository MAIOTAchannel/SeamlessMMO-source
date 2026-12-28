#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;

/// <summary>
/// クライアントのビルドの直前に、指定ワールドをセル分割し、ビルド対象のシーン一覧の元シーンを
/// 「Base + 全セル」に置き換える。元シーンと設定ファイルのシーン一覧は書き換えない。
/// 生成物は gitignore の対象で、Dispose では消さない（Editor の Play でも使えるようにするため）。
/// </summary>
public sealed class WorldStreamingBuildScope : IDisposable
{
    /// <summary>分割結果のうち、ビルド一覧の置き換えに使う部分。</summary>
    public readonly struct SplitScenes
    {
        public SplitScenes(string baseScenePath, IReadOnlyList<string> cellScenePaths)
        {
            BaseScenePath = baseScenePath;
            CellScenePaths = cellScenePaths;
        }

        public string BaseScenePath { get; }
        public IReadOnlyList<string> CellScenePaths { get; }
    }

    private WorldStreamingBuildScope(string[] buildScenes, IReadOnlyList<WorldCellSplitter.Result> results)
    {
        BuildScenes = buildScenes;
        Results = results;
    }

    /// <summary>BuildPlayer に渡すシーン一覧。分割しなかった場合は渡した一覧と同じ。</summary>
    public string[] BuildScenes { get; }

    public IReadOnlyList<WorldCellSplitter.Result> Results { get; }

    /// <param name="scenes">ビルドに含める（有効な）シーン。</param>
    /// <param name="streamedScenes">分割を指定されたシーン。<paramref name="scenes"/> にないものは無視する。</param>
    /// <param name="enabled">false なら分割せず、前回までの生成物もビルドへ混ざらないよう削除する。</param>
    public static WorldStreamingBuildScope Create(IEnumerable<string> scenes, IEnumerable<string> streamedScenes, bool enabled,
        string outputRoot = WorldCellSplitter.DefaultOutputRoot)
    {
        string[] original = (scenes ?? Enumerable.Empty<string>()).ToArray();
        string[] targets = enabled ? SelectTargets(original, streamedScenes) : Array.Empty<string>();

        // 生成先はファイル名で決まる。削除を始める前に、別フォルダの同名シーンが衝突しないことを確かめる。
        ValidateUniqueWorldNames(targets);

        // 古いマニフェストが Resources に入ってプレイヤーへ同梱されないよう、今回分割しないワールドの生成物を消す。
        DeleteGeneratedWorldsExcept(targets.Select(WorldNameOf), outputRoot);

        var results = new List<WorldCellSplitter.Result>();
        var splits = new Dictionary<string, SplitScenes>(StringComparer.Ordinal);
        foreach (string target in targets)
        {
            // 失敗は例外のまま投げる。シーン全体の読み込みへ黙って戻して、ビルドを成功扱いにしない。
            WorldCellSplitter.Result result = WorldCellSplitter.Split(target, outputRoot);
            results.Add(result);
            splits[target] = new SplitScenes(
                result.Manifest.BaseScenePath,
                result.Manifest.Cells.Select(cell => cell.ScenePath).ToArray());
        }
        return new WorldStreamingBuildScope(ComposeBuildScenes(original, splits), results);
    }

    /// <summary>分割対象のワールド名（ファイル名、大文字小文字を無視）が一意でなければ、例外で中止する。</summary>
    public static void ValidateUniqueWorldNames(IEnumerable<string> targets)
    {
        var collisions = targets
            .GroupBy(WorldNameOf, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .ToArray();
        if (collisions.Length == 0)
            return;
        string detail = string.Join("; ", collisions.Select(group => $"{group.Key}: {string.Join(", ", group)}"));
        throw new InvalidOperationException($"World scene names must be unique when splitting (generated folders are keyed by file name): {detail}");
    }

    /// <summary>分割対象。ビルド一覧にあるものだけを、一覧の順序で重複なく返す。</summary>
    public static string[] SelectTargets(IEnumerable<string> scenes, IEnumerable<string> streamedScenes)
    {
        var streamed = new HashSet<string>(
            (streamedScenes ?? Enumerable.Empty<string>()).Where(path => !string.IsNullOrWhiteSpace(path)), StringComparer.Ordinal);
        return (scenes ?? Enumerable.Empty<string>()).Where(streamed.Contains).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 元シーンを Base + セルへ置き換えた一覧を返す。Base は元シーンの位置に置き、直後にセルを並べる。
    /// <paramref name="splits"/> にないシーンは、そのまま残す。
    /// </summary>
    public static string[] ComposeBuildScenes(IReadOnlyList<string> scenes, IReadOnlyDictionary<string, SplitScenes> splits)
    {
        var composed = new List<string>();
        foreach (string scene in scenes)
        {
            if (splits != null && splits.TryGetValue(scene, out SplitScenes split))
            {
                composed.Add(split.BaseScenePath);
                composed.AddRange(split.CellScenePaths);
            }
            else
            {
                composed.Add(scene);
            }
        }
        return composed.ToArray();
    }

    /// <summary>outputRoot 直下のワールドフォルダのうち、keepWorlds に含まれないものを削除する。</summary>
    public static void DeleteGeneratedWorldsExcept(IEnumerable<string> keepWorlds, string outputRoot = WorldCellSplitter.DefaultOutputRoot)
    {
        string root = WorldCellSplitter.NormalizeAssetPath(outputRoot);
        // 既定の生成フォルダの外は消さない。
        if (root == null || !(root.Equals(WorldCellSplitter.DefaultOutputRoot, StringComparison.OrdinalIgnoreCase) ||
                              root.StartsWith(WorldCellSplitter.DefaultOutputRoot + "/", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Output root must be {WorldCellSplitter.DefaultOutputRoot} or a folder inside it: {outputRoot}");
        if (!AssetDatabase.IsValidFolder(root))
            return;
        var keep = new HashSet<string>(keepWorlds, StringComparer.OrdinalIgnoreCase);
        foreach (string folder in AssetDatabase.GetSubFolders(root))
        {
            if (keep.Contains(Path.GetFileName(folder)))
                continue;
            if (!AssetDatabase.DeleteAsset(folder))
                throw new InvalidOperationException($"Failed to delete stale generated folder: {folder}");
        }
    }

    private static string WorldNameOf(string scenePath) => Path.GetFileNameWithoutExtension(scenePath);

    public void Dispose()
    {
        // 生成物は残す。元シーンが更新されれば、実行時の古さ判定でシーン全体の読み込みへ戻る。
    }
}
#endif
