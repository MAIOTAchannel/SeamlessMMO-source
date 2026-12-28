#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>スタート・ログイン専用シーンとビルド順を再生成するEditorユーティリティ。</summary>
public static class FrontendSceneGenerator
{
    public const string StartScenePath = "Assets/_Client/Scenes/StartScene.unity";
    public const string LoginScenePath = "Assets/_Client/Scenes/LoginScene.unity";
    public const string FrostFrontendName = "FrostFrontend";

    [MenuItem("SeamlessMMO/Scenes/Generate Frontend Scenes")]
    public static void Generate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StartScenePath));
        CreateScene(StartScenePath, FrostFrontendPresenter.PresentationMode.StartScene);
        CreateScene(LoginScenePath, FrostFrontendPresenter.PresentationMode.LoginScene);

        EnsureBuildSettings();
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log("[FrontendSceneGenerator] StartScene / LoginScene を生成し、ビルド先頭へ登録しました。");
    }

    /// <summary>既存のゲームシーンと有効状態を保ち、起動・ログインシーンを先頭へ登録します。</summary>
    public static void EnsureBuildSettings()
    {
        var scenes = new List<EditorBuildSettingsScene>
        {
            new(StartScenePath, true),
            new(LoginScenePath, true),
        };
        foreach (EditorBuildSettingsScene scene in EditorBuildSettings.scenes)
        {
            if (scene.path == StartScenePath || scene.path == LoginScenePath)
                continue;
            scenes.Add(scene);
        }
        EditorBuildSettings.scenes = scenes.ToArray();
    }

    /// <summary>Unityの-batchmode -executeMethodから呼ぶ入口。</summary>
    public static void GenerateBatch()
    {
        Generate();
        EditorApplication.Exit(0);
    }

    private static void CreateScene(string path, FrostFrontendPresenter.PresentationMode mode)
    {
        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        var frontend = new GameObject(FrostFrontendName);
        FrostFrontendPresenter presenter = frontend.AddComponent<FrostFrontendPresenter>();
        presenter.Configure(mode);

        EditorSceneManager.MarkSceneDirty(scene);
        if (!EditorSceneManager.SaveScene(scene, path))
            throw new IOException($"シーンを保存できませんでした: {path}");
    }
}
#endif
