#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;

public sealed class BuildScript : EditorWindow
{
    private const string DefaultOutputRoot = "Builds";
    private const string ClientSceneFolder = "Assets/_Client/Scenes";
    private const string ServerSceneFolder = "Assets/_Server/Scenes";
    private const string ServerOutputFolderName = "Server";
    private const string ServerExecutableName = "ZoneServer.exe";
    private const string LinuxServerOutputFolderName = "LinuxServer";
    private const string LinuxServerExecutableName = "ZoneServer.x86_64";

    private readonly SceneList clientScenes = new();
    private readonly SceneList serverScenes = new();
    private readonly List<string> streamedClientScenes = new();

    private string outputRoot;
    private bool developmentBuild;
    private bool cleanBeforeBuild;
    private BuildTargetKind selectedTarget;
    private Vector2 scrollPosition;
    private bool buildQueued;

    [MenuItem("SeamlessMMO/Build/Open Build Window")]
    public static void Open()
    {
        var window = GetWindow<BuildScript>("ビルド");
        window.minSize = new Vector2(560f, 520f);
        window.Show();
    }

    [MenuItem("SeamlessMMO/Build/Build and Run Server")]
    public static void BuildAndRunServerMenu()
    {
        try
        {
            BuildAndRunServer(BuildSettings.Load());
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            ShowDialogOrLogError("Build Failed", exception.Message);
        }
    }

    private void OnEnable()
    {
        LoadSettings();
    }

    private void OnGUI()
    {
        scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);

        DrawHeader();
        EditorGUILayout.Space(8f);
        DrawBuildSettings();
        EditorGUILayout.Space(8f);
        DrawSceneEditor();
        EditorGUILayout.Space(10f);
        DrawBuildButtons();

        EditorGUILayout.EndScrollView();
    }

    private void DrawHeader()
    {
        EditorGUILayout.LabelField("ビルド", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox("Scene を登録して、出力方法を選んでからビルドします。", MessageType.None);
    }

    private void DrawBuildSettings()
    {
        using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
        {
            EditorGUILayout.LabelField("設定", EditorStyles.boldLabel);

            selectedTarget = (BuildTargetKind)GUILayout.Toolbar((int)selectedTarget, new[] { "クライアント", "サーバー" });
            using (new EditorGUILayout.HorizontalScope())
            {
                outputRoot = EditorGUILayout.TextField("出力先", outputRoot);
                if (GUILayout.Button("参照", GUILayout.Width(76f)))
                {
                    BrowseOutputRoot();
                }
            }

            developmentBuild = EditorGUILayout.Toggle("開発ビルド", developmentBuild);
            cleanBeforeBuild = EditorGUILayout.Toggle("出力先を掃除してからビルド", cleanBeforeBuild);
        }
    }

    private void DrawSceneEditor()
    {
        switch (selectedTarget)
        {
            case BuildTargetKind.Client:
                // Client も有効な Scene だけをビルドするため、チェックボックスを出す。
                DrawSceneList("クライアント Scene", clientScenes, ClientSceneFolder, true, splitPerScene: false, streamedClientScenes);
                break;
            case BuildTargetKind.Server:
                DrawSceneList("サーバー Scene", serverScenes, ServerSceneFolder, true, splitPerScene: true);
                break;
        }
    }

    private void DrawSceneList(string title, SceneList sceneList, string defaultFolder, bool showBuildCheckbox, bool splitPerScene, List<string> streamedScenes = null)
    {
        using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();

                if (GUILayout.Button("Scene追加", GUILayout.Width(86f)))
                {
                    AddSceneWithDialog(sceneList, defaultFolder);
                }

                if (GUILayout.Button("自動追加", GUILayout.Width(76f)))
                {
                    AddScenesFromFolder(sceneList, defaultFolder);
                }

                if (showBuildCheckbox && GUILayout.Button("全選択", GUILayout.Width(60f)))
                {
                    sceneList.SetAllEnabled(true);
                    SaveSettings();
                }

                if (showBuildCheckbox && GUILayout.Button("全解除", GUILayout.Width(60f)))
                {
                    sceneList.SetAllEnabled(false);
                    SaveSettings();
                }

                if (GUILayout.Button("クリア", GUILayout.Width(56f)) &&
                    EditorUtility.DisplayDialog("Sceneをクリア", $"{title} をすべて消しますか？", "クリア", "キャンセル"))
                {
                    sceneList.Clear();
                    SaveSettings();
                }
            }

            if (sceneList.Paths.Count == 0)
            {
                EditorGUILayout.HelpBox("Scene が選択されていません。", MessageType.Warning);
                return;
            }

            if (showBuildCheckbox)
            {
                EditorGUILayout.HelpBox(
                    splitPerScene
                        ? "チェックが入っている Scene だけを、1つずつ別々にビルドします。"
                        : "チェックが入っている Scene だけをビルドへ含めます。",
                    MessageType.None);
            }

            var pendingAction = SceneListAction.None;
            var pendingIndex = -1;

            for (var index = 0; index < sceneList.Paths.Count; index++)
            {
                var action = DrawSceneRow(sceneList, index, showBuildCheckbox, streamedScenes);
                if (action != SceneListAction.None)
                {
                    pendingAction = action;
                    pendingIndex = index;
                    break;
                }
            }

            if (pendingAction != SceneListAction.None)
            {
                ApplySceneListAction(sceneList, pendingIndex, pendingAction);
                SaveSettings();
                Repaint();
            }
        }
    }

    private SceneListAction DrawSceneRow(SceneList sceneList, int index, bool showBuildCheckbox, List<string> streamedScenes = null)
    {
        var path = sceneList.Paths[index];
        var action = SceneListAction.None;

        using (new EditorGUILayout.HorizontalScope())
        {
            if (showBuildCheckbox)
            {
                var enabled = EditorGUILayout.Toggle(sceneList.IsEnabled(index), GUILayout.Width(18f));
                if (enabled != sceneList.IsEnabled(index))
                {
                    sceneList.SetEnabled(index, enabled);
                    SaveSettings();
                }
            }

            EditorGUILayout.LabelField((index + 1).ToString(), GUILayout.Width(22f));

            var sceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(path);
            var newScene = (SceneAsset)EditorGUILayout.ObjectField(sceneAsset, typeof(SceneAsset), false);
            var newPath = newScene == null ? string.Empty : AssetDatabase.GetAssetPath(newScene);

            if (!string.IsNullOrEmpty(newPath) && newPath != path)
            {
                sceneList.Paths[index] = newPath;
                // セル分割の指定は、差し替え後のシーンへ引き継ぐ。
                if (streamedScenes != null && streamedScenes.RemoveAll(scene => scene == path) > 0)
                {
                    streamedScenes.Add(newPath);
                }

                SaveSettings();
            }

            using (new EditorGUI.DisabledScope(index == 0))
            {
                if (GUILayout.Button("▲", GUILayout.Width(28f)))
                {
                    action = SceneListAction.MoveUp;
                }
            }

            using (new EditorGUI.DisabledScope(index >= sceneList.Paths.Count - 1))
            {
                if (GUILayout.Button("▼", GUILayout.Width(28f)))
                {
                    action = SceneListAction.MoveDown;
                }
            }

            if (GUILayout.Button("確認", GUILayout.Width(48f)))
            {
                PingAsset(path);
            }

            if (streamedScenes != null)
            {
                var streamed = streamedScenes.Contains(path);
                var newStreamed = GUILayout.Toggle(streamed, new GUIContent("セル分割", "ビルド時にワールドをセル分割し、Base + セルとして含めます。"), GUILayout.Width(70f));
                if (newStreamed != streamed)
                {
                    if (newStreamed)
                    {
                        streamedScenes.Add(path);
                    }
                    else
                    {
                        streamedScenes.RemoveAll(scene => scene == path);
                    }

                    SaveSettings();
                }
            }

            if (GUILayout.Button("×", GUILayout.Width(28f)))
            {
                action = SceneListAction.Remove;
            }
        }

        var currentPath = sceneList.Paths.ElementAtOrDefault(index);
        if (!string.IsNullOrEmpty(currentPath) && !File.Exists(currentPath))
        {
            EditorGUILayout.HelpBox($"{currentPath} が見つかりません。", MessageType.Error);
        }

        return action;
    }

    private static void ApplySceneListAction(SceneList sceneList, int index, SceneListAction action)
    {
        switch (action)
        {
            case SceneListAction.MoveUp:
                sceneList.Move(index, index - 1);
                break;
            case SceneListAction.MoveDown:
                sceneList.Move(index, index + 1);
                break;
            case SceneListAction.Remove:
                sceneList.RemoveAt(index);
                break;
        }
    }

    private void DrawBuildButtons()
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("保存", GUILayout.Height(30f)))
            {
                SaveSettings();
            }

            if (GUILayout.Button("出力先を開く", GUILayout.Height(30f)))
            {
                SaveSettings();
                RevealOutputRoot(BuildSettings.Load());
            }
        }

        var targetName = selectedTarget == BuildTargetKind.Client ? "クライアント" : "サーバー";
        var modeName = selectedTarget == BuildTargetKind.Server ? "Sceneごと" : "まとめて";

        if (GUILayout.Button($"{targetName}をビルド（{modeName}）", GUILayout.Height(40f)))
        {
            SaveSettings();
            QueueBuildSelected();
        }

        if (selectedTarget == BuildTargetKind.Server &&
            GUILayout.Button("サーバーをビルドして起動（再起動）", GUILayout.Height(40f)))
        {
            SaveSettings();
            QueueBuildAndRunServer();
        }
    }

    private void QueueBuildSelected()
    {
        if (buildQueued)
        {
            return;
        }

        buildQueued = true;
        EditorApplication.delayCall += RunQueuedBuild;
    }

    private void RunQueuedBuild()
    {
        buildQueued = false;
        try
        {
            BuildSelected();
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            ShowDialogOrLogError("Build Failed", exception.Message);
        }
    }

    private void QueueBuildAndRunServer()
    {
        if (buildQueued)
        {
            return;
        }

        buildQueued = true;
        EditorApplication.delayCall += RunQueuedBuildAndRunServer;
    }

    private void RunQueuedBuildAndRunServer()
    {
        buildQueued = false;
        try
        {
            BuildAndRunServer(BuildSettings.Load());
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            ShowDialogOrLogError("Build Failed", exception.Message);
        }
    }

    private void BuildSelected()
    {
        var settings = BuildSettings.Load();
        var success = selectedTarget switch
        {
            BuildTargetKind.Client => BuildClient(settings, clientScenes, streamedClientScenes),
            BuildTargetKind.Server => BuildServer(settings, serverScenes),
            _ => false
        };

        if (success)
        {
            RevealOutputRoot(settings);
        }
    }

    private void AddSceneWithDialog(SceneList sceneList, string defaultFolder)
    {
        var absoluteFolder = Path.GetFullPath(defaultFolder);
        var selectedPath = EditorUtility.OpenFilePanel("Sceneを追加", Directory.Exists(absoluteFolder) ? absoluteFolder : Directory.GetCurrentDirectory(), "unity");
        if (string.IsNullOrEmpty(selectedPath))
        {
            return;
        }

        var relativePath = MakeRelativeToProject(selectedPath);
        if (!relativePath.StartsWith("Assets", StringComparison.OrdinalIgnoreCase))
        {
            ShowDialogOrLogError("Sceneを追加できません", "このプロジェクトの Assets フォルダ内にある Scene を選んでください。");
            return;
        }

        sceneList.Add(relativePath);
        SaveSettings();
    }

    private void AddScenesFromFolder(SceneList sceneList, string folder)
    {
        foreach (var path in FindScenes(folder))
        {
            sceneList.Add(path);
        }

        SaveSettings();
    }

    public static bool BuildClient()
    {
        var data = BuildSettingsStore.Load();
        var settings = BuildSettings.FromStore(data);
        var scenes = SceneList.FromStore(data.clientScenes);
        EnsureDefaultScenes(scenes, ClientSceneFolder);
        return BuildClient(settings, scenes, data.streamedClientScenes);
    }

    public static bool BuildServer()
    {
        var data = BuildSettingsStore.Load();
        var settings = BuildSettings.FromStore(data);
        var scenes = SceneList.FromStore(data.serverScenes);
        EnsureDefaultScenes(scenes, ServerSceneFolder);
        return BuildServer(settings, scenes);
    }

    /// <summary>
    /// コンテナ（Docker / Agones）用に Linux Dedicated Server をビルドする。
    /// Linux Dedicated Server Build Support モジュールがインストールされている必要がある。
    /// CLI からは -executeMethod BuildCli.BuildLinuxServer で呼び出す。
    /// </summary>
    public static bool BuildLinuxServer()
    {
        var data = BuildSettingsStore.Load();
        var settings = BuildSettings.FromStore(data);
        var scenes = SceneList.FromStore(data.serverScenes);
        EnsureDefaultScenes(scenes, ServerSceneFolder);
        return BuildLinuxServer(settings, scenes);
    }

    public static bool BuildAll()
    {
        return BuildClient() && BuildServer();
    }

    /// <summary>固定された管理ワールドのシーン一覧から、既存のビルド処理で成果物を生成します。</summary>
    public static bool BuildAdminWorld(string[] scenes, string outputRoot, bool server, bool linux)
    {
        var target = linux && server ? BuildTarget.StandaloneLinux64 : BuildTarget.StandaloneWindows64;
        var subtarget = server ? StandaloneBuildSubtarget.Server : StandaloneBuildSubtarget.Player;
        // バッチ中のターゲット変更ではスクリプトの再コンパイルが間に合わないため起動時指定を必須にする。
        if (EditorUserBuildSettings.activeBuildTarget != target ||
            EditorUserBuildSettings.standaloneBuildSubtarget != subtarget)
            throw new InvalidOperationException("Admin build requires matching -buildTarget and -standaloneBuildSubtarget at Editor startup.");
        if (!ValidateScenes("Admin World", scenes) || !BuildAddressablesContent())
            return false;
        var settings = new BuildSettings(outputRoot, developmentBuild: true, cleanBeforeBuild: false,
            selectedTarget: server ? BuildTargetKind.Server : BuildTargetKind.Client);
        return Build("Admin World", scenes,
            Path.Combine(outputRoot, server ? (linux ? "MmoServer.x86_64" : "MmoServer.exe") : "MmoClient.exe"),
            subtarget, settings, target);
    }

    /// <summary>
    /// VS-00 の実機ハーネス用に、設定ファイルを書き換えず Development Client を出力します。
    /// Release には Development/Test 専用シナリオを含めないため、通常の BuildClient と用途を分離します。
    /// </summary>
    public static bool BuildDevelopmentClient()
    {
        var data = BuildSettingsStore.Load();
        data.developmentBuild = true;
        var settings = BuildSettings.FromStore(data);
        var scenes = SceneList.FromStore(data.clientScenes);
        EnsureDefaultScenes(scenes, ClientSceneFolder);
        return BuildClient(settings, scenes, data.streamedClientScenes);
    }

    /// <summary>本番 StarterTown 用のクライアントをローカル用ビルドと別の出力先に生成します。</summary>
    public static bool BuildStarterTownOnlineClient()
    {
        if (!TryGetCommandLineValue("-onlineClientOutputRoot", out string outputRoot) ||
            string.IsNullOrWhiteSpace(outputRoot))
        {
            Debug.LogError("BuildStarterTownOnlineClient requires -onlineClientOutputRoot.");
            return false;
        }

        var settings = new BuildSettings(Path.GetFullPath(outputRoot), developmentBuild: true,
            cleanBeforeBuild: false, selectedTarget: BuildTargetKind.Client);
        var scenes = SceneList.FromStore(new BuildSettingsStore.SceneListData
        {
            paths = new List<string> { "Assets/_Client/Scenes/StarterTown/StarterTown.unity" },
            enabled = new List<bool> { true }
        });
        return BuildClient(settings, scenes, Array.Empty<string>());
    }

    /// <summary>VS-00 の Development/Test 用に各専用 Zone を Development Server として出力します。</summary>
    public static bool BuildDevelopmentServer()
    {
        var data = BuildSettingsStore.Load();
        data.developmentBuild = true;
        var settings = BuildSettings.FromStore(data);
        var scenes = SceneList.FromStore(data.serverScenes);
        EnsureDefaultScenes(scenes, ServerSceneFolder);
        return BuildServer(settings, scenes);
    }

    /// <summary>
    /// Android クライアント（APK）をビルドする。CLI からは
    /// <c>-buildTarget Android -executeMethod BuildCli.BuildAndroidClient</c> で呼び出す。
    /// 既存の Windows Client パイプライン（streaming / splitPerScene）は Windows 専用なので、
    /// 有効なクライアント Scene（AdventureTrailWorld 無効時は StartScene/LoginScene/StarterTown）を
    /// 1 本の APK へまとめる最小構成で行う。出力は <c>Builds/Android/MmoClient.apk</c>。
    /// </summary>
    public static bool BuildAndroidClient()
    {
        var data = BuildSettingsStore.Load();
        var settings = BuildSettings.FromStore(data);
        var sceneList = SceneList.FromStore(data.clientScenes);
        EnsureDefaultScenes(sceneList, ClientSceneFolder);
        var scenes = sceneList.EnabledPaths()
            .Where(path => path.StartsWith(ClientSceneFolder, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (!ValidateScenes("Android Client", scenes))
        {
            return false;
        }

        // Addressables は activeBuildTarget 向けに生成される（BuildSet の注記参照）。
        // batchmode では切替不可のため、Android 以外で起動されたら誤ビルドを拒否する。
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
        {
            Debug.LogError(
                $"Batch build target mismatch: active target is {EditorUserBuildSettings.activeBuildTarget}, " +
                "but Android is required. Start Unity with -buildTarget Android.");
            return false;
        }

        var locationPathName = Path.Combine(settings.OutputRoot, "Android", "MmoClient.apk");
        if (!PrepareOutput(locationPathName, settings.CleanBeforeBuild))
        {
            return false;
        }

        if (!BuildAddressablesContent())
        {
            return false;
        }

        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        // モバイルは横向き固定（HUD・ログイン UI は横長前提）。AutoRotation だと端末の
        // 自動回転ロック（システム設定）で縦のままになるため、絶対指定を使う。
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
        // Resizable Window（フリーフォームウィンドウ）を無効化する。有効だと一部端末で
        // orientation 指定が無視され、縦向きバッファが横向き画面に引き伸ばされて描画される。
        PlayerSettings.Android.resizeableActivity = false;
        EditorUserBuildSettings.androidBuildSubtarget = MobileTextureSubtarget.ASTC;

        var options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = locationPathName,
            target = BuildTarget.Android,
            options = settings.DevelopmentBuild ? BuildOptions.Development : BuildOptions.None,
        };

        Debug.Log($"Building Android client: {Path.GetFullPath(locationPathName)} scenes=[{string.Join(", ", scenes)}]");
        var report = BuildPipeline.BuildPlayer(options);
        var summary = report.summary;
        if (summary.result == BuildResult.Succeeded)
        {
            Debug.Log($"Android client build succeeded: {summary.totalSize / 1024 / 1024} MB, {summary.totalTime}");
            return true;
        }

        Debug.LogError($"Android client build failed: {summary.result}");
        ShowDialogOrLogError("Build Failed", $"Android client build failed: {summary.result}");
        return false;
    }

    /// <summary>
    /// VS-00 専用 manifest と <c>-vs00OutputRoot</c> を必須にして Client/Zone を同じ Development
    /// build identity へ出力します。ローカル BuildSettings JSON や通常の Builds/ を参照・更新しません。
    /// </summary>
    public static bool BuildVs00Harness()
    {
        if (!TryGetCommandLineValue("-vs00OutputRoot", out string outputRoot) || string.IsNullOrWhiteSpace(outputRoot))
        {
            Debug.LogError("BuildVs00Harness requires -vs00OutputRoot.");
            return false;
        }

        AdventureTrailBuildSceneManifest manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(
            AdventureTrailBuildSceneManifest.AssetPath);
        if (manifest == null || manifest.ClientScenePaths.Count == 0 || manifest.ServerScenePaths.Count == 0)
        {
            Debug.LogError("BuildVs00Harness requires a non-empty AdventureTrailBuildSceneManifest.");
            return false;
        }

        string repositoryRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
        string vs00Root = Path.Combine(repositoryRoot, "outputs", "adventure-vs00", "builds");
        string vs10Root = Path.Combine(repositoryRoot, "outputs", "adventure-vs10", "builds");
        string fullOutputRoot = Path.GetFullPath(outputRoot);
        bool permittedVs00 = fullOutputRoot.StartsWith(Path.GetFullPath(vs00Root) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        bool permittedVs10 = fullOutputRoot.StartsWith(Path.GetFullPath(vs10Root) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        if (!permittedVs00 && !permittedVs10)
        {
            Debug.LogError("BuildVs00Harness output root must be under repository outputs/adventure-vs00/builds or outputs/adventure-vs10/builds.");
            return false;
        }

        var settings = new BuildSettings(fullOutputRoot, developmentBuild: true, cleanBeforeBuild: false,
            selectedTarget: BuildTargetKind.Client);
        var clientScenes = new SceneList();
        clientScenes.CopyFromStore(new BuildSettingsStore.SceneListData
        {
            paths = new List<string>(manifest.ClientScenePaths),
            enabled = Enumerable.Repeat(true, manifest.ClientScenePaths.Count).ToList(),
        });
        var serverScenes = new SceneList();
        serverScenes.CopyFromStore(new BuildSettingsStore.SceneListData
        {
            paths = new List<string>(manifest.ServerScenePaths),
            enabled = Enumerable.Repeat(true, manifest.ServerScenePaths.Count).ToList(),
        });
        return BuildClient(settings, clientScenes, Vs00StreamedScenes) &&BuildServer(settings, serverScenes);
    }

    // VS-00 は manifest 固定のシーン構成なので、セル分割しない。
    internal static readonly IReadOnlyList<string> Vs00StreamedScenes = Array.Empty<string>();

    internal const string NoWorldStreamingFlag = "-noWorldStreaming";

    /// <summary>分割対象の一覧から、ビルド一覧に残っているものだけを重複なく返す。</summary>
    internal static List<string> PruneStreamedScenes(IEnumerable<string> streamed, IEnumerable<string> clientPaths)
    {
        var paths = new HashSet<string>(clientPaths ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        return (streamed ?? Enumerable.Empty<string>()).Where(paths.Contains).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>クライアントのビルドで何を分割するかの決定。副作用はなく、全ての入口が BuildClient 経由でこれを使う。</summary>
    internal readonly struct ClientStreamingPlan
    {
        public ClientStreamingPlan(string[] scenes, string[] streamedScenes, bool enabled)
        {
            Scenes = scenes;
            StreamedScenes = streamedScenes;
            Enabled = enabled;
        }

        public string[] Scenes { get; }
        public string[] StreamedScenes { get; }
        public bool Enabled { get; }
    }

    internal static ClientStreamingPlan PlanClientStreaming(IEnumerable<string> enabledScenes, IEnumerable<string> streamedScenes, IEnumerable<string> commandLineArgs)
    {
        var scenes = (enabledScenes ?? Enumerable.Empty<string>()).ToArray();
        var disabled = (commandLineArgs ?? Enumerable.Empty<string>())
            .Any(argument => string.Equals(argument, NoWorldStreamingFlag, StringComparison.OrdinalIgnoreCase));
        return new ClientStreamingPlan(scenes, WorldStreamingBuildScope.SelectTargets(scenes, disabled ? null : streamedScenes), !disabled);
    }

    private static bool TryGetCommandLineValue(string argumentName, out string value)
    {
        string[] arguments = Environment.GetCommandLineArgs();
        for (int index = 0; index + 1 < arguments.Length; index++)
        {
            if (string.Equals(arguments[index], argumentName, StringComparison.OrdinalIgnoreCase))
            {
                value = arguments[index + 1];
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static bool BuildClient(BuildSettings settings, SceneList scenes, IEnumerable<string> streamedScenes)
    {
        // セル分割を指定されたワールドは、Base + 全セルへ置き換えてビルドする。分割に失敗したら例外でビルドを中止する。
        // -noWorldStreaming を付けると、分割せず従来どおりシーン全体をビルドする（切り分け用）。
        var plan = PlanClientStreaming(scenes.EnabledPaths(), streamedScenes, Environment.GetCommandLineArgs());
        using var streaming = WorldStreamingBuildScope.Create(plan.Scenes, plan.StreamedScenes, plan.Enabled);
        return BuildSet(
            "Client",
            // Server と同じく、ビルド一覧で無効にした Scene は成果物へ含めない
            // （docs/system-gap-analysis.md 4.4）。
            streaming.BuildScenes,
            Path.Combine(settings.OutputRoot, "Client"),
            "MmoClient.exe",
            StandaloneBuildSubtarget.Player,
            settings,
            splitPerScene: false);
    }

    private static bool BuildServer(BuildSettings settings, SceneList scenes)
    {
        return BuildSet(
            "Dedicated Server",
            scenes.EnabledPaths().ToArray(),
            Path.Combine(settings.OutputRoot, ServerOutputFolderName),
            ServerExecutableName,
            StandaloneBuildSubtarget.Server,
            settings,
            splitPerScene: true);
    }

    private static bool BuildLinuxServer(BuildSettings settings, SceneList scenes)
    {
        return BuildSet(
            "Dedicated Server (Linux)",
            scenes.EnabledPaths().ToArray(),
            Path.Combine(settings.OutputRoot, LinuxServerOutputFolderName),
            LinuxServerExecutableName,
            StandaloneBuildSubtarget.Server,
            settings,
            splitPerScene: true,
            BuildTarget.StandaloneLinux64);
    }

    /// <summary>
    /// サーバーをビルドし、ビルド成功後に自動起動する。
    /// 既に起動中のサーバーがあれば、出力フォルダのロックを避けるためビルド前に停止する（停止→ビルド→起動）。
    /// </summary>
    private static void BuildAndRunServer(BuildSettings settings)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            ShowDialogOrLogError("ビルドできません", "Play Mode の切り替え中はビルドできません。");
            return;
        }

        var scenes = LoadServerScenesForBuild();
        if (!ValidateScenes("Dedicated Server", scenes))
        {
            return;
        }

        var serverFolder = Path.Combine(settings.OutputRoot, ServerOutputFolderName);
        var executables = scenes
            .Select(scene => Path.Combine(serverFolder, Path.GetFileNameWithoutExtension(scene), ServerExecutableName))
            .ToArray();

        // 起動中のサーバーが出力ファイルをロックしているとビルド（特に掃除）に失敗するため、先に停止する
        StopRunningServers(executables);

        var builtExecutables = new List<string>();
        foreach (var scene in scenes)
        {
            var sceneName = Path.GetFileNameWithoutExtension(scene);
            var location = Path.Combine(serverFolder, sceneName, ServerExecutableName);
            if (!Build($"Dedicated Server - {sceneName}", new[] { scene }, location, StandaloneBuildSubtarget.Server, settings))
            {
                return;
            }

            builtExecutables.Add(location);
        }

        // ビルドが成功したサーバーを起動する
        foreach (var executable in builtExecutables)
        {
            LaunchServer(executable);
        }
    }

    /// <summary>
    /// 保存済みのサーバー Scene 設定（チェックの入ったもの）を読み込む。未設定ならフォルダを自動スキャンする。
    /// </summary>
    private static string[] LoadServerScenesForBuild()
    {
        var sceneList = SceneList.FromStore(BuildSettingsStore.Load().serverScenes);
        if (sceneList.Paths.Count > 0)
        {
            return sceneList.EnabledPaths().ToArray();
        }

        return FindScenes(ServerSceneFolder);
    }

    private static void EnsureDefaultScenes(SceneList sceneList, string folder)
    {
        if (sceneList.Paths.Count == 0)
        {
            sceneList.Set(FindScenes(folder));
        }
    }

    /// <summary>
    /// 指定した実行ファイルから起動されているプロセスを停止する。
    /// </summary>
    private static void StopRunningServers(IEnumerable<string> executables)
    {
        foreach (var executable in executables)
        {
            StopRunningServer(executable);
        }
    }

    /// <summary>
    /// 指定した実行ファイルのあるビルドフォルダから起動中のプロセスを停止する。
    /// サーバー本体に加え、フォルダ内のファイルをロックする UnityCrashHandler64 も停止する。
    /// </summary>
    private static void StopRunningServer(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        // サーバー本体。ビルドフォルダ専用の名前なので、パスが取得できない場合は名前一致で停止する。
        StopProcessesInDirectory(Path.GetFileNameWithoutExtension(executablePath), directory, allowNameOnlyFallback: true);

        // Unity ビルドは exe と同じフォルダに UnityCrashHandler64.exe を置く。これがサーバー終了後も
        // フォルダ内のファイルをロックし、出力フォルダの掃除（削除）を妨げることがある。
        // ただしエディタ本体のクラッシュハンドラと同名のため、必ずパスがビルドフォルダ内かを確認して停止する。
        StopProcessesInDirectory("UnityCrashHandler64", directory, allowNameOnlyFallback: false);
    }

    /// <summary>
    /// 指定したプロセス名のうち、実行ファイルが指定フォルダ内にあるものを停止する。
    /// </summary>
    /// <param name="processName">プロセス名（拡張子なし）</param>
    /// <param name="directory">対象のビルドフォルダ</param>
    /// <param name="allowNameOnlyFallback">実行ファイルのパスを取得できない場合に名前一致だけで停止してよいか</param>
    private static void StopProcessesInDirectory(string processName, string directory, bool allowNameOnlyFallback)
    {
        var directoryFull = Path.GetFullPath(directory);

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(processName);
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"プロセス列挙に失敗しました（{processName}）: {exception.Message}");
            return;
        }

        foreach (var process in processes)
        {
            try
            {
                // 別ビット数・権限などで MainModule にアクセスできない場合は null になる
                string modulePath = null;
                try
                {
                    modulePath = process.MainModule?.FileName;
                }
                catch
                {
                    // アクセス不可
                }

                if (modulePath == null)
                {
                    // パス不明。無関係なプロセス（エディタ等）を誤って止めないよう、許可された場合だけ名前一致で停止する。
                    if (!allowNameOnlyFallback)
                    {
                        continue;
                    }
                }
                else if (!IsWithinDirectory(modulePath, directoryFull))
                {
                    continue;
                }

                Debug.Log($"プロセスを停止します: {process.ProcessName} (PID {process.Id})");
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"プロセスの停止に失敗しました（PID {process.Id}）: {exception.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    /// <summary>
    /// 指定したファイルが指定フォルダ内にあるかを判定する。
    /// </summary>
    private static bool IsWithinDirectory(string filePath, string directoryFull)
    {
        var fileFull = Path.GetFullPath(filePath);
        var normalizedDir = directoryFull.EndsWith(Path.DirectorySeparatorChar.ToString())
            ? directoryFull
            : directoryFull + Path.DirectorySeparatorChar;

        return fileFull.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 指定した実行ファイルでサーバーを起動する。
    /// </summary>
    private static void LaunchServer(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath);
        if (!File.Exists(fullPath))
        {
            Debug.LogError($"サーバーの実行ファイルが見つかりません: {fullPath}");
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fullPath,
                WorkingDirectory = Path.GetDirectoryName(fullPath),
                UseShellExecute = true
            };

            var process = Process.Start(startInfo);
            Debug.Log($"サーバーを起動しました: {fullPath} (PID {process?.Id})");
        }
        catch (Exception exception)
        {
            Debug.LogError($"サーバーの起動に失敗しました: {fullPath}\n{exception}");
            ShowDialogOrLogError("サーバー起動に失敗", $"{fullPath}\n\n{exception.Message}");
        }
    }

    private static bool BuildSet(
        string label,
        string[] scenes,
        string outputFolder,
        string executableName,
        StandaloneBuildSubtarget subtarget,
        BuildSettings settings,
        bool splitPerScene,
        BuildTarget target = BuildTarget.StandaloneWindows64)
    {
        if (!ValidateScenes(label, scenes))
        {
            return false;
        }

        // Addressables は現在の activeBuildTarget 向けにカタログと bundle を生成する。
        // BuildPlayer 内での切替に任せると、切替前のターゲットのコンテンツを生成してしまう。
        if (!SwitchActiveTarget(target, subtarget))
        {
            return false;
        }

        // Dedicated servers do not consume client Addressables. Building them
        // here also changes client-side cache files and invalidates freshness.
        if (subtarget == StandaloneBuildSubtarget.Player && !BuildAddressablesContent())
        {
            return false;
        }

        if (splitPerScene)
        {
            foreach (var scene in scenes)
            {
                var sceneName = Path.GetFileNameWithoutExtension(scene);
                var location = Path.Combine(outputFolder, sceneName, executableName);
                if (!Build($"{label} - {sceneName}", new[] { scene }, location, subtarget, settings, target))
                {
                    return false;
                }
            }

            return true;
        }

        return Build(label, scenes, Path.Combine(outputFolder, executableName), subtarget, settings, target);
    }

    private static bool Build(
        string label,
        string[] scenes,
        string locationPathName,
        StandaloneBuildSubtarget subtarget,
        BuildSettings settings,
        BuildTarget target = BuildTarget.StandaloneWindows64)
    {
        if (!SaveAssetsIfNeeded())
        {
            return false;
        }

        if (!SwitchActiveTarget(target, subtarget))
        {
            return false;
        }

        if (!PrepareOutput(locationPathName, settings.CleanBeforeBuild))
        {
            return false;
        }

        var buildOptions = settings.DevelopmentBuild ? BuildOptions.Development : BuildOptions.None;
        var options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = locationPathName,
            target = target,
            subtarget = (int)subtarget,
            options = buildOptions
        };

        Debug.Log($"Building {label}: {Path.GetFullPath(locationPathName)}");
        var report = BuildPipeline.BuildPlayer(options);
        var summary = report.summary;

        if (summary.result == BuildResult.Succeeded)
        {
            Debug.Log($"{label} build succeeded: {summary.totalSize / 1024 / 1024} MB, {summary.totalTime}");
            return true;
        }

        Debug.LogError($"{label} build failed: {summary.result}");
        ShowDialogOrLogError("Build Failed", $"{label} build failed: {summary.result}");
        return false;
    }

    /// <summary>
    /// BuildPlayer を呼ぶ前にアクティブビルドターゲットを切り替える。
    ///
    /// Addressables のコンテンツビルドは BuildPlayer の前処理として走り、出力先を
    /// 「その時点のアクティブビルドターゲット」で決める。切り替えを BuildPlayer 任せにすると、
    /// 例えば Linux サーバービルドに StandaloneWindows64 向けカタログが同梱され、
    /// 実行時に bundle を解決できず（Invalid path in AssetBundleProvider）プレハブ読み込みが失敗する。
    /// </summary>
    /// <param name="target">ビルド対象のプラットフォーム。</param>
    /// <param name="subtarget">Player / Server の区別。</param>
    /// <returns>切り替え済みで直ちにビルドできる場合は <c>true</c>。再コンパイル待ちが必要な場合は <c>false</c>。</returns>
    private static bool SwitchActiveTarget(BuildTarget target, StandaloneBuildSubtarget subtarget)
    {
        if (EditorUserBuildSettings.activeBuildTarget != target)
        {
            if (Application.isBatchMode)
            {
                // Unity 6 は batchmode 中のターゲット切替をサポートしない。
                // 起動時の -buildTarget で指定しないと、Addressables と Player が別ターゲットになる。
                Debug.LogError(
                    $"Batch build target mismatch: active target is {EditorUserBuildSettings.activeBuildTarget}, " +
                    $"but {target} is required. Start Unity with -buildTarget {target}.");
                return false;
            }

            var group = BuildPipeline.GetBuildTargetGroup(target);
            if (!EditorUserBuildSettings.SwitchActiveBuildTarget(group, target))
            {
                Debug.LogError($"Failed to switch active build target to {target}.");
                ShowDialogOrLogError("Build Failed", $"ビルドターゲットを {target} へ切り替えられませんでした。");
                return false;
            }

            // ターゲット変更後のスクリプト再コンパイルは次の Editor update で行われる。
            // 同じ呼出し内で続けると旧 define のままビルドするため、GUI では再実行する。
            ShowDialogOrLogError(
                "ビルドを再実行してください",
                $"ビルドターゲットを {target} へ変更しました。Unity の再コンパイル完了後、もう一度ビルドを実行してください。");
            Debug.LogWarning(
                $"Build target changed to {target}. Wait for Unity to finish recompiling, then run the build again.");
            return false;
        }

        // 起動時の -standaloneBuildSubtarget はランチャーの責務。ここではBuildPlayer直前の値だけ設定する。
        EditorUserBuildSettings.standaloneBuildSubtarget = subtarget;
        return true;
    }

    private static bool BuildAddressablesContent()
    {
        if (!LinkXmlGenerator.Generate())
        {
            return false;
        }

        AddressableAssetSettings.BuildPlayerContent(out var result);
        if (string.IsNullOrEmpty(result.Error))
        {
            return true;
        }

        Debug.LogError($"Addressables build failed: {result.Error}");
        ShowDialogOrLogError("Addressables Build Failed", result.Error);
        return false;
    }

    private static string[] FindScenes(string folder)
    {
        if (!AssetDatabase.IsValidFolder(folder))
        {
            return Array.Empty<string>();
        }

        return AssetDatabase.FindAssets("t:Scene", new[] { folder })
            .Select(AssetDatabase.GUIDToAssetPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool ValidateScenes(string label, string[] scenes)
    {
        if (scenes.Length == 0)
        {
            ShowDialogOrLogError("Sceneがありません", $"{label} の Scene が選択されていません。");
            return false;
        }

        var missingScenes = scenes.Where(scene => !File.Exists(scene)).ToArray();
        if (missingScenes.Length == 0)
        {
            return true;
        }

        ShowDialogOrLogError(
            "Sceneが見つかりません",
            $"{label} に存在しない Scene があります。\n\n{string.Join("\n", missingScenes)}");
        return false;
    }

    private static bool SaveAssetsIfNeeded()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            ShowDialogOrLogError("ビルドできません", "Play Mode の切り替え中はビルドできません。");
            return false;
        }

        AssetDatabase.SaveAssets();
        return true;
    }
    private static bool PrepareOutput(string locationPathName, bool cleanBeforeBuild)
    {
        var directory = Path.GetDirectoryName(locationPathName);
        if (string.IsNullOrEmpty(directory))
        {
            return true;
        }

        try
        {
            if (cleanBeforeBuild && Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }

            Directory.CreateDirectory(directory);
            return true;
        }
        catch (UnauthorizedAccessException exception)
        {
            ShowOutputPrepareError(directory, exception);
            return false;
        }
        catch (IOException exception)
        {
            ShowOutputPrepareError(directory, exception);
            return false;
        }
    }

    private static void ShowOutputPrepareError(string directory, Exception exception)
    {
        Debug.LogError($"Failed to prepare build output: {directory}\n{exception}");
        ShowDialogOrLogError("Build output is in use", $"Cannot clean the build output folder.\n\nClose the running server or any app using files in:\n{directory}\n\n{exception.Message}");
    }

    private static void ShowDialogOrLogError(string title, string message)
    {
        if (Application.isBatchMode)
        {
            Debug.LogError($"{title}: {message}");
            return;
        }

        EditorUtility.DisplayDialog(title, message, "OK");
    }

    private static void RevealOutputRoot(BuildSettings settings)
    {
        var fullPath = Path.GetFullPath(settings.OutputRoot);
        Directory.CreateDirectory(fullPath);
        EditorUtility.RevealInFinder(fullPath);
    }

    private static void PingAsset(string path)
    {
        var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path);
        if (asset != null)
        {
            EditorGUIUtility.PingObject(asset);
        }
    }

    private void BrowseOutputRoot()
    {
        var initialPath = Directory.Exists(outputRoot) ? Path.GetFullPath(outputRoot) : Directory.GetCurrentDirectory();
        var selectedPath = EditorUtility.OpenFolderPanel("出力先フォルダ", initialPath, string.Empty);
        if (string.IsNullOrEmpty(selectedPath))
        {
            return;
        }

        outputRoot = MakeRelativeToProject(selectedPath);
    }

    private void LoadSettings()
    {
        var settings = BuildSettings.Load();
        outputRoot = settings.OutputRoot;
        developmentBuild = settings.DevelopmentBuild;
        cleanBeforeBuild = settings.CleanBeforeBuild;
        selectedTarget = settings.SelectedTarget;
        if (!Enum.IsDefined(typeof(BuildTargetKind), selectedTarget))
        {
            selectedTarget = BuildTargetKind.Client;
        }

        var data = BuildSettingsStore.Load();
        clientScenes.CopyFromStore(data.clientScenes);
        serverScenes.CopyFromStore(data.serverScenes);
        streamedClientScenes.Clear();
        streamedClientScenes.AddRange(data.streamedClientScenes);

        if (clientScenes.Paths.Count == 0)
        {
            clientScenes.Set(FindScenes(ClientSceneFolder));
        }

        if (serverScenes.Paths.Count == 0)
        {
            serverScenes.Set(FindScenes(ServerSceneFolder));
        }
    }

    private void SaveSettings()
    {
        // 行の削除やクリアで一覧から消えたシーンの分割指定は、メモリ上からも除く（再追加で復活させない）。
        var kept = PruneStreamedScenes(streamedClientScenes, clientScenes.Paths);
        streamedClientScenes.Clear();
        streamedClientScenes.AddRange(kept);

        BuildSettingsStore.Save(new BuildSettingsStore.Data
        {
            outputRoot = string.IsNullOrWhiteSpace(outputRoot) ? DefaultOutputRoot : outputRoot,
            developmentBuild = developmentBuild,
            cleanBeforeBuild = cleanBeforeBuild,
            selectedTarget = (int)selectedTarget,
            clientScenes = clientScenes.ToStore(),
            serverScenes = serverScenes.ToStore(),
            // 一覧にないシーンの指定は残さない。
            streamedClientScenes = streamedClientScenes
        });
    }

    private static string MakeRelativeToProject(string path)
    {
        var projectRoot = Directory.GetCurrentDirectory();
        var projectUri = new Uri(projectRoot.EndsWith(Path.DirectorySeparatorChar.ToString())
            ? projectRoot
            : projectRoot + Path.DirectorySeparatorChar);
        var pathUri = new Uri(path);

        if (!projectUri.IsBaseOf(pathUri))
        {
            return path;
        }

        return Uri.UnescapeDataString(projectUri.MakeRelativeUri(pathUri).ToString())
            .Replace('\\', '/')
            .Replace(Path.DirectorySeparatorChar, '/');
    }

    private enum BuildTargetKind
    {
        Client,
        Server
    }

    private enum SceneListAction
    {
        None,
        MoveUp,
        MoveDown,
        Remove
    }

    [Serializable]
    // Editor テストから有効/無効の解決規則を直接検証するため internal。
    // 可視性は Assets/Editor/AssemblyInfo.cs の InternalsVisibleTo で Seamless.Editor.Tests へだけ開く。
    internal sealed class SceneList
    {
        [SerializeField] private List<string> paths = new();
        [SerializeField] private List<bool> enabled = new();

        public List<string> Paths => paths;

        public IEnumerable<string> EnabledPaths()
        {
            Normalize();
            for (var index = 0; index < paths.Count; index++)
            {
                if (enabled[index])
                {
                    yield return paths[index];
                }
            }
        }

        public void Add(string path)
        {
            Normalize();
            if (string.IsNullOrWhiteSpace(path) || paths.Contains(path))
            {
                return;
            }

            paths.Add(path);
            enabled.Add(true);
        }

        public bool IsEnabled(int index)
        {
            Normalize();
            return enabled[index];
        }

        public void SetEnabled(int index, bool value)
        {
            Normalize();
            enabled[index] = value;
        }

        public void SetAllEnabled(bool value)
        {
            Normalize();
            for (var index = 0; index < enabled.Count; index++)
            {
                enabled[index] = value;
            }
        }

        public void RemoveAt(int index)
        {
            Normalize();
            paths.RemoveAt(index);
            enabled.RemoveAt(index);
        }

        public void Move(int oldIndex, int newIndex)
        {
            Normalize();
            var path = paths[oldIndex];
            var isEnabled = enabled[oldIndex];
            paths.RemoveAt(oldIndex);
            enabled.RemoveAt(oldIndex);
            paths.Insert(newIndex, path);
            enabled.Insert(newIndex, isEnabled);
        }

        public void Set(IEnumerable<string> newPaths)
        {
            Clear();
            foreach (var path in newPaths)
            {
                Add(path);
            }
        }

        public void CopyFrom(SceneList source)
        {
            Clear();
            source.Normalize();
            for (var index = 0; index < source.paths.Count; index++)
            {
                paths.Add(source.paths[index]);
                enabled.Add(source.enabled[index]);
            }
        }

        public void Clear()
        {
            paths.Clear();
            enabled.Clear();
        }

        public BuildSettingsStore.SceneListData ToStore()
        {
            Normalize();
            return new BuildSettingsStore.SceneListData
            {
                paths = new List<string>(paths),
                enabled = new List<bool>(enabled)
            };
        }

        public void CopyFromStore(BuildSettingsStore.SceneListData data)
        {
            Clear();
            data ??= new BuildSettingsStore.SceneListData();
            data.Normalize();
            paths.AddRange(data.paths);
            enabled.AddRange(data.enabled);
            Normalize();
        }

        private void Normalize()
        {
            if (paths == null)
            {
                paths = new List<string>();
            }

            if (enabled == null)
            {
                enabled = new List<bool>();
            }

            while (enabled.Count < paths.Count)
            {
                enabled.Add(true);
            }

            while (enabled.Count > paths.Count)
            {
                enabled.RemoveAt(enabled.Count - 1);
            }
        }

        public static SceneList FromStore(BuildSettingsStore.SceneListData data)
        {
            var sceneList = new SceneList();
            sceneList.CopyFromStore(data);
            return sceneList;
        }
    }

    private readonly struct BuildSettings
    {
        public BuildSettings(
            string outputRoot,
            bool developmentBuild,
            bool cleanBeforeBuild,
            BuildTargetKind selectedTarget)
        {
            OutputRoot = string.IsNullOrWhiteSpace(outputRoot) ? DefaultOutputRoot : outputRoot;
            DevelopmentBuild = developmentBuild;
            CleanBeforeBuild = cleanBeforeBuild;
            SelectedTarget = selectedTarget;
        }

        public string OutputRoot { get; }
        public bool DevelopmentBuild { get; }
        public bool CleanBeforeBuild { get; }
        public BuildTargetKind SelectedTarget { get; }

        public static BuildSettings Load()
        {
            return FromStore(BuildSettingsStore.Load());
        }

        public static BuildSettings FromStore(BuildSettingsStore.Data data)
        {
            data ??= BuildSettingsStore.CreateDefault();
            data.Normalize();
            return new BuildSettings(
                data.outputRoot,
                data.developmentBuild,
                data.cleanBeforeBuild,
                (BuildTargetKind)data.selectedTarget);
        }
    }
}
#endif
