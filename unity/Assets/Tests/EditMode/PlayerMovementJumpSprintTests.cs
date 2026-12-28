using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class PlayerMovementJumpSprintTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private GameObject _player;
    private PlayerMovement _movement;

    [SetUp]
    public void SetUp()
    {
        _player = new GameObject("PlayerMovementJumpSprintTests_Player");
        _player.AddComponent<CapsuleCollider>();
        _movement = _player.AddComponent<PlayerMovement>();
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(_player);
    }

    [Test]
    public void ShouldStartJump_WithinCoyoteTime_AcceptsJump()
    {
        SetPrivateField("isGrounded", true);
        Assert.IsFalse(InvokeShouldStartJump(false, 0.01f));

        SetPrivateField("isGrounded", false);

        Assert.IsTrue(InvokeShouldStartJump(true, 0.05f));
    }

    [Test]
    public void ShouldStartJump_BufferedBeforeLanding_AcceptsJumpOnLanding()
    {
        SetPrivateField("isGrounded", false);
        Assert.IsFalse(InvokeShouldStartJump(true, 0.01f));
        Assert.IsFalse(InvokeShouldStartJump(false, 0.05f));

        SetPrivateField("isGrounded", true);

        Assert.IsTrue(InvokeShouldStartJump(false, 0.01f));
    }

    [Test]
    public void ShouldStartJump_AfterBufferExpires_RejectsJumpOnLanding()
    {
        SetPrivateField("isGrounded", false);
        Assert.IsFalse(InvokeShouldStartJump(true, 0.01f));
        Assert.IsFalse(InvokeShouldStartJump(false, 0.13f));

        SetPrivateField("isGrounded", true);

        Assert.IsFalse(InvokeShouldStartJump(false, 0.01f));
    }

    [Test]
    public void ShouldStartJump_WithZeroBuffer_AcceptsImmediateGroundedJump()
    {
        SetPrivateField("jumpBufferTime", 0f);
        SetPrivateField("isGrounded", true);

        Assert.IsTrue(InvokeShouldStartJump(true, 0.01f));
    }

    [Test]
    public void ShouldStartJump_WithZeroCoyoteTime_AcceptsImmediateGroundedJump()
    {
        SetPrivateField("coyoteTime", 0f);
        SetPrivateField("isGrounded", true);

        Assert.IsTrue(InvokeShouldStartJump(true, 0.01f));
    }

    [Test]
    public void UpdateGrounded_WhileRising_DoesNotRegroundPlayer()
    {
        SetPrivateField("isGrounded", true);
        _movement.SetVelocity(Vector3.up);

        InvokePrivate("UpdateGrounded");

        Assert.IsFalse(_movement.IsGrounded);
    }

    [Test]
    public void UpdateVelocity_WhileSprinting_ReachesSprintSpeed()
    {
        SetPrivateField("isGrounded", false);

        MethodInfo method = typeof(PlayerMovement).GetMethod("UpdateVelocity", PrivateInstance);
        Assert.IsNotNull(method);
        method.Invoke(_movement, new object[] { Vector2.up, false, true, 0.25f });

        Vector2 horizontalVelocity = new Vector2(_movement.Velocity.x, _movement.Velocity.z);
        Assert.That(horizontalVelocity.magnitude, Is.EqualTo(10f).Within(0.001f));
    }

    private bool InvokeShouldStartJump(bool jump, float deltaTime)
    {
        MethodInfo method = typeof(PlayerMovement).GetMethod("ShouldStartJump", PrivateInstance);
        Assert.IsNotNull(method);
        return (bool)method.Invoke(_movement, new object[] { jump, deltaTime });
    }

    private void InvokePrivate(string methodName)
    {
        MethodInfo method = typeof(PlayerMovement).GetMethod(methodName, PrivateInstance);
        Assert.IsNotNull(method);
        method.Invoke(_movement, null);
    }

    private void SetPrivateField(string fieldName, object value)
    {
        FieldInfo field = typeof(PlayerMovement).GetField(fieldName, PrivateInstance);
        Assert.IsNotNull(field);
        field.SetValue(_movement, value);
    }
}
