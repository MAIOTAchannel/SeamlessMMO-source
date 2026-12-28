using NUnit.Framework;
using UnityEngine;

public class PlayerMeleeWindupTests
{
    private GameObject _attacker;
    private PlayerMeleeWindup _windup;

    [SetUp]
    public void SetUp()
    {
        _attacker = new GameObject("WindupAttacker");
        _windup = new PlayerMeleeWindup();
    }

    [TearDown]
    public void TearDown() => Object.DestroyImmediate(_attacker);

    [Test]
    public void HitWaitsForSwingAndIsConsumedExactlyOnce()
    {
        int hits = 0;
        _windup.Schedule(1, _attacker, Vector3.forward, 10f);
        _windup.Advance(10.24f, (_, _) => true, (_, _, _) => hits++);
        Assert.AreEqual(0, hits);
        _windup.Advance(10.25f, (_, _) => true, (_, _, direction) =>
        {
            Assert.AreEqual(Vector3.forward, direction);
            hits++;
        });
        _windup.Advance(20f, (_, _) => true, (_, _, _) => hits++);
        Assert.AreEqual(1, hits);
    }

    [Test]
    public void MinimumCooldownAllowsEveryAcceptedSwingToHit()
    {
        int hits = 0;
        for (int index = 0; index < 5; index++)
        {
            float now = index * CombatAnimationTiming.AttackCooldownSeconds;
            _windup.Schedule(1, _attacker, Vector3.forward, now);
            _windup.Advance(now + CombatAnimationTiming.AttackImpactSeconds, (_, _) => true, (_, _, _) => hits++);
        }
        Assert.AreEqual(5, hits);
    }

    [Test]
    public void DelayedServerFrameDoesNotOverwritePreviousAcceptedSwing()
    {
        int hits = 0;
        _windup.Schedule(1, _attacker, Vector3.forward, 0f);
        _windup.Schedule(1, _attacker, Vector3.forward, 0.3f);
        _windup.Advance(0.3f, (_, _) => true, (_, _, _) => hits++);
        Assert.AreEqual(1, hits);
        _windup.Advance(0.56f, (_, _) => true, (_, _, _) => hits++);
        Assert.AreEqual(2, hits);
    }

    [Test]
    public void DodgeOrDeathCancellationPreventsDamage()
    {
        _windup.Schedule(1, _attacker, Vector3.forward, 0f);
        _windup.Cancel(1);
        _windup.Advance(1f, (_, _) => true, (_, _, _) => Assert.Fail("Cancelled swing dealt damage."));
    }

    [Test]
    public void AttackerIsRevalidatedAtImpactAndExpiredSwingDoesNotRetry()
    {
        int validations = 0;
        _windup.Schedule(1, _attacker, Vector3.forward, 0f);
        _windup.Advance(1f, (id, obj) =>
        {
            Assert.AreEqual(1, id);
            Assert.AreSame(_attacker, obj);
            validations++;
            return false;
        }, (_, _, _) => Assert.Fail("Invalid attacker dealt damage."));
        _windup.Advance(2f, (_, _) => true, (_, _, _) => Assert.Fail("Expired swing retried."));
        Assert.AreEqual(1, validations);
    }

    [Test]
    public void DestroyedAttackerNeverInvokesDamage()
    {
        _windup.Schedule(1, _attacker, Vector3.forward, 0f);
        Object.DestroyImmediate(_attacker);
        _windup.Advance(1f, (_, _) => true, (_, _, _) => Assert.Fail("Destroyed attacker dealt damage."));
    }

    [Test]
    public void DisableClearDropsAllPendingSwings()
    {
        _windup.Schedule(1, _attacker, Vector3.forward, 0f);
        _windup.Schedule(2, _attacker, Vector3.right, 0f);
        _windup.Clear();
        _windup.Advance(1f, (_, _) => true, (_, _, _) => Assert.Fail("Cleared swing dealt damage."));
    }
}
