using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using Seamless.Admin;
using UnityEngine;

public sealed class AdminClientStateTests
{
    private GameObject _owner;
    private AdminClientSystem _system;
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [SetUp]
    public void SetUp()
    {
        _owner = new GameObject("AdminClientStateTest");
        _system = _owner.AddComponent<AdminClientSystem>();
    }

    [TearDown]
    public void TearDown() => UnityEngine.Object.DestroyImmediate(_owner);

    [Test]
    public void LateSnapshotDoesNotReplaceAnotherInstancesRevisionOrUi()
    {
        _system.SetSelectedZone("B", "instance-b", "boot-b");
        int displayed = 0;
        _system.OperationCompleted += (_, _) => displayed++;
        AddPending("a", AdminOperation.GetSnapshot, "A|instance-a|boot-a");
        AddPending("b", AdminOperation.GetSnapshot, "B|instance-b|boot-b");
        Receive(new AdminResultPacket { RequestId = "b", Succeeded = true, WorldRevision = 3 });
        Receive(new AdminResultPacket { RequestId = "a", Succeeded = true, WorldRevision = 99 });
        Assert.That(_system.WorldRevision, Is.EqualTo(3));
        Assert.That(displayed, Is.EqualTo(1));
        _system.SetSelectedZone("A", "instance-a", "boot-a");
        Assert.That(_system.WorldRevision, Is.EqualTo(99));
        _system.SetSelectedZone("A", "instance-a", "replacement-boot");
        Assert.That(_system.WorldRevision, Is.EqualTo(-1));
    }

    [Test]
    public void UnknownAndPreviousSessionResponsesCannotAuthorizeClient()
    {
        Receive(new AdminResultPacket { RequestId = "unknown", Succeeded = true });
        Assert.That(_system.IsAuthorized, Is.False);
        AddPending("old", AdminOperation.GetCapabilities, "||");
        typeof(AdminClientSystem).GetMethod("ResetSession", PrivateInstance).Invoke(_system, null);
        Receive(new AdminResultPacket { RequestId = "old", Succeeded = true });
        Assert.That(_system.IsAuthorized, Is.False);
        AddPending("current", AdminOperation.GetCapabilities, "||");
        Receive(new AdminResultPacket { RequestId = "current", Succeeded = true });
        Assert.That(_system.IsAuthorized, Is.True);
    }

    [Test]
    public void StoreRevisionDoesNotOverwriteLiveEditingRevision()
    {
        _system.SetSelectedZone("A", "instance", "boot");
        AddPending("live", AdminOperation.GetSnapshot, "A|instance|boot");
        Receive(new AdminResultPacket { RequestId = "live", Succeeded = true, WorldRevision = 8 });
        AddPending("save", AdminOperation.SaveWorld, "A|instance|boot");
        Receive(new AdminResultPacket { RequestId = "save", Succeeded = true, WorldRevision = 31 });
        Assert.That(_system.WorldRevision, Is.EqualTo(8));
    }

    private void AddPending(string id, AdminOperation operation, string target)
    {
        Type pendingType = typeof(AdminClientSystem).GetNestedType("PendingOperation", BindingFlags.NonPublic);
        object pending = Activator.CreateInstance(pendingType);
        pendingType.GetField("Operation").SetValue(pending, operation);
        pendingType.GetField("Target").SetValue(pending, target);
        var dictionary = (IDictionary)typeof(AdminClientSystem).GetField("_pendingOperations", PrivateInstance).GetValue(_system);
        dictionary.Add(id, pending);
    }

    private void Receive(AdminResultPacket result) => typeof(AdminClientSystem).GetMethod("OnAdminResult", PrivateInstance).Invoke(_system, new object[] { result });
}
