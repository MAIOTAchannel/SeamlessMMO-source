#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;
using System;

/// <summary>
/// Unity batchmodeから呼び出すビルド入口。
/// </summary>
/// <remarks>
/// batchmodeでは起動後のターゲット切替ができないため、呼び出し側は
/// <c>-buildTarget StandaloneWindows64</c> または <c>-buildTarget StandaloneLinux64</c> を明示する。
/// Client/Serverのサブターゲットは起動時にも <c>-standaloneBuildSubtarget Player</c> または
/// <c>Server</c> を指定し、BuildScriptはBuildPlayer直前の設定を最終値として適用する。
/// </remarks>
public static class BuildCli
{
    public static void GenerateLinkXml()
    {
        Run(LinkXmlGenerator.Generate, nameof(GenerateLinkXml));
    }

    public static void BuildServer()
    {
        Run(BuildScript.BuildServer, nameof(BuildServer));
    }

    public static void BuildLinuxServer()
    {
        Run(BuildScript.BuildLinuxServer, nameof(BuildLinuxServer));
    }

    public static void BuildClient()
    {
        Run(BuildScript.BuildClient, nameof(BuildClient));
    }

    /// <summary>-buildTarget Android 必須。Android クライアント APK をビルドする。</summary>
    public static void BuildAndroidClient()
    {
        Run(BuildScript.BuildAndroidClient, nameof(BuildAndroidClient));
    }

    public static void BuildAll()
    {
        Run(BuildScript.BuildAll, nameof(BuildAll));
    }

    public static void BuildDevelopmentClient()
    {
        Run(BuildScript.BuildDevelopmentClient, nameof(BuildDevelopmentClient));
    }

    public static void BuildStarterTownOnlineClient()
    {
        Run(BuildScript.BuildStarterTownOnlineClient, nameof(BuildStarterTownOnlineClient));
    }

    public static void BuildDevelopmentServer()
    {
        Run(BuildScript.BuildDevelopmentServer, nameof(BuildDevelopmentServer));
    }

    /// <summary>VS-00 ハーネスだけが呼ぶ、manifest 固定・run 固有 output root の一括 build。</summary>
    public static void BuildVs00Harness()
    {
        Run(BuildScript.BuildVs00Harness, nameof(BuildVs00Harness));
    }

    private static void Run(Func<bool> build, string commandName)
    {
        try
        {
            Complete(build(), commandName);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            Debug.LogError($"{commandName} failed with an exception.");
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(1);
            }
        }
    }

    private static void Complete(bool success, string commandName)
    {
        if (success)
        {
            Debug.Log($"{commandName} completed successfully.");
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(0);
            }

            return;
        }

        Debug.LogError($"{commandName} failed.");
        if (Application.isBatchMode)
        {
            EditorApplication.Exit(1);
        }
    }
}
#endif
