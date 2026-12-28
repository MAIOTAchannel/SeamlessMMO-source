using System;
using System.Collections.Generic;
using System.IO;
using Seamless.WorldStreaming;
using UnityEngine.SceneManagement;

/// <summary>スタート・ログイン・ゲームの独立シーン遷移に共通する名前解決を担当する。</summary>
public static class FrontendSceneFlow
{
    public const string StartSceneName = "StartScene";
    public const string LoginSceneName = "LoginScene";

    /// <summary>LoginSceneがゲームシーンを加算ロードしている間、旧オーバーレイの自動生成を止める。</summary>
    public static bool DedicatedLoginActive { get; set; }

    public static bool IsFrontendScene(string sceneName) =>
        string.Equals(sceneName, StartSceneName, StringComparison.Ordinal) ||
        string.Equals(sceneName, LoginSceneName, StringComparison.Ordinal);

    /// <summary>ビルド設定からフロントエンド2シーンを除いた最初のゲームシーンを返す。</summary>
    public static string ResolveGameplaySceneName()
    {
        var sceneNames = new List<string>();
        for (int i = 0; i < SceneManager.sceneCountInBuildSettings; i++)
        {
            string path = SceneUtility.GetScenePathByBuildIndex(i);
            sceneNames.Add(Path.GetFileNameWithoutExtension(path));
        }
        // 分割済みワールドは、元シーンではなく Base シーン（セルは ClientWorldStreamer が読む）を返す。
        return WorldStreamingCatalog.ResolveLoadScene(SelectGameplaySceneName(sceneNames));
    }

    public static string SelectGameplaySceneName(IEnumerable<string> sceneNames)
    {
        if (sceneNames == null)
            return string.Empty;
        foreach (string sceneName in sceneNames)
        {
            if (!string.IsNullOrEmpty(sceneName) && !IsFrontendScene(sceneName))
                return sceneName;
        }
        return string.Empty;
    }

    public static bool HasAutoLoginArgument(IEnumerable<string> arguments)
    {
        if (arguments == null)
            return false;
        foreach (string argument in arguments)
        {
            if (string.Equals(argument, "-autologin", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
