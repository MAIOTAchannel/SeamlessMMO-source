#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Seamless.WorldStreaming;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// ワールドシーンを、常駐する Base シーンと、静的な見た目だけのセルシーンへ分割する。
/// 元シーンは書き換えず、コピーしてから加工する。
/// </summary>
public static class WorldCellSplitter
{
    public const string DefaultOutputRoot = "Assets/_Client/Scenes/__Streaming";
    public const float DefaultCellSize = 128f;

    public sealed class Result
    {
        public WorldStreamingManifest Manifest;
        public string ManifestPath;
        /// <summary>セルへ移したサブツリーの総数。</summary>
        public int MovedSubtreeCount;
        /// <summary>Base シーンに残った GameObject の総数。</summary>
        public int BaseObjectCount;
    }

    // 移してよいコンポーネント。MonoBehaviour、Terrain、Light、Camera などは含めない。
    private static readonly Type[] AllowedComponents =
    {
        typeof(Transform), typeof(MeshFilter), typeof(MeshRenderer), typeof(LODGroup),
        typeof(MeshCollider), typeof(BoxCollider), typeof(SphereCollider), typeof(CapsuleCollider),
    };

    [MenuItem("Tools/World Streaming/Split Selected World Scene")]
    private static void SplitSelectedMenu()
    {
        string path = AssetDatabase.GetAssetPath(Selection.activeObject);
        if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
        {
            EditorUtility.DisplayDialog("World Streaming", "Project ウィンドウでワールドシーン（.unity）を選択してください。", "OK");
            return;
        }
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            return;
        Result result = Split(path);
        Debug.Log(Summarize(result));
    }

    [MenuItem("Tools/World Streaming/Split Selected World Scene", true)]
    private static bool SplitSelectedMenuValidate() =>
        AssetDatabase.GetAssetPath(Selection.activeObject).EndsWith(".unity", StringComparison.OrdinalIgnoreCase);

    public static string Summarize(Result result)
    {
        var text = new System.Text.StringBuilder();
        text.Append($"[WorldCellSplitter] {result.Manifest.SourceScenePath}: cells={result.Manifest.Cells.Length}, moved={result.MovedSubtreeCount}, base objects={result.BaseObjectCount}");
        foreach (WorldStreamingManifest.CellEntry cell in result.Manifest.Cells)
            text.Append($"\n  cell {cell.X}_{cell.Z}: {cell.ObjectCount}");
        return text.ToString();
    }

    public static string OutputFolderFor(string outputRoot, string sourceScenePath) =>
        $"{outputRoot}/{Path.GetFileNameWithoutExtension(sourceScenePath)}";

    /// <summary>パスを「/ 区切り、末尾の / なし」にそろえる。「..」や「.」の区間、空のパスは null。</summary>
    public static string NormalizeAssetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        string[] parts = path.Replace('\\', '/').Split('/');
        var kept = new List<string>();
        foreach (string part in parts)
        {
            if (part == "..")
                return null;
            if (part.Length == 0 || part == ".")
                continue;
            kept.Add(part);
        }
        return kept.Count == 0 ? null : string.Join("/", kept);
    }

    /// <summary>
    /// 生成先の検証。outputRoot は既定の生成フォルダ配下に限り、削除される生成先フォルダが元シーンを含む、
    /// または元シーンと重なる場合は、削除の前に拒否する。
    /// </summary>
    public static void ValidateOutput(string sourceScenePath, string outputRoot)
    {
        string source = NormalizeAssetPath(sourceScenePath);
        string root = NormalizeAssetPath(outputRoot);
        if (source == null || root == null)
            throw new ArgumentException("Invalid scene or output path.");
        bool underDefault = root.Equals(DefaultOutputRoot, StringComparison.OrdinalIgnoreCase) ||
                            root.StartsWith(DefaultOutputRoot + "/", StringComparison.OrdinalIgnoreCase);
        if (!underDefault)
            throw new ArgumentException($"Output root must be {DefaultOutputRoot} or a folder inside it: {outputRoot}");
        string folder = OutputFolderFor(root, source);
        if (source.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase) ||
            folder.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Output folder {folder} overlaps the source scene {source}.");
    }

    /// <summary>元シーンを分割し、Base、各セル、マニフェストを outputRoot/&lt;World&gt;/ へ生成する。既存の生成物は作り直す。</summary>
    public static Result Split(string sourceScenePath, string outputRoot = DefaultOutputRoot, float cellSize = DefaultCellSize)
    {
        if (string.IsNullOrEmpty(sourceScenePath) || !sourceScenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(sourceScenePath))
            throw new ArgumentException($"World scene not found: {sourceScenePath}");
        if (!(cellSize > 0f))
            throw new ArgumentOutOfRangeException(nameof(cellSize));
        ValidateOutput(sourceScenePath, outputRoot);
        sourceScenePath = NormalizeAssetPath(sourceScenePath);
        outputRoot = NormalizeAssetPath(outputRoot);

        string world = Path.GetFileNameWithoutExtension(sourceScenePath);
        string folder = OutputFolderFor(outputRoot, sourceScenePath);
        string basePath = $"{folder}/{WorldStreamingManifest.BaseSceneNameFor(world)}.unity";
        string cellFolder = $"{folder}/Cells";
        string manifestFolder = $"{folder}/Resources/{WorldStreamingManifest.ResourceFolder}";
        string manifestPath = $"{manifestFolder}/{world}.asset";
        string sourceHash = WorldStreamingHash.ComputeFile(sourceScenePath);

        if (AssetDatabase.IsValidFolder(folder))
            AssetDatabase.DeleteAsset(folder);
        EnsureFolder(cellFolder);
        EnsureFolder(manifestFolder);
        if (!AssetDatabase.CopyAsset(sourceScenePath, basePath))
            throw new InvalidOperationException($"Base scene copy failed: {sourceScenePath}");

        // 無題の未保存シーンが開いていると、追加シーンを新規作成できない（batchmode の起動直後がこの状態）。
        // その場合は Base を Single で開いて無題シーンを置き換える。対話的な Editor では保存を促して中止する。
        bool hasUntitledScene = Enumerable.Range(0, SceneManager.sceneCount).Any(i => string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path));
        if (hasUntitledScene && !Application.isBatchMode)
            throw new InvalidOperationException("Untitled scene is open. Save or close it before splitting a world scene.");
        Scene baseScene = EditorSceneManager.OpenScene(basePath, hasUntitledScene ? OpenSceneMode.Single : OpenSceneMode.Additive);
        try
        {
            // 移す対象を先に全部決める。移動中にヒエラルキーを走査しない。
            var placements = new List<(GameObject Root, WorldCellCoord Cell, Bounds Bounds)>();
            foreach (GameObject root in baseScene.GetRootGameObjects())
                CollectMovable(root.transform, cellSize, placements);
            DropPlacementsReferencedFromOutside(baseScene, placements);

            var byCell = placements
                .GroupBy(p => p.Cell)
                .OrderBy(g => g.Key.X).ThenBy(g => g.Key.Z)
                .ToList();

            var entries = new List<WorldStreamingManifest.CellEntry>();
            foreach (var group in byCell)
            {
                string cellPath = $"{cellFolder}/{world}_C_{group.Key}.unity";
                Scene cellScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Bounds bounds = default;
                try
                {
                    bool first = true;
                    foreach (var placement in group)
                    {
                        // 世界座標、回転、拡大率は SetParent(null, true) が保つ。Prefab 接続は維持される。
                        placement.Root.transform.SetParent(null, true);
                        SceneManager.MoveGameObjectToScene(placement.Root, cellScene);
                        if (first) { bounds = placement.Bounds; first = false; }
                        else bounds.Encapsulate(placement.Bounds);
                    }
                    if (!EditorSceneManager.SaveScene(cellScene, cellPath))
                        throw new InvalidOperationException($"Cell scene save failed: {cellPath}");
                }
                finally
                {
                    EditorSceneManager.CloseScene(cellScene, true);
                }
                entries.Add(new WorldStreamingManifest.CellEntry
                {
                    X = group.Key.X,
                    Z = group.Key.Z,
                    ScenePath = cellPath,
                    WorldBounds = bounds,
                    ObjectCount = group.Count(),
                });
            }

            if (!EditorSceneManager.SaveScene(baseScene))
                throw new InvalidOperationException($"Base scene save failed: {basePath}");
            int baseObjects = baseScene.GetRootGameObjects().Sum(root => root.GetComponentsInChildren<Transform>(true).Length);

            var manifest = ScriptableObject.CreateInstance<WorldStreamingManifest>();
            manifest.SourceScenePath = sourceScenePath;
            manifest.BaseScenePath = basePath;
            manifest.CellSize = cellSize;
            manifest.LoadRadius = Mathf.Max(cellSize * 2.5f, 1f);
            manifest.UnloadRadius = manifest.LoadRadius + cellSize * 0.625f;
            manifest.MaxConcurrentLoads = 1;
            manifest.Cells = entries.ToArray();
            manifest.SourceHash = sourceHash;
            AssetDatabase.CreateAsset(manifest, manifestPath);
            AssetDatabase.SaveAssets();
            return new Result
            {
                Manifest = manifest,
                ManifestPath = manifestPath,
                MovedSubtreeCount = placements.Count,
                BaseObjectCount = baseObjects,
            };
        }
        finally
        {
            // 最後の1枚は閉じられないので、空の新規シーンへ置き換える。
            if (SceneManager.sceneCount <= 1)
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            else
                EditorSceneManager.CloseScene(baseScene, true);
        }
    }

    /// <summary>ルートから下へ降りながら、丸ごと移せるサブツリーを集める。移せなければ子を個別に調べる。</summary>
    private static void CollectMovable(Transform node, float cellSize, List<(GameObject, WorldCellCoord, Bounds)> placements)
    {
        GameObject go = node.gameObject;
        // Prefab インスタンスの内側は親から切り離せない。最外の Prefab ルートが判断する。
        if (PrefabUtility.IsPartOfPrefabInstance(go) && !PrefabUtility.IsOutermostPrefabInstanceRoot(go))
            return;
        if (TryGetPlacement(go, cellSize, out WorldCellCoord cell, out Bounds bounds))
        {
            placements.Add((go, cell, bounds));
            return;
        }
        // スクリプトや Light などを持つ親の子は、親の Transform に依存する可能性があるので個別に調べず Base に残す。
        if (!OwnComponentsAllowed(go))
            return;
        for (int index = 0; index < node.childCount; index++)
            CollectMovable(node.GetChild(index), cellSize, placements);
    }

    private static bool OwnComponentsAllowed(GameObject go)
    {
        foreach (Component component in go.GetComponents<Component>())
            if (component == null || !IsAllowed(component))
                return false;
        return true;
    }

    /// <summary>サブツリーを丸ごとセルへ移してよいか。移せるならセルと世界空間の境界を返す。</summary>
    public static bool TryGetPlacement(GameObject go, float cellSize, out WorldCellCoord cell, out Bounds bounds)
    {
        cell = default;
        bounds = default;
        if (!AreAncestorScalesUniform(go.transform))
            return false;

        bool hasMesh = false;
        foreach (Component component in go.GetComponentsInChildren<Component>(true))
        {
            if (component == null || !IsAllowed(component))
                return false;
            if (component is Renderer renderer && IsLightmapped(renderer))
                return false; // ライトマップはシーン単位のデータなので、別シーンへ移さない。
            if (HasReferenceOutside(component, go.transform))
                return false;
            if (component is MeshFilter filter && filter.sharedMesh != null)
            {
                Bounds meshBounds = WorldBoundsOf(filter);
                if (!hasMesh) { bounds = meshBounds; hasMesh = true; }
                else bounds.Encapsulate(meshBounds);
            }
        }
        if (!hasMesh || bounds.size.x > cellSize || bounds.size.z > cellSize)
            return false;
        cell = WorldCellGrid.FromWorld(bounds.center.x, bounds.center.z, cellSize);
        return true;
    }

    /// <summary>ベイク済み、またはリアルタイム GI のライトマップを使っているレンダラー。</summary>
    public static bool IsLightmapped(Renderer renderer) =>
        (renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 65534) ||
        (renderer.realtimeLightmapIndex >= 0 && renderer.realtimeLightmapIndex < 65534);

    // Prefab の管理用フィールドと、Transform の親子の相互参照は判定から除く。
    private static readonly HashSet<string> IgnoredReferenceProperties = new()
    {
        "m_Father", "m_Children", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
    };

    /// <summary>コンポーネントが参照している、永続アセットではないオブジェクト（シーン上のオブジェクト）。</summary>
    private static IEnumerable<Transform> SceneReferencesOf(Component component)
    {
        var result = new List<Transform>();
        using var serialized = new SerializedObject(component);
        SerializedProperty property = serialized.GetIterator();
        bool enter = true;
        while (property.Next(enter))
        {
            enter = true;
            // 配列の要素の名前は "data" なので、配列ごと読み飛ばす。
            if (IgnoredReferenceProperties.Contains(property.name))
            {
                enter = false;
                continue;
            }
            if (property.propertyType != SerializedPropertyType.ObjectReference)
                continue;
            UnityEngine.Object target = property.objectReferenceValue;
            if (target == null || EditorUtility.IsPersistent(target))
                continue;
            // Component と GameObject 以外の非永続オブジェクトは、位置を特定できないので外部扱いにする。
            result.Add(target is Component c ? c.transform : target is GameObject g ? g.transform : null);
        }
        return result;
    }

    /// <summary>
    /// コンポーネントが、サブツリーの外にあるシーンオブジェクトを参照しているか。
    /// null、永続アセット、サブツリー内のオブジェクトへの参照だけが許される。
    /// </summary>
    public static bool HasReferenceOutside(Component component, Transform subtreeRoot)
    {
        foreach (Transform target in SceneReferencesOf(component))
            if (target == null || !target.IsChildOf(subtreeRoot))
                return true;
        return false;
    }

    /// <summary>Base に残るコンポーネントから参照されているサブツリーは、参照が切れるので移さない。</summary>
    private static void DropPlacementsReferencedFromOutside(Scene scene, List<(GameObject Root, WorldCellCoord Cell, Bounds Bounds)> placements)
    {
        var roots = new HashSet<Transform>(placements.Select(p => p.Root.transform));
        var referenced = new HashSet<Transform>();
        foreach (GameObject sceneRoot in scene.GetRootGameObjects())
            foreach (Transform transform in sceneRoot.GetComponentsInChildren<Transform>(true))
            {
                if (IsUnderAny(transform, roots))
                    continue;
                foreach (Component component in transform.GetComponents<Component>())
                {
                    if (component == null)
                        continue;
                    foreach (Transform target in SceneReferencesOf(component))
                        for (Transform walk = target; walk != null; walk = walk.parent)
                            if (roots.Contains(walk))
                            {
                                referenced.Add(walk);
                                break;
                            }
                }
            }
        placements.RemoveAll(p => referenced.Contains(p.Root.transform));
    }

    private static bool IsUnderAny(Transform transform, HashSet<Transform> roots)
    {
        for (Transform walk = transform; walk != null; walk = walk.parent)
            if (roots.Contains(walk))
                return true;
        return false;
    }

    private static bool IsAllowed(Component component)
    {
        Type type = component.GetType();
        foreach (Type allowed in AllowedComponents)
            if (type == allowed)
                return true;
        return false;
    }

    // 親を外すとき、親側の拡大率が均一でないと形が歪むので、その場合は移さない。
    private static bool AreAncestorScalesUniform(Transform transform)
    {
        for (Transform parent = transform.parent; parent != null; parent = parent.parent)
        {
            Vector3 scale = parent.localScale;
            if (!Mathf.Approximately(scale.x, scale.y) || !Mathf.Approximately(scale.y, scale.z))
                return false;
        }
        return true;
    }

    // Renderer.bounds は非アクティブだと不定なので、メッシュの境界を自前で変換する。
    private static Bounds WorldBoundsOf(MeshFilter filter)
    {
        Bounds local = filter.sharedMesh.bounds;
        Matrix4x4 matrix = filter.transform.localToWorldMatrix;
        Vector3 min = local.min, max = local.max;
        var world = new Bounds(matrix.MultiplyPoint3x4(min), Vector3.zero);
        for (int corner = 1; corner < 8; corner++)
            world.Encapsulate(matrix.MultiplyPoint3x4(new Vector3(
                (corner & 1) == 0 ? min.x : max.x,
                (corner & 2) == 0 ? min.y : max.y,
                (corner & 4) == 0 ? min.z : max.z)));
        return world;
    }

    private static void EnsureFolder(string assetFolder)
    {
        if (AssetDatabase.IsValidFolder(assetFolder))
            return;
        string parent = Path.GetDirectoryName(assetFolder).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(assetFolder));
    }
}
#endif
