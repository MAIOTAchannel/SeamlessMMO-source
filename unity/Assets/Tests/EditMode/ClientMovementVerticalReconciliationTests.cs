using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>権威床への通常補正が住宅の上階床に戻されないことを物理形状付きで確認する。</summary>
public sealed class ClientMovementVerticalReconciliationTests
{
    private const float FloorY = 18.601627f;
    private const float RoofY = 21.881628f;
    private const float AuthorityY = 19.607647f;
    private const int FixtureLayer = 31;
    private readonly List<GameObject> _objects = new();

    [SetUp]
    public void SetUp()
    {
        foreach (Collider existing in Object.FindObjectsByType<Collider>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (existing.enabled && existing.gameObject.activeInHierarchy)
                Assert.That(existing.gameObject.layer, Is.Not.EqualTo(FixtureLayer),
                    "Fixture layer is occupied by an active scene collider; do not test against mixed geometry.");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in _objects)
            Object.DestroyImmediate(obj);
        _objects.Clear();
    }

    [Test]
    public void OrdinaryCorrection_ConvergesFromRoofAndDoesNotReenterSixFrameLoop()
    {
        CreateSlab(FloorY); CreateSlab(RoofY);
        PlayerMovement movement = CreateMover(RoofY + 1.03f);
        ClientMovementSystem system = CreateSystem();
        Vector3 authority = new(0f, AuthorityY, 0f), smooth = Vector3.zero;
        for (int frame = 0; frame < 6; frame++)
        {
            movement.Move(0f, 0f, false, false, 0.02f); // The ordinary local prediction runs before reconciliation.
            ApplyCorrection(system, movement.gameObject, authority, authority, ref smooth);
            Assert.That(movement.transform.position.y, Is.EqualTo(FloorY + 1.03f).Within(0.0001f));
            Assert.That(Mathf.Abs(movement.transform.position.y - AuthorityY), Is.LessThan(0.25f));
            Physics.SyncTransforms();
        }
        Assert.That(movement.IsGrounded, Is.True);
    }

    [Test]
    public void ReferenceRecovery_RepairsSmallFloorPenetrationUnderUpperSlab()
    {
        CreateSlab(FloorY); CreateSlab(RoofY);
        PlayerMovement movement = CreateMover(FloorY + 0.85f);
        Assert.That(movement.SnapToGroundNearReference(AuthorityY), Is.True);
        Assert.That(movement.transform.position.y, Is.EqualTo(FloorY + 1.03f).Within(0.0001f));
        Assert.That(movement.IsGrounded, Is.True);
    }

    [Test]
    public void ReferenceRecovery_DoesNotCommitRoofWhenAuthoritativeFloorIsAbsent()
    {
        CreateSlab(RoofY);
        PlayerMovement movement = CreateMover(RoofY + 1.03f);
        movement.SetVelocity(new Vector3(1f, -3f, 2f));
        Vector3 before = movement.transform.position, velocity = movement.Velocity;
        bool grounded = movement.IsGrounded;
        Assert.That(movement.SnapToGroundNearReference(AuthorityY), Is.False);
        Assert.That(movement.transform.position, Is.EqualTo(before));
        Assert.That(movement.Velocity, Is.EqualTo(velocity));
        Assert.That(movement.IsGrounded, Is.EqualTo(grounded));
    }

    [Test]
    public void OrdinaryCorrection_PreservesFourMeterHorizontalSnapThreshold()
    {
        CreateSlab(FloorY);
        PlayerMovement movement = CreateMover(AuthorityY);
        movement.transform.position += Vector3.right * 3.3f;
        Physics.SyncTransforms();
        Vector3 authority = new(0f, AuthorityY, 0f), smooth = Vector3.zero;
        ApplyCorrection(CreateSystem(), movement.gameObject, authority, authority, ref smooth);
        Assert.That(movement.transform.position.x, Is.GreaterThan(3f), "3.3m horizontal error must still blend.");
        Assert.That(movement.transform.position.x, Is.LessThan(3.3f));
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void OrdinaryCorrection_OnlyLocalEntityWithSnapshotGetsVerticalHardCorrection(bool local, bool hasSnapshot)
    {
        PlayerMovement movement = CreateMover(RoofY + 1.03f);
        Vector3 authority = new(0f, AuthorityY, 0f), smooth = Vector3.zero;
        ApplyCorrection(CreateSystem(), movement.gameObject, authority, authority, ref smooth, local, hasSnapshot);
        Assert.That(movement.transform.position.y, Is.GreaterThan(AuthorityY + 2f));
    }

    [Test]
    public void OrdinaryCorrection_UsesRawSnapshotForVerticalComparisonAndScaledCapsuleHeight()
    {
        PlayerMovement movement = CreateMover(AuthorityY + 3.3f);
        movement.transform.localScale = Vector3.one * 2f; // physical height is 4m, so 3.3m still blends.
        Physics.SyncTransforms();
        Vector3 authority = new(0f, AuthorityY, 0f), smooth = Vector3.zero;
        ApplyCorrection(CreateSystem(), movement.gameObject, movement.transform.position, authority, ref smooth);
        Assert.That(movement.transform.position.y, Is.EqualTo(AuthorityY + 3.3f).Within(0.0001f));
        movement.transform.localScale = Vector3.one;
        Physics.SyncTransforms();
        ApplyCorrection(CreateSystem(), movement.gameObject, movement.transform.position, authority, ref smooth);
        Assert.That(movement.transform.position.y, Is.EqualTo(AuthorityY).Within(0.0001f),
            "Desired extrapolation equals current position, but raw snapshot must detect the different floor.");
    }

    [TestCase(float.NaN, 0.25f)]
    [TestCase(float.PositiveInfinity, 0.25f)]
    [TestCase(0f, float.NaN)]
    [TestCase(0f, 0f)]
    public void ReferenceRecovery_InvalidInputsDoNotMutateState(float reference, float distance)
    {
        PlayerMovement movement = CreateMover(AuthorityY);
        Vector3 before = movement.transform.position;
        Assert.That(movement.SnapToGroundNearReference(reference, distance), Is.False);
        Assert.That(movement.transform.position, Is.EqualTo(before));
    }

    [Test]
    public void ReferenceRecovery_ZeroCapsuleBoundsAreRejected()
    {
        PlayerMovement movement = CreateMover(AuthorityY);
        movement.transform.localScale = Vector3.zero;
        Physics.SyncTransforms();
        Assert.That(movement.SnapToGroundNearReference(AuthorityY), Is.False);
        Assert.That(movement.transform.position.y, Is.EqualTo(AuthorityY));
    }

    [Test]
    public void LegacyGroundRecovery_KeepsExistingUpperFirstHitBehavior()
    {
        CreateSlab(FloorY); CreateSlab(RoofY);
        PlayerMovement movement = CreateMover(AuthorityY + 1.32f);
        Assert.That(movement.SnapToGround(0.25f), Is.True);
        Assert.That(movement.transform.position.y, Is.EqualTo(RoofY + 1.03f).Within(0.0001f));
    }

    private GameObject CreateObject(string label)
    {
        var obj = new GameObject("ClientMovementVerticalReconciliationTests_" + label);
        obj.layer = FixtureLayer;
        _objects.Add(obj);
        return obj;
    }

    private void CreateSlab(float surfaceY)
    {
        GameObject obj = CreateObject("Slab");
        obj.transform.position = new Vector3(0f, surfaceY - 0.1f, 0f);
        obj.AddComponent<BoxCollider>().size = new Vector3(20f, 0.2f, 20f);
        Physics.SyncTransforms();
    }

    private PlayerMovement CreateMover(float rootY)
    {
        GameObject obj = CreateObject("Mover");
        obj.transform.position = new Vector3(0f, rootY, 0f);
        CapsuleCollider capsule = obj.AddComponent<CapsuleCollider>();
        capsule.center = Vector3.zero; capsule.height = 2f; capsule.radius = 0.5f;
        PlayerMovement movement = obj.AddComponent<PlayerMovement>();
        typeof(PlayerMovement).GetField("collisionMask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(movement, (LayerMask)(1 << FixtureLayer));
        typeof(PlayerMovement).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(movement, null);
        Physics.SyncTransforms();
        return movement;
    }

    private ClientMovementSystem CreateSystem()
    {
        ClientMovementSystem system = CreateObject("System").AddComponent<ClientMovementSystem>();
        system.SetInterpolationDelayMilliseconds(80f);
        return system;
    }

    private static void ApplyCorrection(ClientMovementSystem system, GameObject entity, Vector3 desired,
        Vector3 authority, ref Vector3 smooth, bool local = true, bool hasSnapshot = true)
    {
        MethodInfo method = typeof(ClientMovementSystem).GetMethod("ApplyServerCorrection", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That(method, Is.Not.Null);
        object[] args = { entity, desired, authority, smooth, local, hasSnapshot, false, 0.02f };
        method.Invoke(system, args);
        smooth = (Vector3)args[3];
    }
}
