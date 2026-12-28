using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>プレビュー中の Light/RenderSettings をシーン保存へ残さない。</summary>
[InitializeOnLoad]
public static class DayNightPreviewSaveGuard
{
    static DayNightPreviewSaveGuard()
    {
        EditorSceneManager.sceneSaving += StopPreviewForScene;
        AssemblyReloadEvents.beforeAssemblyReload += StopPreviewForAllScenes;
    }

    private static void StopPreviewForScene(Scene scene, string _)
    {
        foreach (DayNightController controller in Object.FindObjectsByType<DayNightController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (controller.gameObject.scene == scene)
                controller.StopPreview();
        }

        foreach (WorldPostProcessController postProcess in Object.FindObjectsByType<WorldPostProcessController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (postProcess.gameObject.scene == scene)
                postProcess.ResetEditorWeights();
        }
    }

    private static void StopPreviewForAllScenes()
    {
        foreach (DayNightController controller in Object.FindObjectsByType<DayNightController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            controller.StopPreview();

        foreach (WorldPostProcessController postProcess in Object.FindObjectsByType<WorldPostProcessController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            postProcess.ResetEditorWeights();
    }
}
