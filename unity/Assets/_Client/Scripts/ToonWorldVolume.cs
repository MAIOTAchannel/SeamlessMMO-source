using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

// Preserve the scene's own post-processing; only supply the day/night character grade.
internal sealed class ToonWorldVolume : MonoBehaviour
{
#if !UNITY_SERVER
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Install()
    {
        if (Application.isMobilePlatform) return;
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
        OnSceneLoaded(SceneManager.GetActiveScene(), LoadSceneMode.Single);
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (scene.name != "StarterTown") return;
        foreach (GameObject root in scene.GetRootGameObjects())
            if (root.GetComponent<ToonNightGradeVolume>()) return;
        var go = new GameObject("Toon Night Grade Volume");
        SceneManager.MoveGameObjectToScene(go, scene);
        var volume = go.AddComponent<Volume>();
        volume.isGlobal = true;
        volume.priority = 30;
        go.AddComponent<ToonNightGradeVolume>().followDayNight = true;
    }
#endif
}
