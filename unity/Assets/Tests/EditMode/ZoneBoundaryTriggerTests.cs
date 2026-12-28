using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public class ZoneBoundaryTriggerTests
{
    private readonly List<GameObject> _createdObjects = new();
    private readonly List<int> _entityIds = new();

    [TearDown]
    public void TearDown()
    {
        foreach (int entityId in _entityIds)
            NetworkEntityManager.RemoveEntity(entityId);

        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
        _entityIds.Clear();
    }

    [Test]
    public void SuppressNpcUntilOutside_OnlyMarksBoundaryContainingSpawn()
    {
        ZoneBoundaryTrigger containingBoundary = CreateBoundary("ContainingBoundary", Vector3.zero);
        ZoneBoundaryTrigger unrelatedBoundary = CreateBoundary("UnrelatedBoundary", Vector3.right * 10f);

        ZoneBoundaryTrigger.SuppressNpcUntilOutside(123, Vector3.zero);

        Assert.IsTrue(GetSuppressedNpcIds(containingBoundary).Contains(123));
        Assert.IsFalse(GetSuppressedNpcIds(unrelatedBoundary).Contains(123));
    }

    [Test]
    public void GetTriggerStayEntities_TracksRegisteredNpcWithoutCollider()
    {
        ZoneBoundaryTrigger boundary = CreateBoundary("Boundary", Vector3.zero);
        GatewayConnector connector = CreateGameObject("GatewayConnector").AddComponent<GatewayConnector>();
        GameObject npc = CreateGameObject("ColliderlessNpc");
        npc.transform.position = Vector3.zero;
        int entityId = NetworkEntityManager.SpawnEntityOnServer(npc);
        _entityIds.Add(entityId);
        connector.RegisterNpcEntity(entityId, "Entity/Arrow");
        SetPrivateField(boundary, "gatewayConnecter", connector);

        MethodInfo method = typeof(ZoneBoundaryTrigger).GetMethod(
            "GetTriggerStayEntities",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        object[] arguments = { null };
        method.Invoke(boundary, arguments);

        var currentNpcEntities = (HashSet<int>)arguments[0];
        Assert.IsTrue(currentNpcEntities.Contains(entityId));
    }

    [Test]
    public void GetTriggerStayEntities_WhenNpcTransferDisabled_DoesNotCollectOrRetainNpcTracking()
    {
        ZoneBoundaryTrigger boundary = CreateBoundary("NpcDisabledBoundary", Vector3.zero);
        GatewayConnector connector = CreateGameObject("NpcDisabledGatewayConnector").AddComponent<GatewayConnector>();
        GameObject npc = CreateGameObject("NpcDisabledColliderlessNpc");
        npc.transform.position = Vector3.zero;
        int entityId = NetworkEntityManager.SpawnEntityOnServer(npc);
        _entityIds.Add(entityId);
        connector.RegisterNpcEntity(entityId, "Entity/Arrow");
        SetPrivateField(boundary, "gatewayConnecter", connector);

        MethodInfo method = typeof(ZoneBoundaryTrigger).GetMethod(
            "GetTriggerStayEntities",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        object[] arguments = { null };
        method.Invoke(boundary, arguments);

        var currentNpcEntities = (HashSet<int>)arguments[0];
        Assert.IsTrue(currentNpcEntities.Contains(entityId));

        ZoneBoundaryTrigger.SuppressNpcUntilOutside(entityId, npc.transform.position);
        Assert.IsTrue(GetSuppressedNpcIds(boundary).Contains(entityId));

        SetPrivateField(boundary, "allowNpcTransfer", false);
        arguments = new object[] { null };
        method.Invoke(boundary, arguments);

        currentNpcEntities = (HashSet<int>)arguments[0];
        Assert.IsFalse(currentNpcEntities.Contains(entityId));
        Assert.IsEmpty(GetSuppressedNpcIds(boundary));
        Assert.Zero(GetInsideNpcTrackingCount(boundary));
    }

    [Test]
    public void GetTriggerStayEntities_TracksColliderlessNpcJustOutsideFaceWithinTolerance()
    {
        AssertColliderlessNpcTracking(new Vector3(0f, 2.02f, 0f), true);
    }

    [Test]
    public void GetTriggerStayEntities_DoesNotTrackColliderlessNpcBeyondTolerance()
    {
        AssertColliderlessNpcTracking(new Vector3(0f, 2.06f, 0f), false);
    }

    [Test]
    public void GetTriggerStayEntities_DoesNotTrackNpcForZeroScaleBoundary()
    {
        AssertColliderlessNpcTracking(Vector3.zero, false, new Vector3(0f, 1f, 1f));
    }

    [Test]
    public void TransferExitPlane_RejectsSideExitFromThePositiveHalfOfASourceSideBoundary()
    {
        ZoneBoundaryTrigger boundary = CreateBoundary("ToPP", new Vector3(-2f, 2.5f, 50f));
        BoxCollider collider = boundary.GetComponent<BoxCollider>();
        collider.size = Vector3.one;
        boundary.transform.localScale = new Vector3(4f, 5f, 96f);
        SetPrivateField(boundary, "transferExitDirection", Vector3.right);

        Vector3 transferExitPlane = GetTransferExitPlane(boundary);
        Assert.That(transferExitPlane.x, Is.EqualTo(0f).Within(0.001f));

        // The source-side trigger is x=[-4, 0].  This reproduces the live MP side exit:
        // it is on the center's positive half, but has not crossed the x=0 seam.
        Assert.That(ZoneBoundaryTrigger.IsExitTowardTransfer(
            transferExitPlane,
            new Vector3(-1.52f, 1.01f, 1.22f),
            Vector3.right,
            0.05f,
            Vector3.right), Is.False);
        Assert.That(ZoneBoundaryTrigger.IsExitTowardTransfer(
            transferExitPlane,
            new Vector3(0.06f, 1.01f, 1.22f),
            Vector3.right,
            0.05f,
            Vector3.right), Is.True);
    }

    [Test]
    public void TransferExitPlane_UsesOrientedSupportForRotatedNonUniformBoundary()
    {
        ZoneBoundaryTrigger boundary = CreateBoundary("RotatedBoundary", new Vector3(10f, 2.5f, 20f));
        BoxCollider collider = boundary.GetComponent<BoxCollider>();
        collider.size = new Vector3(4f, 5f, 96f);
        boundary.transform.localScale = new Vector3(2f, 1f, 0.5f);
        boundary.transform.rotation = Quaternion.Euler(0f, 45f, 0f);
        Vector3 direction = new Vector3(1f, 0f, 1f).normalized;
        SetPrivateField(boundary, "transferExitDirection", direction);

        // The rotated local X half-axis is perpendicular to direction; the scaled local Z
        // half-axis contributes exactly 24m. An AABB projection would incorrectly produce 28m.
        Assert.That(
            Vector3.Distance(GetTransferExitPlane(boundary), boundary.transform.position + direction * 24f),
            Is.LessThan(0.001f));
    }

    private ZoneBoundaryTrigger CreateBoundary(string name, Vector3 position)
    {
        GameObject obj = CreateGameObject(name);
        obj.transform.position = position;
        BoxCollider collider = obj.AddComponent<BoxCollider>();
        collider.size = Vector3.one * 2f;
        ZoneBoundaryTrigger boundary = obj.AddComponent<ZoneBoundaryTrigger>();
        SetPrivateField(boundary, "triggerBoxCollider", collider);
        return boundary;
    }

    private GameObject CreateGameObject(string name)
    {
        var obj = new GameObject(name);
        _createdObjects.Add(obj);
        return obj;
    }

    private void AssertColliderlessNpcTracking(
        Vector3 npcPosition,
        bool expected,
        Vector3? boundaryScale = null)
    {
        ZoneBoundaryTrigger boundary = CreateBoundary("ToleranceBoundary", Vector3.zero);
        boundary.transform.localScale = boundaryScale ?? Vector3.one;
        BoxCollider collider = boundary.GetComponent<BoxCollider>();
        collider.size = Vector3.one * 4f;
        GatewayConnector connector = CreateGameObject("ToleranceGatewayConnector").AddComponent<GatewayConnector>();
        GameObject npc = CreateGameObject("ToleranceColliderlessNpc");
        npc.transform.position = npcPosition;
        int entityId = NetworkEntityManager.SpawnEntityOnServer(npc);
        _entityIds.Add(entityId);
        connector.RegisterNpcEntity(entityId, "Entity/Arrow");
        SetPrivateField(boundary, "gatewayConnecter", connector);

        MethodInfo method = typeof(ZoneBoundaryTrigger).GetMethod(
            "GetTriggerStayEntities",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        object[] arguments = { null };
        method.Invoke(boundary, arguments);

        var currentNpcEntities = (HashSet<int>)arguments[0];
        Assert.AreEqual(expected, currentNpcEntities.Contains(entityId));
    }

    private static HashSet<int> GetSuppressedNpcIds(ZoneBoundaryTrigger boundary)
    {
        FieldInfo field = typeof(ZoneBoundaryTrigger).GetField(
            "_suppressedNpcsUntilOutside",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return (HashSet<int>)field.GetValue(boundary);
    }

    private static int GetInsideNpcTrackingCount(ZoneBoundaryTrigger boundary)
    {
        FieldInfo field = typeof(ZoneBoundaryTrigger).GetField(
            "_insideNpcEntities",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return ((System.Collections.IDictionary)field.GetValue(boundary)).Count;
    }

    private static Vector3 GetTransferExitPlane(ZoneBoundaryTrigger boundary)
    {
        MethodInfo method = typeof(ZoneBoundaryTrigger).GetMethod(
            "GetTransferExitPlane",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        return (Vector3)method.Invoke(boundary, null);
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        field.SetValue(target, value);
    }
}
