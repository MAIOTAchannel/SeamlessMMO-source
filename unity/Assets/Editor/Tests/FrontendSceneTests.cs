using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

[TestFixture]
public class FrontendSceneTests
{
    [Test]
    public void BuildSettings_StartWithDedicatedStartAndLoginScenes()
    {
        EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
        Assert.That(scenes.Length, Is.GreaterThanOrEqualTo(3));
        Assert.That(scenes[0].path, Is.EqualTo(FrontendSceneGenerator.StartScenePath));
        Assert.That(scenes[1].path, Is.EqualTo(FrontendSceneGenerator.LoginScenePath));
        Assert.That(scenes[0].enabled, Is.True);
        Assert.That(scenes[1].enabled, Is.True);
    }

    [Test]
    public void EnsureBuildSettings_PreservesGameplaySelectionAndIsIdempotent()
    {
        EditorBuildSettingsScene[] original = EditorBuildSettings.scenes;
        try
        {
            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene("Assets/_Client/Scenes/DebugScene.unity", false),
                new EditorBuildSettingsScene(FrontendSceneGenerator.LoginScenePath, false),
                new EditorBuildSettingsScene("Assets/_Client/Scenes/Grassland.unity", true),
            };
            FrontendSceneGenerator.EnsureBuildSettings();
            FrontendSceneGenerator.EnsureBuildSettings();
            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            Assert.That(scenes.Select(scene => scene.path), Is.EqualTo(new[]
            {
                FrontendSceneGenerator.StartScenePath, FrontendSceneGenerator.LoginScenePath,
                "Assets/_Client/Scenes/DebugScene.unity", "Assets/_Client/Scenes/Grassland.unity",
            }));
            Assert.That(scenes.Select(scene => scene.enabled), Is.EqualTo(new[] { true, true, false, true }));
        }
        finally
        {
            EditorBuildSettings.scenes = original;
        }
    }

    [Test]
    public void BuildSettings_FirstGameplaySceneContainsClient()
    {
        EditorBuildSettingsScene gameplay = EditorBuildSettings.scenes
            .First(scene => scene.enabled &&
                !FrontendSceneFlow.IsFrontendScene(System.IO.Path.GetFileNameWithoutExtension(scene.path)));

        Scene scene = EditorSceneManager.OpenScene(gameplay.path, OpenSceneMode.Additive);
        try
        {
            Client client = scene.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<Client>(includeInactive: true))
                .FirstOrDefault();
            Assert.That(client, Is.Not.Null, $"ゲームシーンにClientがありません: {gameplay.path}");
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }

    [TestCase(FrontendSceneGenerator.StartScenePath, FrostFrontendPresenter.PresentationMode.StartScene)]
    [TestCase(FrontendSceneGenerator.LoginScenePath, FrostFrontendPresenter.PresentationMode.LoginScene)]
    public void DedicatedScene_ContainsPresenterWithExpectedMode(string path, FrostFrontendPresenter.PresentationMode expectedMode)
    {
        Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
        try
        {
            FrostFrontendPresenter presenter = scene.GetRootGameObjects()
                .Select(root => root.GetComponent<FrostFrontendPresenter>())
                .FirstOrDefault(value => value != null);
            Assert.That(presenter, Is.Not.Null);

            var serialized = new SerializedObject(presenter);
            Assert.That(serialized.FindProperty("_mode").enumValueIndex, Is.EqualTo((int)expectedMode));
            Assert.That(presenter.gameObject.name, Is.EqualTo(FrontendSceneGenerator.FrostFrontendName));
            Assert.That(presenter.gameObject.activeSelf, Is.True);
            Assert.That(presenter.Mode, Is.EqualTo(expectedMode));
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }
}
