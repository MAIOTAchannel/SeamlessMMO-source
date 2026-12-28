using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[TestFixture]
public class HauntedVillageClientSceneTests
{
    private const string SourceScenePath = "Assets/Hivemind/HauntedVillage/HDRP (Default)/Scenes/LV_HauntedVillage.unity";
    private const string ClientScenePath = "Assets/_Client/Scenes/HauntedVillage.unity";
    // 変換元シーンの内容を固定するハッシュ。Hivemind パッケージを更新したときだけ、
    // 更新内容を確認したうえでこの値を差し替えること（docs/system-gap-analysis.md 4.3）。
    private const string SourceSceneSha256 = "6A5672828D6B6294E1F44E2C674E5DAAFAF6193684B5FDF8B49A578B4EFE1325";
    private static readonly Vector3 SpawnPosition = new(62.96f, 4.47f, -159.491f);

    [Test]
    public void SourceScene_RemainsUnmodified()
    {
        if (!File.Exists(SourceScenePath))
            Assert.Ignore("The optional Hivemind source package is not installed in this workspace.");

        Assert.That(ComputeSha256(SourceScenePath), Is.EqualTo(SourceSceneSha256));
    }

    [Test]
    public void ClientScene_ContainsVisualsAndClientRuntimeForHauntedVillage()
    {
        Assert.That(File.Exists(ClientScenePath), Is.True);
        Scene scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Additive);
        try
        {
            Client client = FindComponents<Client>(scene).Single();
            Assert.That(FindComponents<ClientMovementSystem>(scene), Has.Count.EqualTo(1));
            Assert.That(FindComponents<ClientEntitySystem>(scene), Has.Count.EqualTo(1));
            Assert.That(FindComponents<Server>(scene), Is.Empty);
            Assert.That(FindComponents<GatewayConnector>(scene), Is.Empty);

            Camera camera = FindComponents<Camera>(scene).Single();
            Assert.That(camera.CompareTag("MainCamera"), Is.True);
            Assert.That(camera.farClipPlane, Is.GreaterThanOrEqualTo(1000f));
            Assert.That(FindComponents<AudioListener>(scene), Has.Count.EqualTo(1));

            PlayerSpawnPoint spawn = FindComponents<PlayerSpawnPoint>(scene).Single();
            Assert.That(spawn.Position, Is.EqualTo(SpawnPosition));
            Assert.That(ReadString(client, "initialZoneName"), Is.EqualTo("HauntedVillage"));

            List<Renderer> renderers = FindComponents<Renderer>(scene);
            Assert.That(renderers.Count, Is.GreaterThan(100));
            List<Material> materials = renderers
                .SelectMany(renderer => renderer.sharedMaterials)
                .Where(material => material != null)
                .Distinct()
                .ToList();
            Assert.That(materials.Count, Is.GreaterThan(50));
            Assert.That(materials.Count(material => material.shader == null ||
                                                   material.shader.name == "Hidden/InternalErrorShader"), Is.Zero);
            Assert.That(materials.Count(material => material.mainTexture != null), Is.GreaterThan(10));
            Assert.That(FindComponents<Collider>(scene).Count, Is.GreaterThan(100));
            Assert.That(FindComponents<Terrain>(scene), Has.Count.EqualTo(1));
            Assert.That(FindComponents<Component>(scene).Count(component => component == null), Is.Zero);
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }

    private static List<T> FindComponents<T>(Scene scene) where T : Component
        => scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<T>(true))
            .ToList();

    private static string ReadString(Object target, string propertyName)
    {
        var serialized = new SerializedObject(target);
        return serialized.FindProperty(propertyName).stringValue;
    }

    private static string ComputeSha256(string path)
    {
        using SHA256 hash = SHA256.Create();
        using FileStream stream = File.OpenRead(path);
        return string.Concat(hash.ComputeHash(stream).Select(value => value.ToString("X2")));
    }
}
