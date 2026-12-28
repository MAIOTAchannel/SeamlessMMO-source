using System.Globalization;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class PlayerMovementIdleSimulationTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const float DeltaTime = 1f / 60f;
    private const int GroundRecheckIntervalFrames = 4;

    private GameObject _ground;
    private GameObject _player;
    private PlayerMovement _movement;

    [SetUp]
    public void SetUp()
    {
        _ground = new GameObject("PlayerMovementIdleSimulationTests_Ground");
        _ground.transform.position = new Vector3(0f, -0.5f, 0f);
        _ground.transform.localScale = new Vector3(20f, 1f, 20f);
        _ground.AddComponent<BoxCollider>();

        _player = new GameObject("PlayerMovementIdleSimulationTests_Player");
        _player.transform.position = new Vector3(0f, 1.03f, 0f);
        CapsuleCollider capsule = _player.AddComponent<CapsuleCollider>();
        capsule.height = 2f;
        capsule.radius = 0.5f;
        capsule.direction = 1;

        _movement = _player.AddComponent<PlayerMovement>();
        InvokePrivate("Awake");
        Physics.SyncTransforms();

        // 接地直後の下向き速度を衝突解決でゼロにし、実運用と同じ静止状態から各ケースを始めるため。
        _movement.Move(0f, 0f, false, DeltaTime);
        Assert.That(_movement.IsGrounded, Is.True);
        Assert.That(_movement.Velocity.sqrMagnitude, Is.LessThan(0.0001f));
        ZoneServerMetrics.ResetForTesting();
    }

    [TearDown]
    public void TearDown()
    {
        if (_player != null)
            Object.DestroyImmediate(_player);

        if (_ground != null)
            Object.DestroyImmediate(_ground);

        ZoneServerMetrics.ResetForTesting();
    }

    [Test]
    public void SimulatePendingInput_WhenSettled_SkipsPhysicsCasts()
    {
        InvokePendingFrame();

        Assert.That(GetCapsuleCastCount(), Is.Zero);
    }

    [Test]
    public void SimulatePendingInput_WhenInputArrives_ResumesImmediately()
    {
        InvokePendingFrame();
        Vector3 positionBeforeInput = _player.transform.position;

        _movement.SetInput(1f, 0f, false);
        InvokePendingFrame();

        Assert.That(GetCapsuleCastCount(), Is.GreaterThan(0));
        Assert.That(_player.transform.position.x, Is.GreaterThan(positionBeforeInput.x));
    }

    [Test]
    public void SimulatePendingInput_WhenBufferedJumpExists_ResumesImmediately()
    {
        InvokePendingFrame();
        SetPrivateField("jumpBufferRemaining", 0.1f);

        InvokePendingFrame();

        Assert.That(GetCapsuleCastCount(), Is.GreaterThan(0));
        Assert.That(_movement.Velocity.y, Is.GreaterThan(0f));
        Assert.That(_movement.IsGrounded, Is.False);
    }

    [Test]
    public void SimulatePendingInput_WhenVelocityChanges_ResumesImmediately()
    {
        InvokePendingFrame();
        _movement.SetVelocity(Vector3.right);

        InvokePendingFrame();

        Assert.That(GetCapsuleCastCount(), Is.GreaterThan(0));
        Assert.That(_player.transform.position.x, Is.GreaterThan(0f));
    }

    [Test]
    public void SimulatePendingInput_WhenPauseIsReleased_RechecksImmediately()
    {
        InvokePendingFrame();
        _movement.SetSimulationPaused(true);
        InvokePendingFrame();
        Assert.That(GetCapsuleCastCount(), Is.Zero);

        _movement.SetSimulationPaused(false);
        InvokePendingFrame();

        Assert.That(GetCapsuleCastCount(), Is.GreaterThan(0));
    }

    [Test]
    public void SimulatePendingInput_WhenPlatformIsRemoved_StartsFallingAtPeriodicRecheck()
    {
        Object.DestroyImmediate(_ground);
        _ground = null;
        Physics.SyncTransforms();
        float heightBeforeRecheck = _player.transform.position.y;

        for (int i = 1; i < GroundRecheckIntervalFrames; i++)
            InvokePendingFrame();

        Assert.That(_player.transform.position.y, Is.EqualTo(heightBeforeRecheck).Within(0.0001f));
        Assert.That(GetCapsuleCastCount(), Is.Zero);

        InvokePendingFrame();

        Assert.That(GetCapsuleCastCount(), Is.GreaterThan(0));
        Assert.That(_movement.IsGrounded, Is.False);
        Assert.That(_movement.Velocity.y, Is.LessThan(0f));
        Assert.That(_player.transform.position.y, Is.LessThan(heightBeforeRecheck));
    }

    private void InvokePendingFrame()
    {
        MethodInfo method = typeof(PlayerMovement).GetMethod("SimulatePendingInput", PrivateInstance);
        Assert.That(method, Is.Not.Null);
        method.Invoke(_movement, new object[] { DeltaTime });
        Physics.SyncTransforms();
    }

    private void InvokePrivate(string methodName)
    {
        MethodInfo method = typeof(PlayerMovement).GetMethod(methodName, PrivateInstance);
        Assert.That(method, Is.Not.Null);
        method.Invoke(_movement, null);
    }

    private void SetPrivateField(string fieldName, object value)
    {
        FieldInfo field = typeof(PlayerMovement).GetField(fieldName, PrivateInstance);
        Assert.That(field, Is.Not.Null);
        field.SetValue(_movement, value);
    }

    private static long GetCapsuleCastCount()
    {
        const string prefix = "zoneserver_physics_casts_total{type=\"capsule\"} ";
        string[] lines = ZoneServerMetrics.GetPrometheusText().Split('\n');
        foreach (string line in lines)
        {
            if (line.StartsWith(prefix))
                return long.Parse(line.Substring(prefix.Length).Trim(), CultureInfo.InvariantCulture);
        }

        Assert.Fail("CapsuleCast のメトリクス行が見つかりません。");
        return -1;
    }
}
