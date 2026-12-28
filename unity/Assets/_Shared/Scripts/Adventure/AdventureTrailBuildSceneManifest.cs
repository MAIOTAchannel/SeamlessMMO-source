using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// VS-00 専用 Client / Server build scene の追跡可能な正本です。
/// ProjectSettings の作業者ローカル cache ではなく、この asset から build 時の scene list を復元します。
/// </summary>
[CreateAssetMenu(fileName = "AdventureTrailBuildSceneManifest", menuName = "SeamlessMMO/Adventure Build Scene Manifest")]
public sealed class AdventureTrailBuildSceneManifest : ScriptableObject
{
    public const string AssetPath = "Assets/_Shared/Adventure/AdventureTrailBuildSceneManifest.asset";

    [SerializeField] private List<string> clientScenePaths = new();
    [SerializeField] private List<string> serverScenePaths = new();
    [SerializeField] private List<string> streamedClientScenePaths = new();

    public IReadOnlyList<string> ClientScenePaths => clientScenePaths;
    public IReadOnlyList<string> ServerScenePaths => serverScenePaths;
    /// <summary>ビルド時にセル分割する clientScenePaths の既定値。ローカル設定 JSON がない環境で復元に使う。</summary>
    public IReadOnlyList<string> StreamedClientScenePaths => streamedClientScenePaths;

#if UNITY_EDITOR
    public void ConfigureStreamedClientScenesForEditor(IEnumerable<string> paths)
    {
        streamedClientScenePaths = paths == null ? new List<string>() : new List<string>(paths);
    }

    /// <summary>決定的 configurator 専用の設定入口です。</summary>
    public void ConfigureForEditor(IEnumerable<string> clientPaths, IEnumerable<string> serverPaths)
    {
        clientScenePaths = clientPaths == null ? new List<string>() : new List<string>(clientPaths);
        serverScenePaths = serverPaths == null ? new List<string>() : new List<string>(serverPaths);
    }

#endif
}
