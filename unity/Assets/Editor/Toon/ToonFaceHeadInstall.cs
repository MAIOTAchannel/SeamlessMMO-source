using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class ToonFaceHeadInstall
{
    public static void Install()
    {
        const string prefab="Assets/_Shared/Prefab/Capsule.prefab";
        var root=PrefabUtility.LoadPrefabContents(prefab);
        try { if(!root.GetComponent<ToonFaceHeadDirection>()) root.AddComponent<ToonFaceHeadDirection>(); PrefabUtility.SaveAsPrefabAsset(root,prefab); }
        finally { PrefabUtility.UnloadPrefabContents(root); }
        var scene=EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan"); if(!player) throw new System.Exception("LookDev player missing");
        if(!player.GetComponent<ToonFaceHeadDirection>()) player.AddComponent<ToonFaceHeadDirection>();
        EditorSceneManager.MarkSceneDirty(scene); if(!EditorSceneManager.SaveScene(scene)) throw new System.Exception("scene save failed");
        AssetDatabase.SaveAssets(); Debug.Log("FACE HEAD INSTALL OK");
    }
}
