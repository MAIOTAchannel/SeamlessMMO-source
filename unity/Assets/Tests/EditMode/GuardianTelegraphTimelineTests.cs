using NetworkPackets.Combat;
using LiteNetLib.Utils;
using NUnit.Framework;
using System.Reflection;
using UnityEngine;

public sealed class GuardianTelegraphTimelineTests
{
    private const string CurrentBoot = "zone-boot-current";

    [Test]
    public void Timeline_IgnoresDuplicateAndOutOfOrderPacketsAcrossSpawnGenerations()
    {
        var timeline = new GuardianTelegraphTimeline();
        timeline.BindToBootLifecycle(CurrentBoot);
        GuardianTelegraphStartPacket first = Start(spawnGeneration: 4, actionId: 8);
        Assert.That(timeline.ApplyStart(first), Is.True);
        Assert.That(timeline.ApplyStart(Start(4, 8)), Is.False);
        Assert.That(timeline.ApplyStart(Start(4, 7)), Is.False);
        Assert.That(timeline.ApplyCancel(new GuardianTelegraphCancelPacket { BootLifecycleId = CurrentBoot, SpawnGeneration = 4, ActionId = 7 }), Is.False);
        Assert.That(timeline.Active, Is.SameAs(first));

        Assert.That(timeline.ApplyRelease(new GuardianTelegraphReleasePacket { BootLifecycleId = CurrentBoot, SpawnGeneration = 4, ActionId = 8 }), Is.True);
        Assert.That(timeline.Active, Is.Null);
        Assert.That(timeline.ApplyStart(Start(5, 1)), Is.True);
        Assert.That(timeline.ApplyCancel(new GuardianTelegraphCancelPacket { BootLifecycleId = CurrentBoot, SpawnGeneration = 4, ActionId = 8 }), Is.False);
        Assert.That(timeline.Active.SpawnGeneration, Is.EqualTo(5));
    }

    [Test]
    public void Snapshot_ReplaysOnlyRemainingCurrentTelegraph()
    {
        var timeline = new GuardianTelegraphTimeline();
        timeline.BindToBootLifecycle(CurrentBoot);
        var snapshot = new GuardianTelegraphSnapshotPacket
        {
            EntityId = 90,
            BootLifecycleId = CurrentBoot,
            SpawnGeneration = 3,
            ActionId = 12,
            ServerStartedAt = 10f,
            ServerReleasesAt = 11.2f,
            OriginX = 1f,
            OriginY = 2f,
            OriginZ = 3f,
            DirectionZ = 1f,
            Range = 2.6f,
            HalfAngleDegrees = 50f,
            IsActive = true,
        };

        Assert.That(timeline.ApplySnapshot(snapshot), Is.True);
        Assert.That(GuardianTelegraphTimeline.RemainingSeconds(timeline.Active, 10.7f), Is.EqualTo(0.5f).Within(0.0001f));
        Assert.That(timeline.ApplySnapshot(snapshot), Is.False);
    }

    [Test]
    public void TerminalBeforeStart_AdvancesWatermarkAndRejectsTheDelayedStart()
    {
        var timeline = new GuardianTelegraphTimeline();
        timeline.BindToBootLifecycle(CurrentBoot);
        Assert.That(timeline.ApplyRelease(new GuardianTelegraphReleasePacket { BootLifecycleId = CurrentBoot, SpawnGeneration = 7, ActionId = 19 }), Is.True);
        Assert.That(timeline.ApplyStart(Start(7, 19)), Is.False);
        Assert.That(timeline.ApplyStart(Start(7, 18)), Is.False);
        Assert.That(timeline.ApplyStart(Start(7, 20)), Is.True);
        Assert.That(timeline.ApplyCancel(new GuardianTelegraphCancelPacket { BootLifecycleId = CurrentBoot, SpawnGeneration = 7, ActionId = 21 }), Is.True);
        Assert.That(timeline.ApplyStart(Start(7, 21)), Is.False);
    }

    [Test]
    public void NewBinding_RejectsLateOldBootPacketWithoutComparingLifecycleCounters()
    {
        var timeline = new GuardianTelegraphTimeline();
        timeline.BindToBootLifecycle("zone-boot-old");
        GuardianTelegraphStartPacket oldStart = Start(9, 20);
        oldStart.BootLifecycleId = "zone-boot-old";
        Assert.That(timeline.ApplyStart(oldStart), Is.True);

        GuardianTelegraphStartPacket afterRestart = Start(1, 1);
        afterRestart.BootLifecycleId = "zone-boot-new";
        timeline.BindToBootLifecycle("zone-boot-new");
        Assert.That(timeline.ApplyStart(afterRestart), Is.True);
        Assert.That(timeline.BootLifecycleId, Is.EqualTo("zone-boot-new"));
        Assert.That(timeline.Active, Is.SameAs(afterRestart));

        GuardianTelegraphStartPacket delayedOld = Start(10, 99);
        delayedOld.BootLifecycleId = "zone-boot-old";
        Assert.That(timeline.ApplyStart(delayedOld), Is.False);
        Assert.That(timeline.Active, Is.SameAs(afterRestart));
        Assert.That(timeline.ApplyRelease(new GuardianTelegraphReleasePacket
        {
            BootLifecycleId = "zone-boot-old", SpawnGeneration = 99, ActionId = 99,
        }), Is.False);
    }

    [Test]
    public void ClientDeadline_UsesReceivedRemainingNotTheZoneClockEpoch()
    {
        // Zone clock 10,000 秒と client clock 3 秒は比較不能。通信遅延後の残時間だけで表示を決める。
        Assert.That(GuardianTelegraphTimeline.ToClientDeadline(3f, 0.7f), Is.EqualTo(3.7f).Within(0.0001f));
        Assert.That(GuardianTelegraphTimeline.ToClientDeadline(30000f, -1f), Is.EqualTo(30000f));
    }

    [Test]
    public void WorldConeVertices_KeepPacketRangeAndAngleIndependentOfParentScale()
    {
        Vector3[] vertices = GuardianTelegraphPresenter.BuildWorldConeVertices(
            new Vector3(10f, 2f, -3f), Vector3.forward, 2.6f, 50f, 18);
        Assert.That(vertices[0], Is.EqualTo(new Vector3(10f, 2f, -3f)));
        Assert.That(Vector3.Distance(vertices[0], vertices[1]), Is.EqualTo(2.6f).Within(0.0001f));
        Assert.That(Vector3.Distance(vertices[0], vertices[^1]), Is.EqualTo(2.6f).Within(0.0001f));
        Assert.That(Vector3.Angle(Vector3.forward, (vertices[1] - vertices[0]).normalized), Is.EqualTo(50f).Within(0.001f));
    }

    [Test]
    public void FixedArc_UsesLockedOriginDirectionRangeAndHalfAngle()
    {
        Vector3 origin = Vector3.zero;
        Assert.That(GuardianTelegraphTimeline.IsWithinFixedArc(origin, Vector3.forward, new Vector3(0f, 0f, 2.6f), 2.6f, 50f), Is.True);
        Assert.That(GuardianTelegraphTimeline.IsWithinFixedArc(origin, Vector3.forward, new Vector3(1.61f, 0f, 1.92f), 2.6f, 50f), Is.True);
        Assert.That(GuardianTelegraphTimeline.IsWithinFixedArc(origin, Vector3.forward, new Vector3(2.05f, 0f, 1.43f), 2.6f, 50f), Is.False);
        Assert.That(GuardianTelegraphTimeline.IsWithinFixedArc(origin, Vector3.forward, new Vector3(0f, 0f, 2.61f), 2.6f, 50f), Is.False);
    }

    [Test]
    public void TelegraphPackets_RoundTripLockedTimelineAndLateJoinSnapshotFields()
    {
        GuardianTelegraphStartPacket start = Start(6, 14);
        start.OriginX = 4f;
        start.OriginY = 1f;
        start.OriginZ = -2f;
        start.DirectionX = 0.6f;
        start.DirectionZ = 0.8f;
        GuardianTelegraphStartPacket receivedStart = RoundTrip(start);
        Assert.That(receivedStart.EntityId, Is.EqualTo(start.EntityId));
        Assert.That(receivedStart.BootLifecycleId, Is.EqualTo(start.BootLifecycleId));
        Assert.That(receivedStart.SpawnGeneration, Is.EqualTo(start.SpawnGeneration));
        Assert.That(receivedStart.ActionId, Is.EqualTo(start.ActionId));
        Assert.That(receivedStart.ServerStartedAt, Is.EqualTo(start.ServerStartedAt));
        Assert.That(receivedStart.ServerReleasesAt, Is.EqualTo(start.ServerReleasesAt));
        Assert.That(receivedStart.OriginX, Is.EqualTo(start.OriginX));
        Assert.That(receivedStart.DirectionZ, Is.EqualTo(start.DirectionZ));
        Assert.That(receivedStart.Range, Is.EqualTo(2.6f));
        Assert.That(receivedStart.HalfAngleDegrees, Is.EqualTo(50f));

        GuardianTelegraphSnapshotPacket snapshot = RoundTrip(new GuardianTelegraphSnapshotPacket
        {
            EntityId = start.EntityId,
            BootLifecycleId = start.BootLifecycleId,
            SpawnGeneration = start.SpawnGeneration,
            ActionId = start.ActionId,
            ServerStartedAt = start.ServerStartedAt,
            ServerReleasesAt = start.ServerReleasesAt,
            OriginX = start.OriginX,
            OriginY = start.OriginY,
            OriginZ = start.OriginZ,
            DirectionX = start.DirectionX,
            DirectionZ = start.DirectionZ,
            Range = start.Range,
            HalfAngleDegrees = start.HalfAngleDegrees,
            IsActive = true,
        });
        var lateJoin = new GuardianTelegraphTimeline();
        lateJoin.BindToBootLifecycle(CurrentBoot);
        Assert.That(lateJoin.ApplySnapshot(snapshot), Is.True);
        Assert.That(GuardianTelegraphTimeline.RemainingSeconds(lateJoin.Active, 10.6f), Is.EqualTo(0.6f).Within(0.0001f));

        GuardianTelegraphReleasePacket release = RoundTrip(new GuardianTelegraphReleasePacket
        {
            EntityId = start.EntityId, BootLifecycleId = start.BootLifecycleId,
            SpawnGeneration = start.SpawnGeneration, ActionId = start.ActionId,
        });
        Assert.That(release.ActionId, Is.EqualTo(start.ActionId));
        GuardianTelegraphCancelPacket cancel = RoundTrip(new GuardianTelegraphCancelPacket
        {
            EntityId = start.EntityId, BootLifecycleId = start.BootLifecycleId,
            SpawnGeneration = start.SpawnGeneration, ActionId = start.ActionId,
        });
        Assert.That(cancel.SpawnGeneration, Is.EqualTo(start.SpawnGeneration));
    }

    [Test]
    public void LateJoinSnapshot_WithRemainingTime_DrawsThePresenter()
    {
        var entity = new GameObject("GuardianLateJoinEntity");
        GameObject shape = null;
        try
        {
            GuardianTelegraphPresenter presenter = entity.AddComponent<GuardianTelegraphPresenter>();
            presenter.Begin(new GuardianTelegraphStartPacket
            {
                EntityId = 90,
                SpawnGeneration = 8,
                ActionId = 4,
                DurationSeconds = 1f,
                RemainingSeconds = 0.5f,
                DirectionZ = 1f,
                Range = 2.6f,
                HalfAngleDegrees = 50f,
            });
            typeof(GuardianTelegraphPresenter).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(presenter, null);

            shape = GameObject.Find("GuardianTelegraphShape");
            Assert.That(shape, Is.Not.Null);
            Assert.That(shape.activeSelf, Is.True);
            Assert.That(shape.GetComponent<MeshFilter>().sharedMesh.vertexCount, Is.GreaterThan(3));
        }
        finally
        {
            if (shape != null)
                Object.DestroyImmediate(shape);
            Object.DestroyImmediate(entity);
        }
    }

    [Test]
    public void ReusedWorldShape_ResetsTheRootAfterCoordinateFrameTranslation()
    {
        var entity = new GameObject("GuardianCoordinateFrameEntity");
        GameObject shape = null;
        try
        {
            GuardianTelegraphStartPacket packet = new()
            {
                EntityId = 90,
                SpawnGeneration = 8,
                ActionId = 5,
                DurationSeconds = 2f,
                RemainingSeconds = 1.5f,
                OriginX = 6f,
                OriginY = 1f,
                OriginZ = 4f,
                DirectionZ = 1f,
                Range = 2.6f,
                HalfAngleDegrees = 50f,
            };
            GuardianTelegraphPresenter presenter = entity.AddComponent<GuardianTelegraphPresenter>();
            presenter.Begin(packet);
            typeof(GuardianTelegraphPresenter).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(presenter, null);
            shape = GameObject.Find("GuardianTelegraphShape");
            Assert.That(shape, Is.Not.Null);

            shape.transform.position = new Vector3(-100f, 0f, -40f);
            presenter.ApplyCoordinateTranslation(new Vector3(-100f, 0f, -40f));
            Assert.That(shape.transform.position, Is.EqualTo(Vector3.zero));

            presenter.Stop();
            presenter.Begin(packet);
            typeof(GuardianTelegraphPresenter).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(presenter, null);
            Assert.That(shape.transform.position, Is.EqualTo(Vector3.zero));
            Assert.That(shape.GetComponent<MeshFilter>().sharedMesh.vertices[0],
                Is.EqualTo(new Vector3(6f, 1.04f, 4f)));
        }
        finally
        {
            if (shape != null)
                Object.DestroyImmediate(shape);
            Object.DestroyImmediate(entity);
        }
    }

    private static GuardianTelegraphStartPacket Start(int spawnGeneration, long actionId) => new()
    {
        EntityId = 90,
        BootLifecycleId = CurrentBoot,
        SpawnGeneration = spawnGeneration,
        ActionId = actionId,
        ServerStartedAt = 10f,
        ServerReleasesAt = 11.2f,
        DirectionZ = 1f,
        Range = 2.6f,
        HalfAngleDegrees = 50f,
    };

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;
        processor.SubscribeReusable<T>(value => received = value);
        processor.ReadAllPackets(reader);
        Assert.That(received, Is.Not.Null);
        return received;
    }
}
