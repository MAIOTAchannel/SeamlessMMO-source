using System;
using System.IO;
using UnityEngine;
using UnityEngine.EventSystems;

public static class AdminSceneContentPolicy
{
    public const string GeneratedFolder = "Assets/__AdminBuildScenes";

    public static string ContentScenePath(string originalPath)
    {
        if (string.IsNullOrEmpty(originalPath) || !originalPath.StartsWith("Assets/_Client/Scenes/", StringComparison.Ordinal) ||
            !originalPath.EndsWith(".unity", StringComparison.Ordinal) || originalPath.Contains(".."))
            throw new ArgumentException("Invalid client scene path.");
        return GeneratedFolder + "/" + Path.GetFileNameWithoutExtension(originalPath) + "_AdminContent.unity";
    }

    public static bool ShouldKeepBootstrapRoot(GameObject root)
    {
        if (root == null) return false;
        if (root.GetComponentInChildren<NetworkManagerBase>(true) != null || root.GetComponentInChildren<Camera>(true) != null ||
            root.GetComponentInChildren<EventSystem>(true) != null) return true;
        foreach (Canvas canvas in root.GetComponentsInChildren<Canvas>(true))
            if (canvas.renderMode != RenderMode.WorldSpace) return true;
        foreach (MonoBehaviour component in root.GetComponentsInChildren<MonoBehaviour>(true))
            if (component is INetworkPacketHandler) return true;
        return false;
    }
}
