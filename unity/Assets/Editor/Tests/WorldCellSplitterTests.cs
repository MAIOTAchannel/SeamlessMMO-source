using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using Seamless.WorldStreaming;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public sealed class WorldCellSplitterTests
{
    private const string StreamingFolder = WorldCellSplitter.DefaultOutputRoot;
    private const string TestFolder = StreamingFolder + "/__SplitterTest";
    private const string SourceFolder = TestFolder + "/Src";
    private const string SourcePath = SourceFolder + "/TestWorld.unity";
    private const string OutputRoot = TestFolder + "/Out";
    private const string HostPath = TestFolder + "/Host.unity";
    private const string PrefabPath = SourceFolder + "/StaticCube.prefab";
    private const string InnerPrefabPath = SourceFolder + "/NestedInner.prefab";
    private const string OuterPrefabPath = SourceFolder + "/NestedOuter.prefab";
    private const float CellSize = 100f;

    private static readonly Dictionary<string, (Vector3 Position, Quaternion Rotation, Vector3 Scale)> ExpectedWorld = new();
    private bool _createdStreamingFolder;

    [SetUp]
    public void SetUp()
    {
        Cleanup();
        _createdStreamingFolder = !AssetDatabase.IsValidFolder(StreamingFolder);
        EnsureFolder(SourceFolder);
        // 無題の未保存シーンが残っていると追加シーンを作れない。保存済みの空シーンを土台にする。
        Scene host = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        Assert.That(EditorSceneManager.SaveScene(host, HostPath), Is.True);
        BuildSourceScene();
    }

    [TearDown]
    public void TearDown()
    {
        Cleanup();
        if (_createdStreamingFolder && AssetDatabase.IsValidFolder(StreamingFolder) &&
            AssetDatabase.FindAssets(string.Empty, new[] { StreamingFolder }).Length == 0)
            AssetDatabase.DeleteAsset(StreamingFolder);
    }

    private static void Cleanup()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        if (AssetDatabase.IsValidFolder(TestFolder))
            AssetDatabase.DeleteAsset(TestFolder);
        if (Directory.Exists(TestFolder))
            Directory.Delete(TestFolder, true);
        if (File.Exists(TestFolder + ".meta"))
            File.Delete(TestFolder + ".meta");
        AssetDatabase.Refresh();
    }

    private static void EnsureFolder(string folder)
    {
        if (AssetDatabase.IsValidFolder(folder))
            return;
        string parent = Path.GetDirectoryName(folder).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
    }

    private static GameObject Cube(string name, Vector3 position, Vector3? scale = null, Transform parent = null)
    {
        GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        cube.name = name;
        if (parent != null)
            cube.transform.SetParent(parent, false);
        cube.transform.position = position;
        cube.transform.localScale = scale ?? Vector3.one;
        return cube;
    }

    private static void Record(GameObject go) =>
        ExpectedWorld[go.name] = (go.transform.position, go.transform.rotation, go.transform.lossyScale);

    private static void BuildSourceScene()
    {
        ExpectedWorld.Clear();
        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            void Add(GameObject go) => SceneManager.MoveGameObjectToScene(go, scene);

            // 静的な Cube：セル (0,0)、(2,-1)、(-1,0)
            Add(Cube("CubeA", new Vector3(10, 0, 10)));
            Add(Cube("CubeB", new Vector3(250, 0, -30), new Vector3(2, 3, 2)));
            Add(Cube("CubeC", new Vector3(-50, 1, 10)));

            // MonoBehaviour 付きの親と静的な子：どちらも Base に残る。
            var scripted = new GameObject("Scripted");
            scripted.transform.position = new Vector3(30, 0, 30);
            scripted.AddComponent<ClientZoneCoordinateFrame>();
            Cube("ScriptedChild", new Vector3(35, 0, 30), null, scripted.transform);
            Add(scripted);

            var light = new GameObject("Sun");
            light.AddComponent<Light>();
            light.transform.position = new Vector3(20, 10, 20);
            Add(light);

            // CellSize より大きい物体
            Add(Cube("Huge", new Vector3(40, 0, 40), new Vector3(500, 1, 500)));

            // 静的な子を2つのセルにまたぐ、空の親。親は Base に残り、子だけが移る。
            var group = new GameObject("Group");
            group.transform.localScale = Vector3.one * 2f;
            Cube("GroupChildLeft", new Vector3(10, 0, -150), null, group.transform);
            Cube("GroupChildRight", new Vector3(190, 0, -150), null, group.transform);
            Add(group);

            // Prefab インスタンス：接続を保ったままセルへ移る。
            GameObject template = Cube("StaticCube", Vector3.zero);
            PrefabUtility.SaveAsPrefabAsset(template, PrefabPath);
            UnityEngine.Object.DestroyImmediate(template);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            instance.name = "PrefabCube";
            instance.transform.position = new Vector3(60, 0, 60);

            // 非アクティブ
            GameObject inactive = Cube("Inactive", new Vector3(1010, 0, 10));
            inactive.SetActive(false);
            Add(inactive);

            // 外部参照：probeAnchor がサブツリーの外を指すものは Base に残り、自分自身を指すものは移る。
            var anchor = new GameObject("OutsideAnchor");
            anchor.transform.position = new Vector3(1310, 0, 50);
            Add(anchor);
            GameObject probeUser = Cube("ProbeAnchorUser", new Vector3(1310, 0, 10));
            probeUser.GetComponent<MeshRenderer>().probeAnchor = anchor.transform;
            Add(probeUser);
            GameObject probeSelf = Cube("ProbeAnchorSelf", new Vector3(1410, 0, 10));
            probeSelf.GetComponent<MeshRenderer>().probeAnchor = probeSelf.transform;
            Add(probeSelf);

            // LODGroup：他のオブジェクトの Renderer を指すものは Base に残る。
            GameObject lodForeign = Cube("LodForeign", new Vector3(1510, 0, 60));
            Add(lodForeign);
            GameObject lodOwner = Cube("LodOwner", new Vector3(1510, 0, 10));
            lodOwner.AddComponent<LODGroup>().SetLODs(new[] { new LOD(0.5f, new[] { lodForeign.GetComponent<Renderer>() }) });
            Add(lodOwner);
            GameObject lodSelf = Cube("LodSelf", new Vector3(1610, 0, 10));
            lodSelf.AddComponent<LODGroup>().SetLODs(new[] { new LOD(0.5f, new[] { lodSelf.GetComponent<Renderer>() }) });
            Add(lodSelf);

            // 非均一な拡大率の祖先：子は形が歪むので Base に残る。
            var skew = new GameObject("SkewGroup");
            skew.transform.position = new Vector3(1700, 0, 0);
            skew.transform.localScale = new Vector3(1, 2, 1);
            Cube("SkewLeft", new Vector3(1600, 0, 0), null, skew.transform);
            Cube("SkewRight", new Vector3(1800, 0, 0), null, skew.transform);
            Add(skew);

            // 回転した均一拡大の親：子は世界の位置、回転、拡大率（非均一を含む）を保つ。
            var rot = new GameObject("RotGroup");
            rot.transform.position = new Vector3(1900, 0, 300);
            rot.transform.rotation = Quaternion.Euler(0, 90, 0);
            rot.transform.localScale = Vector3.one * 2f;
            foreach ((string name, float x) in new[] { ("RotChildA", -60f), ("RotChildB", 60f) })
            {
                GameObject child = Cube(name, Vector3.zero, null, rot.transform);
                child.transform.localPosition = new Vector3(x, 0, 0);
                child.transform.localRotation = Quaternion.Euler(10, 20, 30);
                child.transform.localScale = new Vector3(1, 2, 3);
                Record(child);
            }
            Add(rot);

            // ネストした Prefab：丸ごと移る。大きいインスタンスは Base に残り、中身だけは移らない。
            GameObject inner = Cube("NestedInner", Vector3.zero);
            PrefabUtility.SaveAsPrefabAsset(inner, InnerPrefabPath);
            UnityEngine.Object.DestroyImmediate(inner);
            var innerAsset = AssetDatabase.LoadAssetAtPath<GameObject>(InnerPrefabPath);
            var outerRoot = new GameObject("NestedOuter");
            var innerInstance = (GameObject)PrefabUtility.InstantiatePrefab(innerAsset);
            innerInstance.name = "NestedInnerChild";
            innerInstance.transform.SetParent(outerRoot.transform, false);
            PrefabUtility.SaveAsPrefabAsset(outerRoot, OuterPrefabPath);
            UnityEngine.Object.DestroyImmediate(outerRoot);
            var outerAsset = AssetDatabase.LoadAssetAtPath<GameObject>(OuterPrefabPath);
            var nested = (GameObject)PrefabUtility.InstantiatePrefab(outerAsset, scene);
            nested.name = "NestedSmall";
            nested.transform.position = new Vector3(2010, 0, 10);
            var nestedBig = (GameObject)PrefabUtility.InstantiatePrefab(outerAsset, scene);
            nestedBig.name = "NestedBig";
            nestedBig.transform.position = new Vector3(2100, 0, 0);
            nestedBig.transform.localScale = new Vector3(500, 1, 500);

            Assert.That(EditorSceneManager.SaveScene(scene, SourcePath), Is.True);
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
        AssetDatabase.Refresh();
    }

    private static GameObject Find(Scene scene, string name) =>
        scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<Transform>(true))
            .Select(t => t.gameObject)
            .FirstOrDefault(go => go.name == name);

    private static string HashFile(string path)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path)));
    }

    private static string Signature(WorldCellSplitter.Result result)
    {
        var text = new System.Text.StringBuilder();
        text.Append(HashFile(result.Manifest.BaseScenePath));
        foreach (WorldStreamingManifest.CellEntry cell in result.Manifest.Cells)
            text.Append($"|{cell.X},{cell.Z},{cell.ScenePath},{cell.ObjectCount},{cell.WorldBounds}:{HashFile(cell.ScenePath)}");
        return text.ToString();
    }

    /// <summary>生成された Base とすべてのセルを開いて名前で探す。</summary>
    private sealed class OpenedWorld : IDisposable
    {
        private readonly List<Scene> _cells = new();
        private readonly Scene _base;

        public OpenedWorld(WorldCellSplitter.Result result)
        {
            _base = EditorSceneManager.OpenScene(result.Manifest.BaseScenePath, OpenSceneMode.Additive);
            foreach (WorldStreamingManifest.CellEntry cell in result.Manifest.Cells)
                _cells.Add(EditorSceneManager.OpenScene(cell.ScenePath, OpenSceneMode.Additive));
        }

        public GameObject InBase(string name) => Find(_base, name);

        public GameObject InCell(string name) => _cells.Select(scene => Find(scene, name)).FirstOrDefault(go => go != null);

        public void Dispose()
        {
            foreach (Scene scene in _cells) EditorSceneManager.CloseScene(scene, true);
            EditorSceneManager.CloseScene(_base, true);
        }
    }

    [Test]
    public void Split_MovesStaticObjectsToTheirCellsKeepingWorldTransform()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        var coords = result.Manifest.Cells.Select(c => (c.X, c.Z)).ToArray();
        Assert.That(coords, Is.SupersetOf(new[] { (-1, 0), (0, -2), (0, 0), (1, -2), (2, -1) }));
        Assert.That(coords, Is.Ordered);
        Assert.That(result.Manifest.Cells.Sum(c => c.ObjectCount), Is.EqualTo(result.MovedSubtreeCount));
        Assert.That(result.Manifest.SourceHash, Is.EqualTo(WorldStreamingHash.ComputeFile(SourcePath)));

        AssertCell(result, 0, 0, ("CubeA", new Vector3(10, 0, 10)), ("PrefabCube", new Vector3(60, 0, 60)));
        AssertCell(result, 2, -1, ("CubeB", new Vector3(250, 0, -30)));
        AssertCell(result, -1, 0, ("CubeC", new Vector3(-50, 1, 10)));
        AssertCell(result, 0, -2, ("GroupChildLeft", new Vector3(10, 0, -150)));
        AssertCell(result, 1, -2, ("GroupChildRight", new Vector3(190, 0, -150)));
    }

    private static void AssertCell(WorldCellSplitter.Result result, int x, int z, params (string Name, Vector3 Position)[] expected)
    {
        WorldStreamingManifest.CellEntry entry = result.Manifest.Cells.Single(c => c.X == x && c.Z == z);
        Assert.That(entry.ObjectCount, Is.EqualTo(expected.Length));
        Scene cell = EditorSceneManager.OpenScene(entry.ScenePath, OpenSceneMode.Additive);
        try
        {
            Assert.That(cell.GetRootGameObjects().Length, Is.EqualTo(expected.Length));
            foreach ((string name, Vector3 position) in expected)
            {
                GameObject go = Find(cell, name);
                Assert.That(go, Is.Not.Null, name);
                Assert.That(go.transform.parent, Is.Null, name);
                Assert.That(Vector3.Distance(go.transform.position, position), Is.LessThan(0.001f), name);
            }
            GameObject prefab = Find(cell, "PrefabCube");
            if (prefab != null)
                Assert.That(PrefabUtility.IsAnyPrefabInstanceRoot(prefab), Is.True, "prefab connection is kept");
            GameObject group = Find(cell, "GroupChildLeft");
            if (group != null)
                Assert.That(group.transform.lossyScale.x, Is.EqualTo(2f).Within(0.001f), "world scale is kept");
        }
        finally { EditorSceneManager.CloseScene(cell, true); }
    }

    [Test]
    public void Split_KeepsScriptedLightAndOversizedObjectsInBase()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        using var world = new OpenedWorld(result);
        foreach (string name in new[] { "Scripted", "ScriptedChild", "Sun", "Huge", "Group" })
            Assert.That(world.InBase(name), Is.Not.Null, name);
        foreach (string name in new[] { "CubeA", "CubeB", "CubeC", "PrefabCube", "GroupChildLeft", "GroupChildRight" })
            Assert.That(world.InBase(name), Is.Null, name);
        Assert.That(world.InBase("Group").transform.childCount, Is.EqualTo(0));
    }

    [Test]
    public void Split_PreservesWorldRotationAndEveryScaleComponent()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        using var world = new OpenedWorld(result);
        foreach (string name in new[] { "RotChildA", "RotChildB" })
        {
            GameObject go = world.InCell(name);
            Assert.That(go, Is.Not.Null, name);
            Assert.That(go.transform.parent, Is.Null, name);
            (Vector3 position, Quaternion rotation, Vector3 scale) = ExpectedWorld[name];
            Assert.That(Vector3.Distance(go.transform.position, position), Is.LessThan(0.001f), name);
            Assert.That(Quaternion.Angle(go.transform.rotation, rotation), Is.LessThan(0.01f), name);
            Assert.That(Vector3.Distance(go.transform.lossyScale, scale), Is.LessThan(0.001f), name);
        }
    }

    [Test]
    public void Split_MovesInactiveObjectsAndKeepsThemInactive()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        using var world = new OpenedWorld(result);
        GameObject go = world.InCell("Inactive");
        Assert.That(go, Is.Not.Null);
        Assert.That(go.activeSelf, Is.False);
        Assert.That(world.InBase("Inactive"), Is.Null);
        Assert.That(result.Manifest.Cells.Any(c => c.X == 10 && c.Z == 0), Is.True);
    }

    [Test]
    public void IsLightmapped_DetectsBakedAndRealtimeLightmaps()
    {
        GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        try
        {
            var renderer = cube.GetComponent<MeshRenderer>();
            Assert.That(WorldCellSplitter.IsLightmapped(renderer), Is.False);
            renderer.lightmapIndex = 0;
            Assert.That(WorldCellSplitter.IsLightmapped(renderer), Is.True);
            renderer.lightmapIndex = -1;
            renderer.realtimeLightmapIndex = 1;
            Assert.That(WorldCellSplitter.IsLightmapped(renderer), Is.True);
        }
        finally { UnityEngine.Object.DestroyImmediate(cube); }
    }

    [Test]
    public void TryGetPlacement_RefusesBakedAndRealtimeLightmappedObjects()
    {
        // ライトマップ番号はライトマップデータがないシーンの保存で消えるので、メモリ上のオブジェクトで判定を確かめる。
        GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        try
        {
            var renderer = cube.GetComponent<MeshRenderer>();
            Assert.That(WorldCellSplitter.TryGetPlacement(cube, CellSize, out _, out _), Is.True);

            renderer.lightmapIndex = 0;
            Assert.That(WorldCellSplitter.TryGetPlacement(cube, CellSize, out _, out _), Is.False, "baked lightmap");

            renderer.lightmapIndex = -1;
            renderer.realtimeLightmapIndex = 0;
            Assert.That(WorldCellSplitter.TryGetPlacement(cube, CellSize, out _, out _), Is.False, "realtime lightmap");

            renderer.realtimeLightmapIndex = -1;
            Assert.That(WorldCellSplitter.TryGetPlacement(cube, CellSize, out _, out _), Is.True);
        }
        finally { UnityEngine.Object.DestroyImmediate(cube); }
    }

    [Test]
    public void Split_KeepsObjectsReferencingOutsideSceneObjectsInBase()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        using var world = new OpenedWorld(result);
        Assert.That(world.InBase("ProbeAnchorUser"), Is.Not.Null, "probeAnchor points outside");
        Assert.That(world.InBase("LodOwner"), Is.Not.Null, "LODGroup points at another object's renderer");
        Assert.That(world.InCell("ProbeAnchorSelf"), Is.Not.Null, "reference inside the subtree is fine");
        Assert.That(world.InCell("LodSelf"), Is.Not.Null, "LODGroup on its own renderer is fine");
        // 移すと Base 側の LODGroup の参照が切れるので、参照される側も Base に残す。
        Assert.That(world.InBase("LodForeign"), Is.Not.Null, "referenced from a Base object");
        Assert.That(world.InCell("LodForeign"), Is.Null);
    }

    [Test]
    public void Split_KeepsChildrenOfNonUniformlyScaledAncestorsInBase()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        using var world = new OpenedWorld(result);
        Assert.That(world.InBase("SkewLeft"), Is.Not.Null);
        Assert.That(world.InBase("SkewRight"), Is.Not.Null);
        Assert.That(world.InCell("SkewLeft"), Is.Null);
    }

    [Test]
    public void Split_MovesNestedPrefabWholeAndKeepsOversizedNestedInstanceInBase()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        using var world = new OpenedWorld(result);
        GameObject small = world.InCell("NestedSmall");
        Assert.That(small, Is.Not.Null);
        Assert.That(PrefabUtility.IsAnyPrefabInstanceRoot(small), Is.True);
        Transform child = small.transform.Find("NestedInnerChild");
        Assert.That(child, Is.Not.Null);
        Assert.That(PrefabUtility.IsAnyPrefabInstanceRoot(child.gameObject), Is.True, "nested prefab connection is kept");
        Assert.That(Vector3.Distance(small.transform.position, new Vector3(2010, 0, 10)), Is.LessThan(0.001f));

        Assert.That(world.InBase("NestedBig"), Is.Not.Null);
        Assert.That(world.InBase("NestedBig").transform.Find("NestedInnerChild"), Is.Not.Null);
        Assert.That(world.InCell("NestedBig"), Is.Null);
    }

    [Test]
    public void Split_DoesNotModifyTheSourceScene()
    {
        string before = HashFile(SourcePath);
        string metaBefore = HashFile(SourcePath + ".meta");

        WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        Assert.That(HashFile(SourcePath), Is.EqualTo(before));
        Assert.That(HashFile(SourcePath + ".meta"), Is.EqualTo(metaBefore));
    }

    [Test]
    public void Split_IsDeterministicAcrossRuns()
    {
        string first = Signature(WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize));
        string second = Signature(WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize));

        Assert.That(second, Is.EqualTo(first));
    }

    [Test]
    public void Split_WritesManifestUnderResourcesWithBaseSceneName()
    {
        WorldCellSplitter.Result result = WorldCellSplitter.Split(SourcePath, OutputRoot, CellSize);

        Assert.That(result.ManifestPath, Is.EqualTo(OutputRoot + "/TestWorld/Resources/WorldStreaming/TestWorld.asset"));
        Assert.That(AssetDatabase.LoadAssetAtPath<WorldStreamingManifest>(result.ManifestPath), Is.Not.Null);
        Assert.That(result.Manifest.BaseScenePath, Is.EqualTo(OutputRoot + "/TestWorld/TestWorld_Base.unity"));
        Assert.That(WorldStreamingCatalog.ResolveLoadScene("TestWorld", _ => result.Manifest, _ => true), Is.EqualTo("TestWorld_Base"));
    }

    [Test]
    public void Split_RejectsOutputThatOverlapsTheSourceBeforeDeletingAnything()
    {
        // 生成先 <root>/TestWorld が、元シーンのあるフォルダそのものになる配置。
        const string overlappingScene = TestFolder + "/TestWorld/TestWorld.unity";
        EnsureFolder(TestFolder + "/TestWorld");
        Assert.That(AssetDatabase.CopyAsset(SourcePath, overlappingScene), Is.True);

        Assert.Throws<ArgumentException>(() => WorldCellSplitter.Split(overlappingScene, TestFolder, CellSize));

        Assert.That(File.Exists(overlappingScene), Is.True, "source scene must survive");
        Assert.That(File.Exists(SourcePath), Is.True);
    }

    [TestCase("Assets")]
    [TestCase("Assets/_Client/Scenes")]
    [TestCase(StreamingFolder + "/../Other")]
    [TestCase(StreamingFolder + "/__SplitterTest/../../Other")]
    [TestCase("")]
    public void Split_RejectsOutputRootsOutsideTheStreamingFolder(string outputRoot)
    {
        Assert.Throws<ArgumentException>(() => WorldCellSplitter.Split(SourcePath, outputRoot, CellSize));

        Assert.That(File.Exists(SourcePath), Is.True);
        Assert.That(AssetDatabase.IsValidFolder(SourceFolder), Is.True);
    }

    [Test]
    public void ValidateOutput_AcceptsFoldersInsideTheStreamingFolder()
    {
        Assert.DoesNotThrow(() => WorldCellSplitter.ValidateOutput(SourcePath, OutputRoot));
        Assert.DoesNotThrow(() => WorldCellSplitter.ValidateOutput("Assets/World/Foo/Foo.unity", StreamingFolder));
        // 大文字小文字違いや区切りの違いを同じパスとして扱う。
        Assert.Throws<ArgumentException>(() => WorldCellSplitter.ValidateOutput(
            (StreamingFolder + "/Foo/Foo.unity").ToUpperInvariant().Replace('/', '\\'), StreamingFolder));
    }
}
