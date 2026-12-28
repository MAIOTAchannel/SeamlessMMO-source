#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Seamless.Admin;
using UnityEditor;
using UnityEngine;

public static class AdminWorldBuildCli
{
    [Serializable]
    public sealed class ArtifactManifest
    {
        public string WorldId;
        public long Revision;
        public string WorldSha256;
        public string[] Executables;
    }

    public static void Build()
    {
        try
        {
            BuildFromFile(Argument("-adminWorld"), Argument("-adminBuildOutput"), Argument("-adminBuildPhase"));
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }
        catch (Exception exception)
        {
            Debug.LogError("Admin world build failed: " + exception.Message);
            if (Application.isBatchMode) EditorApplication.Exit(1);
            else throw;
        }
    }

    public static void BuildFromFile(string worldPath, string outputRoot, string phase)
    {
        if (phase != "client" && phase != "server") throw new ArgumentException("Unknown build phase.");
        byte[] worldBytes = File.ReadAllBytes(worldPath);
        if (worldBytes.Length > 4 * 1024 * 1024) throw new InvalidDataException("World file exceeds 4 MiB.");
        string json = new UTF8Encoding(false, true).GetString(worldBytes);
        AdminWorldDocumentDto world = JsonUtility.FromJson<AdminWorldDocumentDto>(json);
        if (!AdminContractValidation.IsWorldDocument(world, out string validationError))
            throw new InvalidDataException(validationError);
        ValidateWorldScenes(world);
        string root = Path.GetFullPath(outputRoot);
        string repository = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
        if (!root.StartsWith(Path.Combine(repository, "outputs") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Admin build output must be inside repository outputs/.");
        for (DirectoryInfo ancestor = new DirectoryInfo(root); ancestor != null; ancestor = ancestor.Parent)
            if (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Admin build output must not pass through directory links.");
        Directory.CreateDirectory(root);

        string stagedPath = Path.Combine(Application.streamingAssetsPath, "AdminWorld", "world.json");
        string stagedDirectory = Path.GetDirectoryName(stagedPath);
        bool streamingDirectoryExisted = Directory.Exists(Application.streamingAssetsPath);
        bool stagedDirectoryExisted = Directory.Exists(stagedDirectory);
        bool streamingMetaExisted = File.Exists(Application.streamingAssetsPath + ".meta");
        bool stagedMetaExisted = File.Exists(stagedDirectory + ".meta");
        bool existed = File.Exists(stagedPath);
        byte[] previous = existed ? File.ReadAllBytes(stagedPath) : null;
        bool metaExisted = File.Exists(stagedPath + ".meta");
        Directory.CreateDirectory(Path.GetDirectoryName(stagedPath));
        try
        {
            File.WriteAllBytes(stagedPath, worldBytes);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            bool server = phase == "server";
            bool linux = EditorUserBuildSettings.activeBuildTarget == BuildTarget.StandaloneLinux64;
            string[] executables;
            if (server)
            {
                executables = new string[world.ZoneSpecifications.Length];
                for (int index = 0; index < world.ZoneSpecifications.Length; index++)
                {
                    AdminWorldZoneSpecificationDto zone = world.ZoneSpecifications[index];
                    string zoneRoot = Path.Combine(root, "Server", zone.ZoneName);
                    if (!BuildScript.BuildAdminWorld(new[] { zone.ServerScene }, zoneRoot, true, linux))
                        throw new InvalidOperationException("Dedicated server build failed for " + zone.ZoneName);
                    executables[index] = "Server/" + zone.ZoneName + (linux ? "/MmoServer.x86_64" : "/MmoServer.exe");
                    VerifyEmbeddedWorld(Path.Combine(zoneRoot, "MmoServer_Data", "StreamingAssets", "AdminWorld", "world.json"), worldBytes);
                }
            }
            else
            {
                string clientRoot = Path.Combine(root, "Client");
                using var contentScenes = new AdminClientContentBuildScope(world.ZoneSpecifications.Select(zone => zone.ClientScene));
                if (!BuildScript.BuildAdminWorld(contentScenes.BuildScenes, clientRoot, false, false))
                    throw new InvalidOperationException("Client build failed.");
                executables = new[] { "Client/MmoClient.exe" };
                VerifyEmbeddedWorld(Path.Combine(clientRoot, "MmoClient_Data", "StreamingAssets", "AdminWorld", "world.json"), worldBytes);
            }
            foreach (string executable in executables)
                if (!File.Exists(Path.Combine(root, executable))) throw new FileNotFoundException("Build executable is missing.");
            using var sha = SHA256.Create();
            var manifest = new ArtifactManifest
            {
                WorldId = world.WorldId, Revision = world.Revision,
                WorldSha256 = BitConverter.ToString(sha.ComputeHash(worldBytes)).Replace("-", "").ToLowerInvariant(),
                Executables = executables,
            };
            File.WriteAllText(Path.Combine(root, phase + "-manifest.json"), JsonUtility.ToJson(manifest, true), new UTF8Encoding(false));
        }
        finally
        {
            // ビルド入力を開発中のワールドとして残さず、元のファイルをバイト単位で戻す。
            if (existed) File.WriteAllBytes(stagedPath, previous);
            else File.Delete(stagedPath);
            if (!metaExisted && File.Exists(stagedPath + ".meta")) File.Delete(stagedPath + ".meta");
            RemoveNewEmptyDirectory(stagedDirectory, stagedDirectoryExisted, stagedMetaExisted);
            RemoveNewEmptyDirectory(Application.streamingAssetsPath, streamingDirectoryExisted, streamingMetaExisted);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }
    }

    public static void ValidateWorldScenes(AdminWorldDocumentDto world)
    {
        if (world == null || world.SchemaVersion != 1 || world.Revision < 1 || !SafeIdentifier(world.WorldId) ||
            world.ZoneSpecifications == null || world.ZoneSpecifications.Length == 0 || world.ZoneSpecifications.Length > 64)
            throw new InvalidDataException("A saved world with valid zone specifications is required.");
        var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AdminWorldZoneSpecificationDto zone in world.ZoneSpecifications)
        {
            if (zone == null || !SafeIdentifier(zone.ZoneName) || !names.Add(zone.ZoneName))
                throw new InvalidDataException("Invalid or duplicate zone name.");
            ValidateScene(zone.ClientScene, "Assets/_Client/Scenes/");
            ValidateScene(zone.ServerScene, "Assets/_Server/Scenes/");
        }
    }

    private static void ValidateScene(string scene, string prefix)
    {
        if (string.IsNullOrWhiteSpace(scene) || !scene.StartsWith(prefix, StringComparison.Ordinal) ||
            !scene.EndsWith(".unity", StringComparison.Ordinal) || scene.Contains("..") || scene.Contains('\\') ||
            AssetDatabase.LoadAssetAtPath<SceneAsset>(scene) == null)
            throw new InvalidDataException("Scene is not a registered project scene: " + scene);
    }

    private static bool SafeIdentifier(string value)
    {
        return !string.IsNullOrEmpty(value) && value.Length <= 80 && char.IsLetterOrDigit(value[0]) &&
               value.All(character => character <= 127 && (char.IsLetterOrDigit(character) || character == '_' || character == '-'));
    }

    private static void VerifyEmbeddedWorld(string file, byte[] expected)
    {
        if (!File.Exists(file) || !File.ReadAllBytes(file).SequenceEqual(expected))
            throw new InvalidDataException("Built artifact does not contain the requested world revision.");
    }

    private static void RemoveNewEmptyDirectory(string directory, bool existed, bool metaExisted)
    {
        if (existed || !Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any()) return;
        Directory.Delete(directory, false);
        if (!metaExisted && File.Exists(directory + ".meta")) File.Delete(directory + ".meta");
    }

    private static string Argument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], name, StringComparison.Ordinal)) return args[index + 1];
        throw new ArgumentException("Missing build argument " + name);
    }
}
#endif
