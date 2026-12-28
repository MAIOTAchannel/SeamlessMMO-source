using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless.WorldStreaming
{
    /// <summary>
    /// 分割済みワールドの解決を1か所に集める。マニフェストがないワールドは元のシーン名をそのまま返し、
    /// 従来どおりシーン全体を読み込む。
    /// </summary>
    public static class WorldStreamingCatalog
    {
#if UNITY_EDITOR
        private static readonly Dictionary<string, (long Ticks, string Hash)> HashCache = new(StringComparer.Ordinal);
        private static readonly HashSet<string> WarnedStale = new(StringComparer.Ordinal);
#endif

        /// <summary>元シーンのファイル名（拡張子なし）から、読み込むべきシーン名を返す。</summary>
        public static string ResolveLoadScene(string sceneName) => ResolveLoadScene(sceneName, LoadManifest);

        /// <param name="canLoadScene">シーン（パス）を読み込めるか。null なら既定：Editor は AssetDatabase で SceneAsset の実在を確認し、プレイヤーは Build Settings を見る。</param>
        public static string ResolveLoadScene(string sceneName, Func<string, WorldStreamingManifest> manifestLoader,
            Func<string, bool> canLoadScene = null)
        {
            if (string.IsNullOrEmpty(sceneName) || manifestLoader == null)
                return sceneName;
            WorldStreamingManifest manifest = manifestLoader(sceneName);
            if (manifest == null || string.IsNullOrEmpty(manifest.BaseScenePath) || !AllScenesLoadable(manifest, canLoadScene ?? DefaultCanLoadScene))
                return sceneName;
            return Path.GetFileNameWithoutExtension(manifest.BaseScenePath);
        }

        /// <summary>
        /// Base シーンとすべてのセルを読み込めるか。生成物が残ったままビルドすると、マニフェストだけが
        /// Resources に入り、シーンは入らない。1つでも読み込めなければ元のシーンへ戻す。
        /// </summary>
        public static bool AllScenesLoadable(WorldStreamingManifest manifest, Func<string, bool> canLoadScene)
        {
            if (!canLoadScene(manifest.BaseScenePath))
                return false;
            if (manifest.Cells != null)
                foreach (WorldStreamingManifest.CellEntry cell in manifest.Cells)
                    if (cell == null || string.IsNullOrEmpty(cell.ScenePath) || !canLoadScene(cell.ScenePath))
                        return false;
            return true;
        }

        private static bool DefaultCanLoadScene(string scenePath)
        {
#if UNITY_EDITOR
            // 生成物は Build Settings に入れず、Editor の Play ではパス指定で読み込む。ファイルの実在だけ確認する。
            return !string.IsNullOrEmpty(scenePath) &&
                   UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEditor.SceneAsset>(scenePath) != null;
#else
            return Application.CanStreamedLevelBeLoaded(scenePath);
#endif
        }

        /// <summary>元シーン名に対応するマニフェスト。なし、または Editor で元シーンより古いときは null。</summary>
        public static WorldStreamingManifest LoadManifest(string sourceSceneName)
        {
            if (string.IsNullOrEmpty(sourceSceneName))
                return null;
            var manifest = Resources.Load<WorldStreamingManifest>($"{WorldStreamingManifest.ResourceFolder}/{sourceSceneName}");
#if UNITY_EDITOR
            if (manifest != null && IsStaleInEditor(manifest))
                return null;
#endif
            if (manifest != null && !AllScenesLoadable(manifest, DefaultCanLoadScene))
                return null;
            return manifest;
        }

        /// <summary>Base シーン名から、対応するマニフェストを引く。</summary>
        public static bool TryGetManifestForBaseScene(string baseSceneName, out WorldStreamingManifest manifest)
        {
            manifest = null;
            const string suffix = WorldStreamingManifest.BaseSceneSuffix;
            if (string.IsNullOrEmpty(baseSceneName) || !baseSceneName.EndsWith(suffix, StringComparison.Ordinal) ||
                baseSceneName.Length == suffix.Length)
                return false;
            WorldStreamingManifest candidate = LoadManifest(baseSceneName.Substring(0, baseSceneName.Length - suffix.Length));
            if (candidate == null ||
                !string.Equals(Path.GetFileNameWithoutExtension(candidate.BaseScenePath), baseSceneName, StringComparison.Ordinal))
                return false;
            manifest = candidate;
            return true;
        }

        /// <summary>ResolveLoadScene が返した名前、またはパスのシーンを同期で読み込む。</summary>
        public static void LoadScene(string sceneNameOrPath, LoadSceneMode mode)
        {
#if UNITY_EDITOR
            if (TryGetEditorOnlyPath(sceneNameOrPath, out string path))
            {
                UnityEditor.SceneManagement.EditorSceneManager.LoadSceneInPlayMode(path, new LoadSceneParameters(mode));
                return;
            }
#endif
            SceneManager.LoadScene(sceneNameOrPath, mode);
        }

        /// <summary>ResolveLoadScene が返した名前、またはパスのシーンを非同期で読み込む。</summary>
        public static AsyncOperation LoadSceneAsync(string sceneNameOrPath, LoadSceneMode mode)
        {
#if UNITY_EDITOR
            if (TryGetEditorOnlyPath(sceneNameOrPath, out string path))
                return UnityEditor.SceneManagement.EditorSceneManager.LoadSceneAsyncInPlayMode(path, new LoadSceneParameters(mode));
#endif
            return SceneManager.LoadSceneAsync(sceneNameOrPath, mode);
        }

#if UNITY_EDITOR
        /// <summary>生成物は Build Settings に入っていないので、Editor の Play ではパスを指定して読み込む。</summary>
        private static bool TryGetEditorOnlyPath(string sceneNameOrPath, out string path)
        {
            path = null;
            if (!Application.isPlaying || string.IsNullOrEmpty(sceneNameOrPath) || Application.CanStreamedLevelBeLoaded(sceneNameOrPath))
                return false;
            if (sceneNameOrPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                path = sceneNameOrPath;
                return true;
            }
            if (TryGetManifestForBaseScene(sceneNameOrPath, out WorldStreamingManifest manifest))
            {
                path = manifest.BaseScenePath;
                return true;
            }
            return false;
        }

        private static bool IsStaleInEditor(WorldStreamingManifest manifest)
        {
            string source = manifest.SourceScenePath;
            string full = string.IsNullOrEmpty(source) ? null : Path.GetFullPath(Path.Combine(Application.dataPath, "..", source));
            string current = null;
            if (full != null && File.Exists(full))
            {
                long ticks = File.GetLastWriteTimeUtc(full).Ticks;
                if (!HashCache.TryGetValue(full, out var cached) || cached.Ticks != ticks)
                {
                    cached = (ticks, WorldStreamingHash.ComputeFile(full));
                    HashCache[full] = cached;
                }
                current = cached.Hash;
            }
            if (string.Equals(current, manifest.SourceHash, StringComparison.Ordinal))
                return false;
            if (WarnedStale.Add(source ?? string.Empty))
                Debug.LogWarning($"[WorldStreaming] 分割済みシーンが元シーンより古いため、シーン全体を読み込みます: {source}。Tools/World Streaming で再生成してください。");
            return true;
        }
#endif
    }
}
