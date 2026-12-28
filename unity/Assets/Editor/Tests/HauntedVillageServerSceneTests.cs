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
public class HauntedVillageServerSceneTests
{
    private const string SourceScenePath = "Assets/Hivemind/HauntedVillage/HDRP (Default)/Scenes/LV_HauntedVillage.unity";
    private const string ServerScenePath = "Assets/_Server/Scenes/HauntedVillage.unity";
    // 変換元シーンの内容を固定するハッシュ。Hivemind パッケージを更新したときだけ、
    // 更新内容を確認したうえでこの値を差し替えること（docs/system-gap-analysis.md 4.3）。
    private const string SourceSceneSha256 = "6A5672828D6B6294E1F44E2C674E5DAAFAF6193684B5FDF8B49A578B4EFE1325";
    private static readonly Vector3 SpawnPosition = new(62.96f, 4.47f, -159.491f);

    [Test]
    public void SourceScene_RemainsTheUnmodifiedHauntedVillageAsset()
    {
        Assert.That(File.Exists(SourceScenePath), Is.True);
        Assert.That(ComputeSha256(SourceScenePath), Is.EqualTo(SourceSceneSha256),
            "変換元のHaunted Villageシーンは絶対に変更してはならない。");
    }

    [Test]
    public void ServerScene_HasOnlyAuthoritativeComponentsAndConfiguredSpawn()
    {
        Assert.That(File.Exists(ServerScenePath), Is.True, "Haunted Villageのサーバーシーンが生成されていない。");
        Scene scene = EditorSceneManager.OpenScene(ServerScenePath, OpenSceneMode.Additive);
        try
        {
            Assert.That(FindComponents<Server>(scene), Has.Count.EqualTo(1));
            Assert.That(FindComponents<NetworkSendQueue>(scene), Has.Count.EqualTo(1));
            Assert.That(FindComponents<ZoneManagerRegistrar>(scene), Has.Count.EqualTo(1));
            Assert.That(FindComponents<GatewayConnector>(scene), Has.Count.EqualTo(1));
            ServerMovementSystem movement = FindComponents<ServerMovementSystem>(scene).Single();

            ZoneManagerRegistrar registrar = FindComponents<ZoneManagerRegistrar>(scene).Single();
            GatewayConnector gateway = FindComponents<GatewayConnector>(scene).Single();
            PlayerSpawnPoint spawn = FindComponents<PlayerSpawnPoint>(scene).Single();
            Assert.That(registrar.ZoneName, Is.EqualTo("HauntedVillage"));
            Assert.That(spawn.Position, Is.EqualTo(SpawnPosition));
            Assert.That(movement.SpawnPointForEditor, Is.SameAs(spawn));
            Assert.That(ReadVector3(gateway, "playerRespawnPosition"), Is.EqualTo(SpawnPosition));

            List<Collider> colliders = FindComponents<Collider>(scene);
            Assert.That(colliders.Count, Is.GreaterThan(100),
                "村全体の衝突形状が変換時に欠落している。");
            Assert.That(colliders.OfType<MeshCollider>().All(collider => collider.sharedMesh != null), Is.True,
                "参照先Meshを失ったMeshColliderを残さない。");
            Assert.That(colliders.OfType<TerrainCollider>().All(collider => collider.terrainData != null), Is.True,
                "参照先TerrainDataを失ったTerrainColliderを残さない。");
            Assert.That(FindComponents<Camera>(scene), Is.Empty);
            Assert.That(FindComponents<Light>(scene), Is.Empty);
            Assert.That(FindComponents<Renderer>(scene), Is.Empty);
            Assert.That(FindComponents<AudioSource>(scene), Is.Empty);
            Assert.That(FindComponents<AudioListener>(scene), Is.Empty);
            Assert.That(FindComponents<Canvas>(scene), Is.Empty);
            Assert.That(FindComponents<Terrain>(scene), Is.Empty);
            Assert.That(FindComponents<Component>(scene).Count(component => component == null), Is.Zero,
                "Missing Scriptを残さない。");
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

    private static Vector3 ReadVector3(Object target, string propertyName)
    {
        var serialized = new SerializedObject(target);
        return serialized.FindProperty(propertyName).vector3Value;
    }

    private static string ComputeSha256(string path)
    {
        using SHA256 hash = SHA256.Create();
        using FileStream stream = File.OpenRead(path);
        return string.Concat(hash.ComputeHash(stream).Select(value => value.ToString("X2")));
    }
}
