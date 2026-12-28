#if UNITY_EDITOR
using System;
using System.IO;
using System.Reflection;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

public static class AdminConsoleValidationCli
{
    public static void Capture()
    {
        string directory = Path.GetFullPath(Path.Combine(Application.dataPath, "../../outputs/admin-tests/ui"));
        Directory.CreateDirectory(directory);
        GameObject owner = null;
        var cameraObject = new GameObject("AdminConsoleValidationCamera");
        var texture = new RenderTexture(1920, 1080, 24);
        var pixels = new Texture2D(1920, 1080, TextureFormat.RGB24, false);
        RenderTexture previous = RenderTexture.active;
        try
        {
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.015f, 0.022f, 0.035f);
            camera.targetTexture = texture;
            camera.orthographic = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            for (int page = 0; page < 4; page++)
            {
                if (owner != null) UnityEngine.Object.DestroyImmediate(owner);
                owner = new GameObject("AdminConsoleValidation");
                var presenter = owner.AddComponent<AdminConsolePresenter>();
                typeof(AdminConsolePresenter).GetMethod("Start", flags).Invoke(presenter, null);
                Canvas canvas = owner.GetComponentInChildren<Canvas>();
                canvas.enabled = true;
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = camera;
                canvas.planeDistance = 10;
                typeof(AdminConsolePresenter).GetMethod("ShowPage", flags).Invoke(presenter, new object[] { page });
                Canvas.ForceUpdateCanvases();
                LayoutRebuilder.ForceRebuildLayoutImmediate(canvas.transform.GetChild(0) as RectTransform);
                foreach (TextMeshProUGUI label in owner.GetComponentsInChildren<TextMeshProUGUI>()) label.ForceMeshUpdate();
                Canvas.ForceUpdateCanvases();
                camera.Render();
                RenderTexture.active = texture;
                pixels.ReadPixels(new Rect(0, 0, 1920, 1080), 0, 0);
                pixels.Apply();
                File.WriteAllBytes(Path.Combine(directory, "admin-page-" + (page + 1) + ".png"), pixels.EncodeToPNG());
            }
            Debug.Log("Admin console visual capture completed: " + directory);
        }
        finally
        {
            RenderTexture.active = previous;
            UnityEngine.Object.DestroyImmediate(owner);
            UnityEngine.Object.DestroyImmediate(cameraObject);
            UnityEngine.Object.DestroyImmediate(texture);
            UnityEngine.Object.DestroyImmediate(pixels);
        }
    }
}
#endif
