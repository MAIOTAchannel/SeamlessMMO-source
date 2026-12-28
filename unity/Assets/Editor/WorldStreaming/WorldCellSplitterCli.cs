#if UNITY_EDITOR
using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

/// <summary>
/// batchmode 用の入口。
/// -executeMethod WorldCellSplitterCli.Run -worldScene &lt;path&gt; [-cellSize &lt;m&gt;] [-outputRoot &lt;assetFolder&gt;]
/// </summary>
public static class WorldCellSplitterCli
{
    public static void Run()
    {
        string[] args = Environment.GetCommandLineArgs();
        int exitCode = 0;
        try
        {
            string scene = ReadValue(args, "-worldScene");
            if (string.IsNullOrEmpty(scene))
                throw new ArgumentException("-worldScene <path> is required.");
            string root = ReadValue(args, "-outputRoot") ?? WorldCellSplitter.DefaultOutputRoot;
            float cellSize = WorldCellSplitter.DefaultCellSize;
            string cellText = ReadValue(args, "-cellSize");
            if (cellText != null && !float.TryParse(cellText, NumberStyles.Float, CultureInfo.InvariantCulture, out cellSize))
                throw new ArgumentException("-cellSize must be a number.");
            Debug.Log(WorldCellSplitter.Summarize(WorldCellSplitter.Split(scene, root, cellSize)));
        }
        catch (Exception exception)
        {
            Debug.LogError($"[WorldCellSplitterCli] {exception}");
            exitCode = 1;
        }
        if (Application.isBatchMode)
            EditorApplication.Exit(exitCode);
    }

    private static string ReadValue(string[] args, string name)
    {
        for (int index = 0; index < args.Length - 1; index++)
            if (string.Equals(args[index], name, StringComparison.Ordinal))
                return args[index + 1];
        return null;
    }
}
#endif
