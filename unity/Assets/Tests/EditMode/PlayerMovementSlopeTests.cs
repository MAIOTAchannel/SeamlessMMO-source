using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class PlayerMovementSlopeTests
{
    private GameObject _player;

    [TearDown]
    public void TearDown()
    {
        if (_player != null)
        {
            Object.DestroyImmediate(_player);
        }
    }

    [Test]
    public void UpdateVelocity_OnWalkableSlope_PreservesHorizontalInputHeading()
    {
        _player = new GameObject("PlayerMovementSlopeTests_Player");
        _player.AddComponent<CapsuleCollider>();
        PlayerMovement movement = _player.AddComponent<PlayerMovement>();
        Vector3 groundNormal = new Vector3(0.35f, 0.8f, 0.48f).normalized;
        Vector2 input = new Vector2(0.6f, 0.8f).normalized;

        SetPrivateField(movement, "isGrounded", true);
        SetPrivateField(movement, "groundNormal", groundNormal);
        InvokeUpdateVelocity(movement, input, 0.25f);

        Vector3 velocity = movement.Velocity;
        Vector2 actualHeading = new Vector2(velocity.x, velocity.z).normalized;
        Assert.That(Vector2.Dot(actualHeading, input), Is.GreaterThan(0.999f));
        Assert.That(velocity.magnitude, Is.EqualTo(6f).Within(0.001f));
        Assert.That(Mathf.Abs(Vector3.Dot(velocity, groundNormal)), Is.LessThan(0.001f));
    }

    [Test]
    public void UpdateVelocity_OnFlatGround_KeepsGroundStickVelocity()
    {
        _player = new GameObject("PlayerMovementSlopeTests_FlatPlayer");
        _player.AddComponent<CapsuleCollider>();
        PlayerMovement movement = _player.AddComponent<PlayerMovement>();

        SetPrivateField(movement, "isGrounded", true);
        SetPrivateField(movement, "groundNormal", Vector3.up);
        InvokeUpdateVelocity(movement, Vector2.up, 0.25f);

        Assert.That(movement.Velocity.y, Is.EqualTo(-2f).Within(0.001f));
    }

    [Test]
    public void ProjectOnWalkableSlope_WithOnlyGroundStick_DoesNotSlideDownhill()
    {
        Vector3 groundNormal = new Vector3(0f, 0.8660254f, -0.5f);

        Vector3 projected = InvokeSlopeProjection(Vector3.down * 2f, groundNormal);

        Assert.That(projected, Is.EqualTo(Vector3.zero));
    }

    private static void SetPrivateField(PlayerMovement movement, string fieldName, object value)
    {
        FieldInfo field = typeof(PlayerMovement).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null);
        field.SetValue(movement, value);
    }

    private static void InvokeUpdateVelocity(PlayerMovement movement, Vector2 input, float deltaTime)
    {
        MethodInfo method = typeof(PlayerMovement).GetMethod("UpdateVelocity", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        method.Invoke(movement, new object[] { input, false, false, deltaTime });
    }

    private static Vector3 InvokeSlopeProjection(Vector3 movement, Vector3 surfaceNormal)
    {
        MethodInfo method = typeof(PlayerMovement).GetMethod(
            "ProjectOnWalkableSlopePreservingHeading",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        return (Vector3)method.Invoke(null, new object[] { movement, surfaceNormal });
    }
}
