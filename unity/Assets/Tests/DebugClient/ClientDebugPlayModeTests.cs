using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

public sealed class ClientDebugPlayModeTests
{
#if UNITY_EDITOR
    [UnityTest]
    public IEnumerator OfflineStartFromTitle_SpawnsAboveGround()
    {
        var originalSettings = InputSystem.settings;
        var testSettings = Object.Instantiate(originalSettings);
        testSettings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
        testSettings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
        InputSystem.settings = testSettings;
        var keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();
        try
        {
            var previous = Object.FindFirstObjectByType<OfflineDebugPlayerBootstrap>();
            if (previous != null) Object.Destroy(previous.gameObject);
            yield return null;
            yield return UnityEditor.SceneManagement.EditorSceneManager.LoadSceneAsyncInPlayMode(
                "Assets/_Client/Scenes/StartScene.unity",
                new UnityEngine.SceneManagement.LoadSceneParameters(UnityEngine.SceneManagement.LoadSceneMode.Single));
            var host = new GameObject("OfflineBootstrapRegression");
            Object.DontDestroyOnLoad(host);
            host.AddComponent<OfflineDebugPlayerBootstrap>();
            yield return new WaitForSecondsRealtime(3f);
            yield return Press(keyboard, Key.F8);
            float deadline = Time.realtimeSinceStartup + 20f;
            OfflineDebugPlayerController player = null;
            while (player == null && Time.realtimeSinceStartup < deadline)
            {
                player = Object.FindFirstObjectByType<OfflineDebugPlayerController>();
                yield return null;
            }
            Assert.That(player, Is.Not.Null, "F8 request must survive the title-to-game scene transition.");
            yield return new WaitForSecondsRealtime(4f);
            var movement = player.GetComponent<PlayerMovement>();
            Assert.That(movement.IsGrounded, Is.True, $"Offline player is falling at {player.transform.position}.");
            Vector3 settled = player.transform.position;
            yield return new WaitForSecondsRealtime(2f);
            Assert.That(player.transform.position.y, Is.EqualTo(settled.y).Within(0.1f));
            TestContext.WriteLine($"Offline F8 grounded at {settled}, remained stable for 2 seconds.");

            // Exercise the real F7 route against the loaded StarterTown and the baked server snapshot.
            var boundary = Object.FindFirstObjectByType<ClientDebugBoundaryView>();
            Assert.That(boundary, Is.Not.Null);
            var camera = Camera.main;
            Assert.That(camera, Is.Not.Null);
            var follow = camera.GetComponent<ThirdPersonCamera>();
            bool wasFollowing = follow != null && follow.enabled;
            Vector3 oldPosition = camera.transform.position;
            Quaternion oldRotation = camera.transform.rotation;
            try
            {
                if (follow != null) follow.enabled = false;
                camera.transform.position = new Vector3(-25f, settled.y + 5f, 20f);
                camera.transform.LookAt(new Vector3(-10f, settled.y + 7f, 33f));
                CaptureBoundaryCamera(camera, "off");
                yield return Press(keyboard, Key.F7);
                yield return new WaitForSecondsRealtime(0.6f);
                Assert.That(boundary.Visible, Is.True);
                var lines = boundary.GetComponentsInChildren<LineRenderer>();
                Assert.That(lines.Length, Is.EqualTo(20), "Ten directed StarterTown seams, each with outline and arrow.");
                Assert.That(boundary.Status, Does.Contain("10領域"));
                var catalog = UnityEditor.AssetDatabase.LoadAssetAtPath<ClientDebugBoundaryCatalog>(ClientDebugBoundaryCatalog.AssetPath);
                var expected = catalog.Boundaries.Where(b => b.ClientScene.EndsWith("StarterTown/StarterTown.unity")).ToArray();
                var outlines = lines.Where(l => l.positionCount == 16).ToArray();
                Assert.That(outlines.Length, Is.EqualTo(expected.Length));
                foreach (var seam in expected)
                    Assert.That(outlines.Any(l => Enumerable.Range(0, l.positionCount).All(i =>
                        seam.Corners.Any(p => Mathf.Abs(p.x - l.GetPosition(i).x) < 0.01f && Mathf.Abs(p.z - l.GetPosition(i).z) < 0.01f))), Is.True,
                        $"Missing authored seam {seam.ServerScene} -> {seam.TargetZone}");
                Assert.That(lines.All(l => l.sharedMaterial.shader.isSupported), Is.True);
                Assert.That(boundary.GetComponentsInChildren<Collider>(), Is.Empty);
                CaptureBoundaryCamera(camera, "on-west-side");
                camera.transform.position = new Vector3(-2f, settled.y + 5f, 20f);
                camera.transform.LookAt(new Vector3(-10f, settled.y + 7f, 33f));
                yield return new WaitForSecondsRealtime(0.6f);
                Assert.That(boundary.GetComponentsInChildren<LineRenderer>().Length, Is.EqualTo(20));
                CaptureBoundaryCamera(camera, "on-east-side");
                yield return Press(keyboard, Key.F7);
                Assert.That(boundary.Visible, Is.False);
                Assert.That(boundary.GetComponentsInChildren<LineRenderer>(), Is.Empty);
                CaptureBoundaryCamera(camera, "off-east-side");
            }
            finally
            {
                boundary.Visible = false;
                camera.transform.SetPositionAndRotation(oldPosition, oldRotation);
                if (follow != null) follow.enabled = wasFollowing;
            }
        }
        finally
        {
            InputSystem.RemoveDevice(keyboard);
            InputSystem.settings = originalSettings;
            Object.Destroy(testSettings);
            var bootstrap = Object.FindFirstObjectByType<OfflineDebugPlayerBootstrap>();
            if (bootstrap != null) Object.Destroy(bootstrap.gameObject);
        }
    }

    private static void CaptureBoundaryCamera(Camera camera, string name)
    {
        string folder = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "../../artifacts/debug-client/boundary-offline"));
        System.IO.Directory.CreateDirectory(folder);
        var target = new RenderTexture(1280, 720, 24);
        var pixels = new Texture2D(1280, 720, TextureFormat.RGB24, false);
        var oldTarget = camera.targetTexture;
        var oldActive = RenderTexture.active;
        try
        {
            camera.targetTexture = target;
            camera.Render();
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
            pixels.Apply();
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, name + ".png"), pixels.EncodeToPNG());
        }
        finally
        {
            camera.targetTexture = oldTarget;
            RenderTexture.active = oldActive;
            Object.Destroy(pixels);
            Object.Destroy(target);
        }
    }
#endif

    [UnityTest]
    public IEnumerator HotkeysTogglePanelsAndReleaseGameplayInput()
    {
        Assert.That(Application.isPlaying, Is.True, "Run this fixture in PlayMode.");
        FrostInputScope.ResetForTests();
        HudInputGate.ResetForTests();
        var originalSettings = InputSystem.settings;
        var testSettings = Object.Instantiate(originalSettings);
        testSettings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
        testSettings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
        InputSystem.settings = testSettings;
        var keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();
        var overlay = Object.FindFirstObjectByType<ClientDebugOverlay>();
        bool created = overlay == null;
        var frontendBlockingCount = typeof(FrostFrontendPresenter).GetField(
            "_blockingCount",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        int originalBlockingCount = (int)frontendBlockingCount.GetValue(null);
        if (created) overlay = new GameObject("DebugTestOverlay").AddComponent<ClientDebugOverlay>();
        try
        {
            yield return null;
            var root = overlay.GetComponent<UIDocument>().rootVisualElement;
            var logs = root.Q<VisualElement>(className: "debug-log");
            var stats = root.Q<VisualElement>(className: "debug-stats");
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
            yield return Press(keyboard, Key.F6);
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
            Assert.That(HudInputGate.IsModalOpen, Is.True);
            Assert.That(HudInputGate.WantsPointer, Is.True);
            Debug.Log("debug-client-smoke-visible");
            yield return new WaitForSecondsRealtime(0.35f);
            Assert.That(root.Q<Label>(className: "debug-log-text").text, Does.Contain("debug-client-smoke-visible"));
            yield return Press(keyboard, Key.F6);
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
            Assert.That(HudInputGate.IsModalOpen, Is.False);
            frontendBlockingCount.SetValue(null, 1);
            HudInputGate.IsComposingText = true;
            yield return Press(keyboard, Key.F6);
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex), "Frontend composing gate must not block diagnostics.");
            yield return Press(keyboard, Key.F6);
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
            Assert.That(HudInputGate.IsComposingText, Is.True, "Frontend input ownership must survive closing diagnostics.");
            yield return Press(keyboard, Key.F9);
            Assert.That(stats.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
            yield return Press(keyboard, Key.F9);
            yield return Press(keyboard, Key.F6);
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
            frontendBlockingCount.SetValue(null, 0);
            HudInputGate.IsModalOpen = false;
            HudInputGate.IsComposingText = false;
            yield return null;
            yield return null;
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.None), "Leaving the frontend closes diagnostics before gameplay resumes.");
            Assert.That(HudInputGate.IsModalOpen, Is.False);
            Assert.That(HudInputGate.IsComposingText, Is.False);
            Assert.That(HudInputGate.WantsPointer, Is.False);
            HudInputGate.IsComposingText = true;
            yield return Press(keyboard, Key.F6);
            Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.None), "Gameplay chat composition must still suppress opening diagnostics.");
            HudInputGate.IsComposingText = false;
            Assert.That(HudInputGate.IsComposingText, Is.False);
            Assert.That(HudInputGate.WantsPointer, Is.False);
            yield return Press(keyboard, Key.F7);
            Assert.That(overlay.GetComponent<ClientDebugBoundaryView>().Visible, Is.True);
            yield return Press(keyboard, Key.F7);
            Assert.That(overlay.GetComponent<ClientDebugBoundaryView>().Visible, Is.False);
            yield return Press(keyboard, Key.F9);
            Assert.That(stats.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
            yield return Press(keyboard, Key.F9);
            Assert.That(stats.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
            yield return Press(keyboard, Key.F6);
            overlay.enabled = false;
            Assert.That(HudInputGate.WantsPointer, Is.False);
            Assert.That(HudInputGate.IsModalOpen, Is.False);
            overlay.enabled = true;
            yield return null;
            Assert.That(HudInputGate.IsModalOpen, Is.True);
            yield return Press(keyboard, Key.F6);
            Assert.That(HudInputGate.IsModalOpen, Is.False);
            using (var otherWindow = new FrostInputScope("debug-test-existing-window"))
            {
                otherWindow.SetModalOpen(true);
                yield return Press(keyboard, Key.F6);
                Assert.That(logs.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex), "Diagnostics remain accessible over login/menu screens.");
                yield return Press(keyboard, Key.F6);
                Assert.That(HudInputGate.IsModalOpen, Is.True, "Closing diagnostics must preserve another window's input ownership.");
            }
            Assert.That(HudInputGate.IsModalOpen, Is.False);
        }
        finally
        {
            frontendBlockingCount.SetValue(null, originalBlockingCount);
            InputSystem.RemoveDevice(keyboard);
            InputSystem.settings = originalSettings;
            Object.Destroy(testSettings);
            if (created && overlay != null) Object.Destroy(overlay.gameObject);
            FrostInputScope.ResetForTests();
            HudInputGate.ResetForTests();
        }
    }

    private static IEnumerator Press(Keyboard keyboard, Key key)
    {
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(key));
        yield return null;
        yield return null;
        InputSystem.QueueStateEvent(keyboard, new KeyboardState());
        yield return null;
    }
}
