using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Extracts real authored trigger geometry without loading server behaviours into the client.</summary>
public sealed class ClientDebugBoundaryCatalogBuilder : IPreprocessBuildWithReport, IProcessSceneWithReport
{
    private const string Output = ClientDebugBoundaryCatalog.AssetPath;
    public int callbackOrder => -100;

    public void OnPreprocessBuild(BuildReport report)
    {
        if (IsDevelopmentClient(report)) Rebuild();
    }

    public void OnProcessScene(Scene scene, BuildReport report)
    {
        if (!IsDevelopmentClient(report)) return;
        var host = new GameObject("ClientDebugBoundaryCatalog");
        SceneManager.MoveGameObjectToScene(host, scene);
        host.AddComponent<ClientDebugBoundaryCatalogLink>().Catalog = AssetDatabase.LoadAssetAtPath<ClientDebugBoundaryCatalog>(Output);
    }

    private static bool IsDevelopmentClient(BuildReport report) => report != null &&
        (report.summary.options & BuildOptions.Development) != 0 &&
        (report.summary.platformGroup != BuildTargetGroup.Standalone ||
         report.summary.GetSubtarget<StandaloneBuildSubtarget>() != StandaloneBuildSubtarget.Server);

    [MenuItem("Tools/Seamless MMO/Debug/Rebuild Boundary Catalog")]
    public static void Rebuild()
    {
        var mapping = Resources.Load<AdminWorldSceneCatalog>(AdminWorldSceneCatalog.ResourcePath);
        if (mapping == null) throw new BuildFailedException("Debug boundary client/server scene mapping is missing.");
        var entries = new List<ClientDebugBoundaryCatalog.Boundary>();
        foreach (string guid in AssetDatabase.FindAssets("t:Scene", new[] { "Assets/_Server/Scenes" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!mapping.TryGet(Path.GetFileNameWithoutExtension(path), string.Empty, out var spec)) continue;
            var scene = EditorSceneManager.OpenPreviewScene(path);
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                foreach (var trigger in root.GetComponentsInChildren<ZoneBoundaryTrigger>(true))
                {
                    var box = trigger.GetComponent<BoxCollider>();
                    if (!trigger.enabled || !trigger.gameObject.activeInHierarchy || box == null || !box.enabled) continue;
                    var serialized = new SerializedObject(trigger);
                    var corners = new Vector3[8];
                    for (int i = 0; i < 8; i++)
                    {
                        var sign = new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1);
                        corners[i] = box.transform.TransformPoint(box.center + Vector3.Scale(box.size * 0.5f, sign));
                    }
                    entries.Add(new ClientDebugBoundaryCatalog.Boundary
                    {
                        ClientScene = spec.ClientScene, ServerScene = path,
                        TargetZone = serialized.FindProperty("targetZoneName").stringValue,
                        Center = box.transform.TransformPoint(box.center), Corners = corners,
                        // Server's directional exit test uses this vector in world axes.
                        ExitDirection = serialized.FindProperty("transferExitDirection").vector3Value
                    });
                }
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }
        AddStarterTownTopology(entries, mapping);
        if (!AssetDatabase.IsValidFolder("Assets/_Client/DebugData")) AssetDatabase.CreateFolder("Assets/_Client", "DebugData");
        var catalog = AssetDatabase.LoadAssetAtPath<ClientDebugBoundaryCatalog>(Output);
        if (catalog == null) { catalog = ScriptableObject.CreateInstance<ClientDebugBoundaryCatalog>(); AssetDatabase.CreateAsset(catalog, Output); }
        catalog.Boundaries = entries.ToArray();
        EditorUtility.SetDirty(catalog);
        AssetDatabase.SaveAssetIfDirty(catalog);
        Debug.Log($"[ClientDebug] Baked {entries.Count} authored boundary volumes.");
    }

    private static void AddStarterTownTopology(List<ClientDebugBoundaryCatalog.Boundary> entries, AdminWorldSceneCatalog mapping)
    {
        // Stage 3 uses coordinate ownership, with the former BoxColliders disabled.
        // Derive seams from the same topology as the server router, not obsolete triggers.
        foreach (var from in StarterTownZoneTopology.AllZones)
        foreach (var to in StarterTownZoneTopology.AllZones)
        {
            if (!StarterTownZoneTopology.AreNeighbors(from.Name, to.Name) || !mapping.TryGetByLogicalZone(from.Name, out var spec)) continue;
            float minX, maxX, minZ, maxZ;
            Vector3 direction;
            if (Mathf.Approximately(from.MinX, to.MaxX) || Mathf.Approximately(from.MaxX, to.MinX))
            {
                minX = maxX = Mathf.Approximately(from.MinX, to.MaxX) ? from.MinX : from.MaxX;
                minZ = Mathf.Max(from.MinZ, to.MinZ); maxZ = Mathf.Min(from.MaxZ, to.MaxZ);
                direction = Mathf.Approximately(from.MinX, to.MaxX) ? Vector3.left : Vector3.right;
            }
            else
            {
                minZ = maxZ = Mathf.Approximately(from.MinZ, to.MaxZ) ? from.MinZ : from.MaxZ;
                minX = Mathf.Max(from.MinX, to.MinX); maxX = Mathf.Min(from.MaxX, to.MaxX);
                direction = Mathf.Approximately(from.MinZ, to.MaxZ) ? Vector3.back : Vector3.forward;
            }
            var corners = new Vector3[8];
            for (int i = 0; i < 8; i++) corners[i] = new Vector3((i & 1) == 0 ? minX : maxX, (i & 2) == 0 ? 0 : 1, (i & 4) == 0 ? minZ : maxZ);
            entries.Add(new ClientDebugBoundaryCatalog.Boundary
            {
                ClientScene = spec.ClientScene, ServerScene = spec.ServerScene, TargetZone = to.Name,
                Corners = corners, Center = new Vector3((minX + maxX) * 0.5f, 0, (minZ + maxZ) * 0.5f),
                ExitDirection = direction, InfiniteHeight = true
            });
        }
    }
}
