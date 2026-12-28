using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
public static class ToonNightGradeInstall
{
    public static void Run()
    {
        var scene=EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        var go=GameObject.Find("LookDev Volume"); if(!go) throw new System.InvalidOperationException("LookDev volume missing");
        if(!go.GetComponent<ToonNightGradeVolume>()) go.AddComponent<ToonNightGradeVolume>();
        EditorSceneManager.MarkSceneDirty(scene); EditorSceneManager.SaveScene(scene);
    }
}
