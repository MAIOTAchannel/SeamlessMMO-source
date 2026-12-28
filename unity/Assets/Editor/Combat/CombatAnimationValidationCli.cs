using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetworkPackets.Combat;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 実行時の PlayerActionAnimationPresenter を手動時間で駆動し、戦闘アニメーションの見た目と時刻を記録します。
/// </summary>
public static class CombatAnimationValidationCli
{
    private const string AvatarPrefabPath = "Assets/_Shared/ThirdParty/UnityChanSSU/Prefabs/UnityChanSSU_DynCol.prefab";
    private const string LocomotionControllerPath = "Assets/_Shared/ThirdParty/UnityChanSSU/Animations/UnityChanLocomotion.controller";
    private const int FrameRate = 30;
    private const int Width = 1280;
    private const int Height = 720;
    private const float DeltaSeconds = 1f / FrameRate;
    private static readonly int SpeedHash = Animator.StringToHash("Speed");
    private static readonly int GroundedHash = Animator.StringToHash("Grounded");
    private static readonly int VerticalSpeedHash = Animator.StringToHash("VerticalSpeed");

    [MenuItem("SeamlessMMO/Combat/Render Runtime Animation Validation")]
    public static void RenderRuntimeAnimationValidation()
    {
        // Unity は -quit 時に Temp を清掃するため、検証成果はプロジェクト直下の永続先へ出力する。
        string outputRoot = Path.Combine(ProjectRoot, "OutputCombatAnimationValidation");
        Directory.CreateDirectory(outputRoot);
        var report = new ValidationManifest
        {
            Render = new RenderReport
            {
                FrameRate = FrameRate,
                Width = Width,
                Height = Height,
                RootMotionApplied = false,
                Presenter = nameof(PlayerActionAnimationPresenter),
                ControllerAssetPath = LocomotionControllerPath,
                AvatarPrefabAssetPath = AvatarPrefabPath,
                WeaponAttachment = "RightHand localRotation=identity",
            },
        };

        foreach (ScenarioDefinition scenario in BuildScenarios())
            report.Scenarios.Add(RenderScenario(outputRoot, scenario));

        string manifest = JsonUtility.ToJson(report, true);
        File.WriteAllText(Path.Combine(outputRoot, "manifest.json"), manifest);
        Debug.Log($"[CombatAnimationValidation] Rendered {report.Scenarios.Count} runtime scenarios.");
    }

    private static ScenarioReport RenderScenario(string outputRoot, ScenarioDefinition definition)
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        string frameDirectory = Path.Combine(outputRoot, "frames", definition.Id);
        Directory.CreateDirectory(frameDirectory);
        DeletePriorFrames(frameDirectory);

        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarPrefabPath);
        RuntimeAnimatorController controller = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(LocomotionControllerPath);
        if (prefab == null || controller == null)
            throw new InvalidOperationException("UnityChan prefab or locomotion controller could not be loaded.");

        GameObject entity = new($"ValidationEntity_{definition.Id}");
        GameObject visual = PrefabUtility.InstantiatePrefab(prefab) as GameObject;
        if (visual == null)
            throw new InvalidOperationException("UnityChan prefab could not be instantiated.");
        visual.name = "Visual";
        visual.transform.SetParent(entity.transform, false);
        Animator animator = visual.GetComponentInChildren<Animator>(true);
        if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
            throw new InvalidOperationException("UnityChan Humanoid animator could not be found.");
        animator.runtimeAnimatorController = controller;
        animator.applyRootMotion = false;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        animator.Rebind();
        animator.Update(0f);
        SkinnedMeshRenderer[] skin = visual.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        if (skin.Length == 0)
            throw new InvalidOperationException("UnityChan has no SkinnedMeshRenderer.");
        foreach (SkinnedMeshRenderer renderer in skin)
        {
            renderer.enabled = true;
            renderer.forceMatrixRecalculationPerRender = true;
        }

        PlayerActionAnimationPresenter presenter = entity.AddComponent<PlayerActionAnimationPresenter>();
        // EditModeの AddComponent では OnEnable が自動実行されないため、実行時と同じgraphを明示初期化する。
        presenter.Initialize();
        if (!presenter.isActiveAndEnabled)
            throw new InvalidOperationException("PlayerActionAnimationPresenter was not enabled.");

        try
        {
            using var renderer = new ValidationRenderer(visual);
            Transform swordTip = FindRequiredTransform(visual.transform, "SwordTrail");
            TrailRenderer swordTrail = swordTip.GetComponent<TrailRenderer>();
            if (swordTrail == null)
                throw new InvalidOperationException("Runtime sword trail could not be found.");
            var result = new ScenarioReport
            {
                Id = definition.Id,
                Label = definition.Label,
                DurationSeconds = definition.DurationSeconds,
                AnimatorAvatar = animator.avatar.name,
                Skin = new SkinReport
                {
                    RendererCount = skin.Length,
                    AllEnabled = skin.All(item => item.enabled),
                    ForceMatrixRecalculationPerRender = skin.All(item => item.forceMatrixRecalculationPerRender),
                },
            };
            var strikes = new List<PendingStrike>();
            PendingStrike activeStrike = null;
            float previousActionClock = 0f;
            Vector3 previousSwordTip = swordTip.position;
            var trailHistory = new List<TimedSwordTip>();
            float minimumFootY = float.MaxValue;
            float maximumFootY = float.MinValue;
            int actionIndex = 0;
            int frameCount = Mathf.CeilToInt(definition.DurationSeconds * FrameRate) + 1;
            for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
            {
                float time = frameIndex * DeltaSeconds;
                float delta = frameIndex == 0 ? 0f : DeltaSeconds;
                ApplyMovement(definition, entity.transform, visual.transform, animator, presenter, time, delta);
                presenter.AdvanceAnimation(delta);

                float actionClockBeforeInput = presenter.ActionElapsedSeconds;
                Vector3 swordTipBeforeInput = swordTip.position;
                if (activeStrike != null && !activeStrike.Report.ReachedImpact && !activeStrike.Report.Cancelled &&
                    previousActionClock < CombatAnimationTiming.AttackImpactSeconds &&
                    actionClockBeforeInput >= CombatAnimationTiming.AttackImpactSeconds)
                {
                    activeStrike.Report.ReachedImpact = true;
                    activeStrike.Report.ObservedFrameTimeSeconds = time;
                    activeStrike.Report.ActionClockSeconds = actionClockBeforeInput;
                    activeStrike.Report.SwordTipPreviousPosition = previousSwordTip;
                    activeStrike.Report.SwordTipPosition = swordTipBeforeInput;
                    activeStrike.Report.SwordTipFrameDisplacement = Vector3.Distance(previousSwordTip, swordTipBeforeInput);
                }

                while (actionIndex < definition.Actions.Length && definition.Actions[actionIndex].TimeSeconds <= time + 0.00001f)
                {
                    ActionEvent action = definition.Actions[actionIndex++];
                    if (activeStrike != null && !activeStrike.Report.ReachedImpact && !activeStrike.Report.Cancelled)
                    {
                        activeStrike.Report.Cancelled = true;
                        activeStrike.Report.CancellationReason = action.StopForDeath ? "StopForDeath" : action.Kind.ToString();
                    }
                    if (action.StopForDeath)
                    {
                        presenter.StopForDeath();
                        activeStrike = null;
                    }
                    else
                    {
                        presenter.Play(action.Kind, action.Direction);
                        if (action.Kind == CombatActionKind.Attack)
                        {
                            activeStrike = new PendingStrike(action.TimeSeconds, action.TimeSeconds + CombatAnimationTiming.AttackImpactSeconds);
                            strikes.Add(activeStrike);
                            result.Strikes.Add(activeStrike.Report);
                        }
                        else
                        {
                            activeStrike = null;
                        }
                    }
                    // Play はgraphの接続だけを更新するため、時刻を進めず当フレームの描画へ反映する。
                    presenter.AdvanceAnimation(0f);
                    previousActionClock = presenter.ActionElapsedSeconds;
                    previousSwordTip = swordTip.position;
                }
                if (presenter.TryGetActionFacing(out Quaternion actionFacing))
                    visual.transform.rotation = actionFacing;
                UpdateManualTrail(swordTrail, trailHistory, time, swordTip.position);

                FrameReport frame = BuildFrameReport(frameIndex, time, entity.transform, visual.transform, animator, presenter, swordTip, renderer);
                ValidateSwordFraming(frame, definition.Id);
                result.Frames.Add(frame);
                minimumFootY = Mathf.Min(minimumFootY, frame.LeftFootY, frame.RightFootY);
                maximumFootY = Mathf.Max(maximumFootY, frame.LeftFootY, frame.RightFootY);
                string frameName = $"frame_{frameIndex:D4}.png";
                renderer.WriteFrame(Path.Combine(frameDirectory, frameName));
                previousActionClock = presenter.ActionElapsedSeconds;
                previousSwordTip = swordTip.position;
            }

            foreach (PendingStrike strike in strikes)
            {
                if (!strike.Report.ReachedImpact && !strike.Report.Cancelled)
                    throw new InvalidOperationException($"Strike at {strike.ExpectedStrikeSeconds:F3}s did not pass through the runtime action clock.");
            }
            result.MinimumFootY = minimumFootY;
            result.MaximumFootY = maximumFootY;
            return result;
        }
        finally
        {
            presenter.ReleaseAnimation();
            UnityEngine.Object.DestroyImmediate(entity);
        }
    }

    private static void ApplyMovement(
        ScenarioDefinition definition,
        Transform entity,
        Transform visual,
        Animator animator,
        PlayerActionAnimationPresenter presenter,
        float time,
        float deltaSeconds)
    {
        float speed = definition.MoveSpeed;
        animator.SetFloat(SpeedHash, speed);
        animator.SetBool(GroundedHash, true);
        animator.SetFloat(VerticalSpeedHash, 0f);
        if (speed <= 0f)
            return;
        entity.position += Vector3.forward * speed * deltaSeconds;
        if (!presenter.TryGetActionFacing(out _))
            visual.rotation = Quaternion.LookRotation(Vector3.forward, Vector3.up);
    }

    private static FrameReport BuildFrameReport(
        int index,
        float time,
        Transform entity,
        Transform visual,
        Animator animator,
        PlayerActionAnimationPresenter presenter,
        Transform swordTip,
        ValidationRenderer renderer)
    {
        var report = new FrameReport
        {
            Index = index,
            TimeSeconds = time,
            RootPosition = entity.position,
            RootRotation = entity.rotation,
            VisualPosition = visual.position,
            VisualRotation = visual.rotation,
            AnimatorSpeed = animator.GetFloat(SpeedHash),
            AnimatorGrounded = animator.GetBool(GroundedHash),
            AnimatorVerticalSpeed = animator.GetFloat(VerticalSpeedHash),
            ActionPlaying = presenter.IsPlayingAction,
            ClipClockSeconds = presenter.ActionElapsedSeconds,
            SwordTipPosition = swordTip.position,
            SwordTipViewport = renderer.WorldToViewportPoint(swordTip.position),
            SwordTrailEmitting = swordTip.GetComponent<TrailRenderer>().emitting,
            SwordTrailVertexCount = swordTip.GetComponent<TrailRenderer>().positionCount,
            LeftFootY = GetBoneY(animator, HumanBodyBones.LeftFoot),
            RightFootY = GetBoneY(animator, HumanBodyBones.RightFoot),
            LowestSkinY = MeasureLowestSkinY(animator.gameObject),
            HeadY = GetBoneY(animator, HumanBodyBones.Head),
            DeathActive = presenter.IsPlayingDeath,
        };
        foreach (HumanBodyBones bone in Enum.GetValues(typeof(HumanBodyBones)))
        {
            if (bone == HumanBodyBones.LastBone)
                continue;
            Transform transform = animator.GetBoneTransform(bone);
            if (transform == null)
                continue;
            report.HumanBones.Add(new HumanBoneFrame
            {
                Name = bone.ToString(),
                PositionRelativeToVisualRoot = visual.InverseTransformPoint(transform.position),
                RotationRelativeToVisualRoot = Quaternion.Inverse(visual.rotation) * transform.rotation,
            });
        }
        return report;
    }

    private static float MeasureLowestSkinY(GameObject visual)
    {
        float lowest = float.PositiveInfinity;
        Mesh mesh = new();
        try
        {
            foreach (SkinnedMeshRenderer skin in visual.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                skin.BakeMesh(mesh);
                foreach (Vector3 vertex in mesh.vertices)
                    lowest = Mathf.Min(lowest, skin.transform.TransformPoint(vertex).y);
                mesh.Clear();
            }
        }
        finally { UnityEngine.Object.DestroyImmediate(mesh); }
        return lowest;
    }

    private static float GetBoneY(Animator animator, HumanBodyBones bone)
    {
        Transform transform = animator.GetBoneTransform(bone);
        if (transform == null)
            throw new InvalidOperationException($"Required foot bone was not found: {bone}");
        return transform.position.y;
    }

    private static void UpdateManualTrail(
        TrailRenderer trail,
        List<TimedSwordTip> history,
        float time,
        Vector3 swordTipPosition)
    {
        if (!trail.emitting)
        {
            history.Clear();
            trail.Clear();
            return;
        }
        history.Add(new TimedSwordTip(time, swordTipPosition));
        float oldestAllowedTime = time - trail.time;
        history.RemoveAll(sample => sample.TimeSeconds < oldestAllowedTime);
        trail.Clear();
        if (history.Count >= 2)
            trail.AddPositions(history.Select(sample => sample.Position).ToArray());
    }

    private static ScenarioDefinition[] BuildScenarios() => new[]
    {
        new ScenarioDefinition(
            "single",
            "単発攻撃",
            1.45f,
            0f,
            new[] { new ActionEvent(0f, CombatActionKind.Attack, Vector3.forward) }),
        new ScenarioDefinition(
            "rapid",
            "0.3秒連打",
            1.95f,
            0f,
            new[]
            {
                new ActionEvent(0f, CombatActionKind.Attack, Vector3.forward),
                new ActionEvent(0.30f, CombatActionKind.Attack, Vector3.forward),
                new ActionEvent(0.60f, CombatActionKind.Attack, Vector3.forward),
            }),
        new ScenarioDefinition(
            "movement",
            "前進中の攻撃と復帰",
            2.00f,
            2.5f,
            new[] { new ActionEvent(0.10f, CombatActionKind.Attack, Vector3.forward) }),
        new ScenarioDefinition(
            "dodge_switch",
            "攻撃から回避へ切替",
            1.20f,
            0f,
            new[]
            {
                new ActionEvent(0f, CombatActionKind.Attack, Vector3.forward),
                new ActionEvent(0.15f, CombatActionKind.Dodge, Vector3.right),
            }),
        new ScenarioDefinition(
            "death_stop",
            "死亡後の倒れ姿勢保持",
            3.50f,
            0f,
            new[]
            {
                new ActionEvent(0f, CombatActionKind.Attack, Vector3.forward),
                new ActionEvent(0.15f, stopForDeath: true),
            }),
    };

    private static Transform FindRequiredTransform(Transform root, string name)
    {
        Transform result = root.GetComponentsInChildren<Transform>(true).SingleOrDefault(item => item.name == name);
        if (result == null)
            throw new InvalidOperationException($"Required runtime transform was not found: {name}");
        return result;
    }

    private static void ValidateSwordFraming(FrameReport frame, string scenarioId)
    {
        const float safeEdge = 0.01f;
        Vector3 point = frame.SwordTipViewport;
        if (point.z <= 0f || point.x < safeEdge || point.x > 1f - safeEdge || point.y < safeEdge || point.y > 1f - safeEdge)
            throw new InvalidOperationException($"Sword is outside camera frame in {scenarioId} frame {frame.Index}: {point}");
    }

    private static void DeletePriorFrames(string directory)
    {
        foreach (string file in Directory.GetFiles(directory, "frame_*.png"))
            File.Delete(file);
    }

    private static string ProjectRoot => Directory.GetParent(Application.dataPath)?.FullName
        ?? throw new InvalidOperationException("Project root could not be resolved.");

    private readonly struct ScenarioDefinition
    {
        public ScenarioDefinition(string id, string label, float durationSeconds, float moveSpeed, ActionEvent[] actions)
        {
            Id = id;
            Label = label;
            DurationSeconds = durationSeconds;
            MoveSpeed = moveSpeed;
            Actions = actions;
        }

        public string Id { get; }
        public string Label { get; }
        public float DurationSeconds { get; }
        public float MoveSpeed { get; }
        public ActionEvent[] Actions { get; }
    }

    private readonly struct ActionEvent
    {
        public ActionEvent(float timeSeconds, CombatActionKind kind = default, Vector3 direction = default, bool stopForDeath = false)
        {
            TimeSeconds = timeSeconds;
            Kind = kind;
            Direction = direction;
            StopForDeath = stopForDeath;
        }

        public float TimeSeconds { get; }
        public CombatActionKind Kind { get; }
        public Vector3 Direction { get; }
        public bool StopForDeath { get; }
    }

    private sealed class PendingStrike
    {
        public PendingStrike(float triggerSeconds, float expectedStrikeSeconds)
        {
            TriggerSeconds = triggerSeconds;
            ExpectedStrikeSeconds = expectedStrikeSeconds;
            Report = new StrikeReport
            {
                TriggerSeconds = triggerSeconds,
                ExpectedStrikeSeconds = expectedStrikeSeconds,
            };
        }

        public float TriggerSeconds { get; }
        public float ExpectedStrikeSeconds { get; }
        public StrikeReport Report { get; }
    }

    private readonly struct TimedSwordTip
    {
        public TimedSwordTip(float timeSeconds, Vector3 position)
        {
            TimeSeconds = timeSeconds;
            Position = position;
        }

        public float TimeSeconds { get; }
        public Vector3 Position { get; }
    }

    [Serializable]
    private sealed class ValidationManifest
    {
        public RenderReport Render;
        public List<ScenarioReport> Scenarios = new();
    }

    [Serializable]
    private sealed class RenderReport
    {
        public int FrameRate;
        public int Width;
        public int Height;
        public bool RootMotionApplied;
        public string Presenter;
        public string ControllerAssetPath;
        public string AvatarPrefabAssetPath;
        public string WeaponAttachment;
    }

    [Serializable]
    private sealed class ScenarioReport
    {
        public string Id;
        public string Label;
        public float DurationSeconds;
        public string AnimatorAvatar;
        public SkinReport Skin;
        public float MinimumFootY;
        public float MaximumFootY;
        public List<StrikeReport> Strikes = new();
        public List<FrameReport> Frames = new();
    }

    [Serializable]
    private sealed class SkinReport
    {
        public int RendererCount;
        public bool AllEnabled;
        public bool ForceMatrixRecalculationPerRender;
    }

    [Serializable]
    private sealed class StrikeReport
    {
        public float TriggerSeconds;
        public float ExpectedStrikeSeconds;
        public bool ReachedImpact;
        public bool Cancelled;
        public string CancellationReason;
        public float ObservedFrameTimeSeconds;
        public float ActionClockSeconds;
        public Vector3 SwordTipPreviousPosition;
        public Vector3 SwordTipPosition;
        public float SwordTipFrameDisplacement;
    }

    [Serializable]
    private sealed class FrameReport
    {
        public int Index;
        public float TimeSeconds;
        public Vector3 RootPosition;
        public Quaternion RootRotation;
        public Vector3 VisualPosition;
        public Quaternion VisualRotation;
        public float AnimatorSpeed;
        public bool AnimatorGrounded;
        public float AnimatorVerticalSpeed;
        public bool ActionPlaying;
        public float ClipClockSeconds;
        public Vector3 SwordTipPosition;
        public Vector3 SwordTipViewport;
        public bool SwordTrailEmitting;
        public int SwordTrailVertexCount;
        public float LeftFootY;
        public float RightFootY;
        public float LowestSkinY;
        public float HeadY;
        public bool DeathActive;
        public List<HumanBoneFrame> HumanBones = new();
    }

    [Serializable]
    private sealed class HumanBoneFrame
    {
        public string Name;
        public Vector3 PositionRelativeToVisualRoot;
        public Quaternion RotationRelativeToVisualRoot;
    }

    private sealed class ValidationRenderer : IDisposable
    {
        private readonly Camera _camera;
        private readonly RenderTexture _target;
        private readonly Texture2D _readback;
        private readonly List<UnityEngine.Object> _owned = new();

        public ValidationRenderer(GameObject visual)
        {
            Bounds bounds = GetBounds(visual);
            float extent = Mathf.Max(bounds.extents.y, 0.9f);
            Vector3 target = bounds.center + Vector3.up * (extent * 0.20f);
            GameObject cameraObject = CreateObject("CombatValidationCamera");
            _camera = cameraObject.AddComponent<Camera>();
            _camera.transform.position = target + new Vector3(0f, extent * 0.08f, -Mathf.Max(extent * 3.9f, 6.5f));
            _camera.transform.LookAt(target);
            _camera.fieldOfView = 30f;
            _camera.nearClipPlane = 0.01f;
            _camera.farClipPlane = 100f;
            _camera.clearFlags = CameraClearFlags.SolidColor;
            _camera.backgroundColor = new Color(0.36f, 0.36f, 0.36f, 1f);
            _camera.allowHDR = false;
            _camera.allowMSAA = false;
            _target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            _target.Create();
            if (!_target.IsCreated())
                throw new InvalidOperationException("Combat validation RenderTexture could not be created. Do not run this renderer with -nographics.");
            _camera.targetTexture = _target;
            _readback = new Texture2D(Width, Height, TextureFormat.RGB24, false, false);
            _owned.Add(_target);
            _owned.Add(_readback);

            GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "CombatValidationFloor";
            // SkinnedMeshRenderer の culling bounds は実足元より大きいため、entity 接地点の直下へ床を置く。
            floor.transform.position = new Vector3(bounds.center.x, -0.01f, bounds.center.z);
            floor.transform.localScale = new Vector3(4f, 1f, 4f);
            Material floorMaterial = new(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard")) { color = new Color(0.42f, 0.48f, 0.56f) };
            floor.GetComponent<Renderer>().sharedMaterial = floorMaterial;
            _owned.Add(floorMaterial);
            _owned.Add(floor);
            CreateDirectionalLight("CombatValidationKey", new Vector3(45f, -30f, 0f), 1.1f);
            CreateDirectionalLight("CombatValidationFill", new Vector3(35f, 145f, 0f), 0.45f);
        }

        public Vector3 WorldToViewportPoint(Vector3 point) => _camera.WorldToViewportPoint(point);

        public void WriteFrame(string filePath)
        {
            RenderTexture previous = RenderTexture.active;
            try
            {
                _camera.Render();
                RenderTexture.active = _target;
                _readback.ReadPixels(new Rect(0f, 0f, Width, Height), 0, 0);
                _readback.Apply(false, false);
                File.WriteAllBytes(filePath, _readback.EncodeToPNG());
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        public void Dispose()
        {
            foreach (UnityEngine.Object item in _owned)
                if (item != null) UnityEngine.Object.DestroyImmediate(item);
        }

        private GameObject CreateObject(string name)
        {
            var value = new GameObject(name);
            _owned.Add(value);
            return value;
        }

        private void CreateDirectionalLight(string name, Vector3 rotation, float intensity)
        {
            GameObject lightObject = CreateObject(name);
            lightObject.transform.rotation = Quaternion.Euler(rotation);
            Light light = lightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = intensity;
            light.shadows = LightShadows.Soft;
        }

        private static Bounds GetBounds(GameObject target)
        {
            Renderer[] renderers = target.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0)
                throw new InvalidOperationException("Validation avatar has no renderers.");
            Bounds bounds = renderers[0].bounds;
            foreach (Renderer renderer in renderers.Skip(1))
                bounds.Encapsulate(renderer.bounds);
            return bounds;
        }
    }
}
