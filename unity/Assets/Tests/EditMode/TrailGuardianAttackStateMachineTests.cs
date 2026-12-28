using NUnit.Framework;
using UnityEngine;

public sealed class TrailGuardianAttackStateMachineTests
{
    [Test]
    public void ControlledClock_WindupReleaseRecoveryCooldownAndWhiffFollowGuardianContract()
    {
        var state = new TrailGuardianAttackStateMachine();

        Assert.True(state.TryStart(0f, 1.2f, out float releaseAt));
        Assert.That(releaseAt, Is.EqualTo(1.2f).Within(0.0001f));
        // windup 中は release（従って damage）できない。
        Assert.False(state.TryRelease(1.199f, 2.3f, 1f));
        Assert.True(state.TryRelease(1.2f, 2.3f, 1f));
        Assert.False(state.TryRelease(1.2f, 2.3f, 1f), "同じ windup は一度だけ release する。");

        // release 後 1 秒は移動・旋回・次攻撃を許可しない recovery。
        Assert.True(state.IsRecovering(2.199f));
        Assert.False(state.TryStart(2.199f, 1.2f, out _));
        Assert.False(state.IsRecovering(2.2f));
        // cooldown は release 基準 2.3 秒、start-to-start は 1.2 + 2.3 = 3.5 秒。
        Assert.False(state.TryStart(3.499f, 1.2f, out _));
        Assert.True(state.TryStart(3.5f, 1.2f, out _));

        // windup 中に range/arc から外れた target は固定原点判定で空振りになる。
        Assert.False(GuardianTelegraphTimeline.IsWithinFixedArc(
            Vector3.zero, Vector3.forward, new Vector3(0f, 0f, 2.61f), 2.6f, 50f));
    }
}
