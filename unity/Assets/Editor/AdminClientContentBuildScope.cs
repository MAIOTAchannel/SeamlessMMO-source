#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>元シーンを編集せず、加算ロード用の表示・衝突シーンをビルド中だけ用意します。</summary>
public sealed class AdminClientContentBuildScope : IDisposable
{
    private bool _ownsFolder;
    public string[] BuildScenes { get; private set; }

    public AdminClientContentBuildScope(IEnumerable<string> clientScenes)
    {
        string[] originals = clientScenes.Distinct(StringComparer.Ordinal).ToArray();
        if (originals.Length == 0) throw new ArgumentException("Client scenes are required.");
        string[] contentPaths = originals.Select(AdminSceneContentPolicy.ContentScenePath).ToArray();
        if (contentPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != originals.Length)
            throw new ArgumentException("Client scene names must be unique.");
        if (AssetDatabase.IsValidFolder(AdminSceneContentPolicy.GeneratedFolder) || System.IO.Directory.Exists(AdminSceneContentPolicy.GeneratedFolder))
            throw new InvalidOperationException("Temporary admin content folder already exists; inspect the previous build before retrying.");
        AssetDatabase.CreateFolder("Assets", "__AdminBuildScenes");
        _ownsFolder = true;
        try
        {
            for (int index = 0; index < originals.Length; index++)
            {
                if (!AssetDatabase.CopyAsset(originals[index], contentPaths[index]))
                    throw new InvalidOperationException("Client content scene copy failed.");
                Scene previous = SceneManager.GetActiveScene();
                Scene copy = EditorSceneManager.OpenScene(contentPaths[index], OpenSceneMode.Additive);
                try
                {
                    foreach (GameObject root in copy.GetRootGameObjects())
                        if (AdminSceneContentPolicy.ShouldKeepBootstrapRoot(root)) UnityEngine.Object.DestroyImmediate(root);
                    if (!EditorSceneManager.SaveScene(copy)) throw new InvalidOperationException("Client content scene save failed.");
                }
                finally
                {
                    EditorSceneManager.CloseScene(copy, true);
                    if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
                }
            }
            // 起動シーンだけが接続・UI・カメラを持ち、以後のシーン切り替えで再生成しない。
            BuildScenes = new[] { originals[0] }.Concat(contentPaths).ToArray();
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (!_ownsFolder) return;
        _ownsFolder = false;
        if (!AssetDatabase.DeleteAsset(AdminSceneContentPolicy.GeneratedFolder))
            throw new InvalidOperationException("Temporary admin content scene cleanup failed.");
    }
}
#endif
