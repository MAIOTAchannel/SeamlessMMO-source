using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

/// <summary>配布元の回避・死亡を、人型の高さを姿勢に残したクリップとして取り込む。</summary>
public static class GroundedCombatMotionBuilder
{
    private const string Original = "Assets/_Shared/ThirdParty/Quaternius/ActionAnimations/Resources/QuaterniusActionAnimations/BaseCharacter.fbx";
    public const string Source = "Assets/_Shared/ThirdParty/Quaternius/ActionAnimations/Resources/QuaterniusActionAnimations/GroundedMotionSource.fbx";

    public static void Build()
    {
        if (!File.Exists(Source) && !AssetDatabase.CopyAsset(Original, Source))
            throw new InvalidOperationException("Could not copy the existing licensed motion source.");
        var importer = (ModelImporter)AssetImporter.GetAtPath(Source);
        importer.animationType = ModelImporterAnimationType.Human;
        importer.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
        importer.humanDescription = ((ModelImporter)AssetImporter.GetAtPath(Original)).humanDescription;
        importer.motionNodeName = string.Empty;
        importer.materialImportMode = ModelImporterMaterialImportMode.None;
        var all = importer.defaultClipAnimations;
        var selected = all.Where(clip => clip.takeName.EndsWith("|Roll") || clip.takeName.EndsWith("|Death")).ToArray();
        if (selected.Length != 2)
            throw new InvalidOperationException("Expected source Roll and Death takes: " + string.Join(",", all.Select(c => c.takeName)));
        foreach (var clip in selected)
        {
            clip.name = clip.takeName.EndsWith("|Roll") ? "GroundedRoll" : "Death";
            clip.loopTime = false;
            clip.lockRootHeightY = true;
            clip.keepOriginalPositionY = false;
            clip.heightFromFeet = true;
            clip.lockRootRotation = true;
            clip.keepOriginalOrientation = true;
            clip.lockRootPositionXZ = false;
            clip.keepOriginalPositionXZ = true;
        }
        importer.clipAnimations = selected;
        importer.SaveAndReimport();
        Directory.CreateDirectory("OutputCombatMotionFix");
        File.WriteAllText("OutputCombatMotionFix/import.txt", string.Join("\n", AssetDatabase.LoadAllAssetsAtPath(Source).OfType<AnimationClip>().Select(c => $"{c.name}: length={c.length:F4}, human={c.isHumanMotion}")));
        Debug.Log("Grounded combat motions imported.");
    }

    /// <summary>転倒・前転の姿勢を変えず、使用アバターの表面が接地する高さだけをクリップへ焼く。</summary>
    public static void BuildGroundedClips()
    {
        Build();
        GameObject actor = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(
            "Assets/_Shared/ThirdParty/UnityChanSSU/Prefabs/UnityChanSSU_DynCol.prefab"));
        try
        {
            Animator animator = actor.GetComponentInChildren<Animator>();
            animator.runtimeAnimatorController = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(
                "Assets/_Shared/ThirdParty/UnityChanSSU/Animations/UnityChanLocomotion.controller");
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            foreach (AnimationClip source in AssetDatabase.LoadAllAssetsAtPath(Source).OfType<AnimationClip>()
                .Where(c => c.name == "GroundedRoll" || c.name == "Death"))
            {
                animator.Rebind();
                animator.Update(0f);
                AnimationClip clip = UnityEngine.Object.Instantiate(source);
                clip.name = source.name;
                var binding = EditorCurveBinding.FloatCurve(string.Empty, typeof(Animator), "RootT.y");
                AnimationCurve original = AnimationUtility.GetEditorCurve(clip, binding);
                if (original == null) throw new InvalidOperationException("Humanoid RootT.y is missing.");
                var graph = PlayableGraph.Create("GroundContactBake");
                Mesh mesh = new();
                try
                {
                    graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                    var playable = AnimationClipPlayable.Create(graph, clip);
                    playable.SetApplyFootIK(false);
                    playable.SetSpeed(0);
                    var locomotion = AnimatorControllerPlayable.Create(graph, animator.runtimeAnimatorController);
                    locomotion.SetBool("Grounded", true);
                    var layers = AnimationLayerMixerPlayable.Create(graph, 2);
                    graph.Connect(locomotion, 0, layers, 0);
                    graph.Connect(playable, 0, layers, 1);
                    layers.SetInputWeight(0, 1f);
                    layers.SetInputWeight(1, 1f);
                    AnimationPlayableOutput.Create(graph, "GroundContact", animator).SetSourcePlayable(layers);
                    graph.Play();
                    int samples = Mathf.CeilToInt(clip.length * 120f);
                    var keys = new Keyframe[samples + 1];
                    for (int i = 0; i <= samples; i++)
                    {
                        float time = clip.length * i / samples;
                        playable.SetTime(time);
                        graph.Evaluate(0f);
                        float lowest = float.PositiveInfinity;
                        foreach (var skin in actor.GetComponentsInChildren<SkinnedMeshRenderer>())
                        {
                            skin.BakeMesh(mesh);
                            foreach (var vertex in mesh.vertices)
                                lowest = Mathf.Min(lowest, skin.transform.TransformPoint(vertex).y);
                            mesh.Clear();
                        }
                        keys[i] = new Keyframe(time, original.Evaluate(time) - lowest / animator.humanScale);
                    }
                    var corrected = new AnimationCurve(keys);
                    for (int i = 0; i < keys.Length; i++)
                    {
                        AnimationUtility.SetKeyLeftTangentMode(corrected, i, AnimationUtility.TangentMode.Linear);
                        AnimationUtility.SetKeyRightTangentMode(corrected, i, AnimationUtility.TangentMode.Linear);
                    }
                    AnimationUtility.SetEditorCurve(clip, binding, corrected);
                }
                finally { graph.Destroy(); UnityEngine.Object.DestroyImmediate(mesh); }
                string path = System.IO.Path.GetDirectoryName(Source).Replace('\\', '/') + "/" + clip.name + ".anim";
                AnimationClip existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                if (existing == null) AssetDatabase.CreateAsset(clip, path);
                else { EditorUtility.CopySerialized(clip, existing); UnityEngine.Object.DestroyImmediate(clip); }
            }
            AssetDatabase.SaveAssets();
        }
        finally { UnityEngine.Object.DestroyImmediate(actor); }
    }
}
