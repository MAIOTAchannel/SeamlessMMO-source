#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class ControlPanelCli
{
    private const string ServerSceneFolder = "Assets/_Server/Scenes";
    private const string PendingPlayKey = "SeamlessMMO.ControlPanel.PendingPlay";

    [InitializeOnLoadMethod]
    private static void RestorePendingPlayRequest()
    {
        if (SessionState.GetBool(PendingPlayKey, false))
        {
            SchedulePlayMode();
        }
    }

    public static void StartZoneServer()
    {
        var scenePath = FindServerScene(GetArgument("-zoneScene"));
        if (string.IsNullOrEmpty(scenePath))
        {
            Debug.LogError("ZoneServer requires an existing exact server scene path in -zoneScene.");
            return;
        }

        try
        {
            SessionState.SetBool(PendingPlayKey, true);
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            Debug.Log($"Control panel opened ZoneServer scene: {scenePath}");
            SchedulePlayMode();
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
        }
    }

    private static void SchedulePlayMode()
    {
        EditorApplication.update -= TryEnterPlayMode;
        EditorApplication.update += TryEnterPlayMode;
    }

    private static void TryEnterPlayMode()
    {
        if (EditorApplication.isCompiling || EditorApplication.isUpdating)
        {
            return;
        }

        EditorApplication.update -= TryEnterPlayMode;
        SessionState.EraseBool(PendingPlayKey);
        if (!EditorApplication.isPlayingOrWillChangePlaymode)
        {
            Debug.Log("Control panel is entering Play Mode.");
            EditorApplication.isPlaying = true;
        }
    }

    /// <summary>
    /// Control Panel must pass the complete Asset path.  A basename search can select a
    /// stale clone or the legacy StarterTown scene when generated Stage 3 scenes exist.
    /// </summary>
    public static string FindServerScene(string scenePath)
    {
        if (!IsExactServerScenePath(scenePath))
        {
            return null;
        }

        return AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath) != null ? scenePath : null;
    }

    public static bool IsExactServerScenePath(string scenePath)
    {
        return !string.IsNullOrWhiteSpace(scenePath) &&
            scenePath.StartsWith(ServerSceneFolder + "/", StringComparison.Ordinal) &&
            scenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) &&
            scenePath.IndexOf("..", StringComparison.Ordinal) < 0 &&
            scenePath.IndexOf('\\') < 0;
    }

    private static string GetArgument(string key)
    {
        var args = Environment.GetCommandLineArgs();
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], key, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }
}
#endif
