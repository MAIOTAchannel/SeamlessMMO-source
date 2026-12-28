using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// BuildPlayer前のターゲット検証が、AddressablesとPlayerのターゲット不一致を防ぐことを確認する。
/// </summary>
[TestFixture]
public class BuildTargetPreflightTests
{
    private static readonly MethodInfo SwitchActiveTargetMethod = typeof(BuildScript).GetMethod(
        "SwitchActiveTarget",
        BindingFlags.NonPublic | BindingFlags.Static);

    [Test]
    public void BatchModeRejectsMismatchedTargetWithoutChangingBuildSettings()
    {
        if (!Application.isBatchMode)
        {
            Assert.Ignore("Batchmodeでのみ、Unityのactive target不一致経路を検証します。");
        }

        BuildTarget activeTarget = EditorUserBuildSettings.activeBuildTarget;
        BuildTarget requestedTarget = activeTarget == BuildTarget.StandaloneWindows64
            ? BuildTarget.StandaloneLinux64
            : BuildTarget.StandaloneWindows64;
        StandaloneBuildSubtarget originalSubtarget = EditorUserBuildSettings.standaloneBuildSubtarget;

        LogAssert.Expect(
            LogType.Error,
            $"Batch build target mismatch: active target is {activeTarget}, but {requestedTarget} is required. " +
            $"Start Unity with -buildTarget {requestedTarget}.");

        try
        {
            bool result = InvokeSwitchActiveTarget(requestedTarget, StandaloneBuildSubtarget.Server);

            Assert.That(result, Is.False);
            Assert.That(EditorUserBuildSettings.activeBuildTarget, Is.EqualTo(activeTarget));
            Assert.That(EditorUserBuildSettings.standaloneBuildSubtarget, Is.EqualTo(originalSubtarget));
        }
        finally
        {
            // このテストは不一致時には変更しないが、失敗時もEditorの設定を汚さない。
            EditorUserBuildSettings.standaloneBuildSubtarget = originalSubtarget;
        }
    }

    [Test]
    public void MatchingTargetSucceedsAndSetsRequestedSubtarget()
    {
        BuildTarget activeTarget = EditorUserBuildSettings.activeBuildTarget;
        StandaloneBuildSubtarget originalSubtarget = EditorUserBuildSettings.standaloneBuildSubtarget;

        try
        {
            bool result = InvokeSwitchActiveTarget(activeTarget, StandaloneBuildSubtarget.Player);

            Assert.That(result, Is.True);
            Assert.That(EditorUserBuildSettings.activeBuildTarget, Is.EqualTo(activeTarget));
            Assert.That(EditorUserBuildSettings.standaloneBuildSubtarget, Is.EqualTo(StandaloneBuildSubtarget.Player));
        }
        finally
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = originalSubtarget;
        }
    }

    private static bool InvokeSwitchActiveTarget(BuildTarget target, StandaloneBuildSubtarget subtarget)
    {
        Assert.That(SwitchActiveTargetMethod, Is.Not.Null, "BuildScript.SwitchActiveTarget が見つかりません。");
        return (bool)SwitchActiveTargetMethod.Invoke(null, new object[] { target, subtarget });
    }
}
