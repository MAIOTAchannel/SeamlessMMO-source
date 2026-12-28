using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// 床へ食い込んだ状態からの復帰の検証。
///
/// <see cref="Physics.CapsuleCast"/> は**開始時点で重なっている Collider を返さない**ため、
/// 生成位置が当たり判定の下半分より低いと接地判定が永久に false になり、重力だけが
/// 積み上がって地面をすり抜けて落ち続ける。大きく育てた個体（Guardian は scale 1.4）で
/// 実際に起きていた不具合なので、回帰しないよう固定する。
/// </summary>
public sealed class PlayerMovementGroundRecoveryTests
{
    private GameObject _ground;
    private GameObject _mover;

    [TearDown]
    public void TearDown()
    {
        if (_mover != null)
            Object.DestroyImmediate(_mover);

        if (_ground != null)
            Object.DestroyImmediate(_ground);
    }

    /// <summary>
    /// 床へ 0.2 m 食い込んだ状態でも、接地とみなして床の上へ戻すこと。
    /// </summary>
    [Test]
    public void UpdateGrounded_WhenStartingInsideTheGround_RecoversOntoIt()
    {
        CreateGroundAtOrigin();

        // 原点中心・高さ 2 のカプセルを 1.4 倍したので、足元は原点から 1.4 m 下。
        // 床の 1.2 m 上へ置くと 0.2 m だけ食い込む。
        PlayerMovement movement = CreateMover(scale: 1.4f, height: 1.2f);

        InvokeUpdateGrounded(movement);

        Assert.That(movement.IsGrounded, Is.True, "めり込みを見逃すと落下し続ける。");
        Assert.That(_mover.transform.position.y, Is.GreaterThanOrEqualTo(1.4f),
            "足元が床の高さ（y=0）以上まで押し戻されていること。");
    }

    /// <summary>
    /// 本当に空中にいる場合は接地扱いにせず、位置も動かさないこと。
    /// </summary>
    [Test]
    public void UpdateGrounded_WhenAirborne_LeavesThePositionAlone()
    {
        CreateGroundAtOrigin();

        PlayerMovement movement = CreateMover(scale: 1f, height: 6f);

        InvokeUpdateGrounded(movement);

        Assert.That(movement.IsGrounded, Is.False);
        Assert.That(_mover.transform.position.y, Is.EqualTo(6f).Within(0.0001f));
    }

    /// <summary>
    /// 食い込みの無い通常の接地は、これまでどおり CapsuleCast だけで判定できること。
    /// </summary>
    [Test]
    public void UpdateGrounded_WhenRestingOnTheGround_StaysGrounded()
    {
        CreateGroundAtOrigin();

        PlayerMovement movement = CreateMover(scale: 1.4f, height: 1.45f);

        InvokeUpdateGrounded(movement);

        Assert.That(movement.IsGrounded, Is.True);
    }

    /// <summary>上面が y = 0 になる平らな床を置きます。</summary>
    private void CreateGroundAtOrigin()
    {
        _ground = new GameObject("PlayerMovementGroundRecoveryTests_Ground");
        _ground.transform.position = new Vector3(0f, -1f, 0f);
        _ground.transform.localScale = new Vector3(40f, 2f, 40f);
        _ground.AddComponent<BoxCollider>();
        Physics.SyncTransforms();
    }

    /// <summary>
    /// 原点中心・高さ 2・半径 0.5 のカプセルを持つ移動体を、指定の高さへ置きます。
    /// </summary>
    /// <param name="scale">Transform の一様スケール。</param>
    /// <param name="height">配置する Y 座標。</param>
    /// <returns>組み立てた <see cref="PlayerMovement"/>。</returns>
    private PlayerMovement CreateMover(float scale, float height)
    {
        _mover = new GameObject("PlayerMovementGroundRecoveryTests_Mover");
        _mover.transform.position = new Vector3(0f, height, 0f);
        _mover.transform.localScale = Vector3.one * scale;

        CapsuleCollider capsule = _mover.AddComponent<CapsuleCollider>();
        capsule.center = Vector3.zero;
        capsule.height = 2f;
        capsule.radius = 0.5f;
        capsule.direction = 1;

        PlayerMovement movement = _mover.AddComponent<PlayerMovement>();
        InvokeAwake(movement);
        Physics.SyncTransforms();

        return movement;
    }

    private static void InvokeAwake(PlayerMovement movement)
    {
        MethodInfo awake = typeof(PlayerMovement).GetMethod(
            "Awake", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(awake, Is.Not.Null);
        awake.Invoke(movement, null);
    }

    private static void InvokeUpdateGrounded(PlayerMovement movement)
    {
        MethodInfo updateGrounded = typeof(PlayerMovement).GetMethod(
            "UpdateGrounded", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(updateGrounded, Is.Not.Null);
        updateGrounded.Invoke(movement, null);
    }
}
