using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NUnit.Framework;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

/// <summary>
/// 戦闘系パケットのフィールド追加や順序変更による往復変換の退行を検出するテスト。
/// </summary>
[TestFixture]
public class CombatPacketRoundTripTests
{
    [Test]
    public void EntityHealthPacket_RoundTrips_AllFields()
    {
        var packet = new EntityHealthPacket
        {
            EntityId      = 51,
            CurrentHealth = 17,
            MaxHealth     = 30,
        };

        EntityHealthPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.CurrentHealth, received.CurrentHealth);
        Assert.AreEqual(packet.MaxHealth, received.MaxHealth);
    }

    [Test]
    public void EntityDamagedPacket_RoundTrips_AllFields()
    {
        var packet = new EntityDamagedPacket
        {
            EntityId         = 52,
            AttackerEntityId = 7,
            Amount           = 9,
            RemainingHealth  = 21,
        };

        EntityDamagedPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.AttackerEntityId, received.AttackerEntityId);
        Assert.AreEqual(packet.Amount, received.Amount);
        Assert.AreEqual(packet.RemainingHealth, received.RemainingHealth);
    }

    [Test]
    public void EntityDiedPacket_RoundTrips_AllFields()
    {
        var packet = new EntityDiedPacket
        {
            EntityId       = 53,
            KillerEntityId = 11,
        };

        EntityDiedPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.KillerEntityId, received.KillerEntityId);
    }

    [Test]
    public void DodgeRequestPacket_RoundTrips_AllFields()
    {
        var packet = new DodgeRequestPacket { EntityId = 54, DirX = -0.5f, DirY = 0f, DirZ = 0.75f };

        DodgeRequestPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityId, received.EntityId);
        Assert.AreEqual(packet.DirX, received.DirX);
        Assert.AreEqual(packet.DirY, received.DirY);
        Assert.AreEqual(packet.DirZ, received.DirZ);
    }

    [Test]
    public void CombatActionAcceptedPacket_RoundTrips_ActionKindAndDirection()
    {
        var packet = new CombatActionAcceptedPacket
        {
            EntityId = 55,
            ActionKind = (int)CombatActionKind.Dodge,
            DirX = 1f,
            DirY = 0f,
            DirZ = 0f,
        };

        CombatActionAcceptedPacket received = RoundTrip(packet);

        Assert.AreEqual((int)CombatActionKind.Dodge, received.ActionKind);
        Assert.AreEqual(packet.DirX, received.DirX);
    }

    [Test]
    public void DodgeDirection_RejectsNonHorizontalOrOversizedRequest()
    {
        Assert.IsFalse(ServerCombatSystem.TryResolveDodgeDirection(new Vector3(0f, 0.2f, 0f), Vector3.forward, out _));
        Assert.IsFalse(ServerCombatSystem.TryResolveDodgeDirection(new Vector3(2f, 0f, 0f), Vector3.forward, out _));
    }

    [Test]
    public void DodgeDirection_UsesFallbackForZeroInput()
    {
        Assert.IsTrue(ServerCombatSystem.TryResolveDodgeDirection(Vector3.zero, Vector3.right, out Vector3 direction));
        Assert.AreEqual(Vector3.right, direction);
    }

    [Test]
    public void DodgeCooldown_RequiresElapsedInterval()
    {
        var cooldowns = new Dictionary<int, float> { [4] = 2f };
        Assert.IsFalse(ServerCombatSystem.IsCooldownReady(cooldowns, 4, 2.74f, 0.75f));
        Assert.IsTrue(ServerCombatSystem.IsCooldownReady(cooldowns, 4, 2.75f, 0.75f));
    }

    [Test]
    public void PlayerMeleeArc_AcceptsOnlyTargetsInFrontAndInRange()
    {
        Assert.IsTrue(ServerCombatSystem.IsWithinMeleeArc(
            Vector3.zero,
            Vector3.forward,
            new Vector3(0f, 0f, 2f),
            range: 2.5f,
            halfAngleDeg: 65f));
        Assert.IsFalse(ServerCombatSystem.IsWithinMeleeArc(
            Vector3.zero,
            Vector3.forward,
            new Vector3(0f, 0f, -2f),
            range: 2.5f,
            halfAngleDeg: 65f));
        Assert.IsFalse(ServerCombatSystem.IsWithinMeleeArc(
            Vector3.zero,
            Vector3.forward,
            new Vector3(0f, 0f, 3f),
            range: 2.5f,
            halfAngleDeg: 65f));
    }

    [Test]
    public void ActionAnimationResource_ContainsSwordSlashAndRoll()
    {
        AnimationClip swordSlash = Resources.Load<AnimationClip>("QuaterniusActionAnimations/SwordSlash");
        AnimationClip roll = Resources.Load<AnimationClip>("QuaterniusActionAnimations/Roll");

        Assert.That(swordSlash, Is.Not.Null);
        Assert.That(roll, Is.Not.Null);
        Assert.That(swordSlash.isHumanMotion, Is.True);
        Assert.That(roll.isHumanMotion, Is.True);
    }

    [Test]
    public void DodgeDistance_IsClampedToSafeMaximum()
    {
        Assert.AreEqual(0f, PlayerMovement.ClampDodgeDistance(-1f));
        Assert.AreEqual(12f, PlayerMovement.ClampDodgeDistance(99f));
        Assert.AreEqual(0f, PlayerMovement.ClampDodgeDistance(float.NaN));
    }

    [Test]
    public void DamageNumberHelper_UsesNonNegativeDamageAmount()
    {
        Assert.AreEqual(0, ClientCombatSystem.ResolveDamageNumberAmount(null));
        Assert.AreEqual(0, ClientCombatSystem.ResolveDamageNumberAmount(new EntityDamagedPacket { Amount = -3 }));
        Assert.AreEqual(12, ClientCombatSystem.ResolveDamageNumberAmount(new EntityDamagedPacket { Amount = 12 }));
    }

    [Test]
    public void HealthSnapshotBeforeSpawn_AppliesAfterRegistrationAndDiscardsAfterDespawn()
    {
        const int entityId = 998877;
        var host = new GameObject("CombatSystem");
        var entity = new GameObject("LateSpawnEntity");
        try
        {
            ClientCombatSystem system = host.AddComponent<ClientCombatSystem>();
            MethodInfo received = typeof(ClientCombatSystem).GetMethod(
                "OnEntityHealthReceived", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(received);
            received.Invoke(system, new object[] { new EntityHealthPacket
            {
                EntityId = entityId, CurrentHealth = 17, MaxHealth = 42,
            }});

            NetworkEntityManager.RegisterEntity(entityId, entity);
            system.ApplyPendingHealth(entityId);
            EntityHealth health = entity.GetComponent<EntityHealth>();
            Assert.AreEqual(17, health.CurrentHealth);
            Assert.AreEqual(42, health.MaxHealth);

            system.DiscardPendingHealth(entityId);
            system.ApplyPendingHealth(entityId);
            Assert.AreEqual(17, health.CurrentHealth);
        }
        finally
        {
            NetworkEntityManager.RemoveEntity(entityId, recycle: false);
            Object.DestroyImmediate(host);
            if (entity != null)
                Object.DestroyImmediate(entity);
        }
    }

    [Test]
    public void LocalCombatHealthPackets_UpdateOnlyTheOwnerStatusIncludingDeathAndRevive()
    {
        const int localEntityId = 998878;
        const int remoteEntityId = 998879;
        var clientObject = new GameObject("Client");
        var statusObject = new GameObject("Status");
        var combatObject = new GameObject("Combat");
        var localEntity = new GameObject("LocalEntity");
        var remoteEntity = new GameObject("RemoteEntity");
        try
        {
            Client client = clientObject.AddComponent<Client>();
            ClientStatusSystem status = statusObject.AddComponent<ClientStatusSystem>();
            ClientCombatSystem combat = combatObject.AddComponent<ClientCombatSystem>();
            NetworkEntityManager.RegisterEntity(localEntityId, localEntity);
            NetworkEntityManager.RegisterEntity(remoteEntityId, remoteEntity);
            client.SetLocalEntity(localEntityId);
            MethodInfo healthReceived = typeof(ClientCombatSystem).GetMethod(
                "OnEntityHealthReceived", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo diedReceived = typeof(ClientCombatSystem).GetMethod(
                "OnEntityDiedReceived", BindingFlags.Instance | BindingFlags.NonPublic);

            healthReceived.Invoke(combat, new object[] { new EntityHealthPacket
            {
                EntityId = remoteEntityId, CurrentHealth = 2, MaxHealth = 20,
            }});
            Assert.AreEqual(100, status.CurrentHealth, "remote HP must not alter the local HUD state.");

            healthReceived.Invoke(combat, new object[] { new EntityHealthPacket
            {
                EntityId = localEntityId, CurrentHealth = 37, MaxHealth = 140,
            }});
            Assert.AreEqual(37, status.CurrentHealth);
            Assert.AreEqual(140, status.MaxHealth);

            diedReceived.Invoke(combat, new object[] { new EntityDiedPacket
            {
                EntityId = localEntityId, KillerEntityId = -1,
            }});
            Assert.AreEqual(0, status.CurrentHealth);

            healthReceived.Invoke(combat, new object[] { new EntityHealthPacket
            {
                EntityId = localEntityId, CurrentHealth = 140, MaxHealth = 140,
            }});
            Assert.AreEqual(140, status.CurrentHealth);
        }
        finally
        {
            NetworkEntityManager.RemoveEntity(localEntityId, recycle: false);
            NetworkEntityManager.RemoveEntity(remoteEntityId, recycle: false);
            Object.DestroyImmediate(combatObject);
            Object.DestroyImmediate(statusObject);
            Object.DestroyImmediate(clientObject);
            if (localEntity != null) Object.DestroyImmediate(localEntity);
            if (remoteEntity != null) Object.DestroyImmediate(remoteEntity);
        }
    }

    [Test]
    public void DodgeInvulnerability_BlocksHostileDamageUntilDeadline()
    {
        var target = new GameObject("DodgeInvulnerabilityTarget");
        try
        {
            CombatIdentity identity = CombatIdentity.Ensure(target, CombatFaction.Player);
            EntityHealth health = EntityHealth.Ensure(target);
            health.Initialize(30);
            identity.SetDodgeInvulnerableUntil(Time.unscaledTime + 1f);

            Assert.IsFalse(health.ApplyDamage(8, 7, CombatFaction.Enemy));
            Assert.AreEqual(30, health.CurrentHealth);
        }
        finally
        {
            Object.DestroyImmediate(target);
        }
    }

    /// <summary>
    /// ゾーンを跨いでも HP と投射物の戦闘属性が失われないことを確認します。
    /// backend/gateway/GatewayServer/GatewayControlPackets.cs 側の定義と必ず同じ順序・型であること。
    /// </summary>
    [Test]
    public void NpcTransferPacket_RoundTrips_CombatFields()
    {
        var packet = new NpcTransferPacket
        {
            TargetZoneName       = "Zone2",
            EntityType           = "Entity/Enemy",
            SpawnX               = 1f,
            SpawnY               = 2f,
            SpawnZ               = 3f,
            VelocityX            = 0.5f,
            VelocityY            = 0f,
            VelocityZ            = -0.5f,
            RemainingLifetimeSec = 1.25f,
            CurrentHealth        = 13,
            ProjectileDamage     = 8,
            ProjectileFaction    = (int)CombatFaction.Player,
        };

        NpcTransferPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.EntityType, received.EntityType);
        Assert.AreEqual(packet.RemainingLifetimeSec, received.RemainingLifetimeSec, 0.0001f);
        Assert.AreEqual(packet.CurrentHealth, received.CurrentHealth);
        Assert.AreEqual(packet.ProjectileDamage, received.ProjectileDamage);
        Assert.AreEqual(packet.ProjectileFaction, received.ProjectileFaction);
    }

    [Test]
    public void ClientJoinPacket_RoundTrips_TransferredHealthAndAttack()
    {
        var packet = new ClientJoinPacket
        {
            SessionId = "session-1",
            UserId = "user-1",
            IsZoneTransfer = true,
            CurrentHealth = 37,
            MaxHealth = 100,
            Attack = 15,
            FlatDefense = 3,
        };

        ClientJoinPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.CurrentHealth, received.CurrentHealth);
        Assert.AreEqual(packet.MaxHealth, received.MaxHealth);
        Assert.AreEqual(packet.Attack, received.Attack);
        Assert.AreEqual(packet.FlatDefense, received.FlatDefense);
    }

    [Test]
    public void PlayerCombatStatsUpdatePacket_RoundTrips_AllFields()
    {
        var packet = new PlayerCombatStatsUpdatePacket
        {
            SessionId = "session-test",
            MaxHealth = 150,
            Attack = 22,
            FlatDefense = 3,
        };

        PlayerCombatStatsUpdatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SessionId, received.SessionId);
        Assert.AreEqual(packet.MaxHealth, received.MaxHealth);
        Assert.AreEqual(packet.Attack, received.Attack);
        Assert.AreEqual(packet.FlatDefense, received.FlatDefense);
    }

    [Test]
    public void PlayerVitalsReportPacket_RoundTrips_TransferSequence()
    {
        var packet = new PlayerVitalsReportPacket
        {
            SessionId = "session-vitals",
            CurrentHealth = 47,
            MaxHealth = 120,
            TransferSequence = 8,
        };

        PlayerVitalsReportPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SessionId, received.SessionId);
        Assert.AreEqual(packet.CurrentHealth, received.CurrentHealth);
        Assert.AreEqual(packet.MaxHealth, received.MaxHealth);
        Assert.AreEqual(packet.TransferSequence, received.TransferSequence);
    }

    [Test]
    public void TransferReadyAndMovementSnapshotPackets_RoundTrip_ReadyFence()
    {
        var ready = new TransferReadyPacket
        {
            SessionId = "session-transfer",
            TransferSequence = 8,
            MovementSnapshotFence = 12u,
        };
        var snapshot = new TargetedMovementSnapshotPacket
        {
            SessionId = "session-transfer",
            TransferSequence = 8,
            SnapshotSequence = 13u,
            Payload = new byte[] { 1, 2, 3 },
        };

        TransferReadyPacket receivedReady = RoundTrip(ready);
        TargetedMovementSnapshotPacket receivedSnapshot = RoundTrip(snapshot);

        Assert.AreEqual(ready.MovementSnapshotFence, receivedReady.MovementSnapshotFence);
        Assert.AreEqual(snapshot.SnapshotSequence, receivedSnapshot.SnapshotSequence);
    }

    [Test]
    public void ExecuteSkillPacket_RoundTrips_AllFields()
    {
        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-skill",
            SkillId = "skill_power_strike",
            ExecutionId = 42,
            EffectKind = 1,
            Attack = 20,
            MaxHealth = 120,
            PowerMultiplier = 1.8f,
            DurationSec = 0f,
            Range = 3.0f,
            HalfAngleDeg = 35.0f,
            ValuePercent = 0,
            Distance = 0f,
        };

        ExecuteSkillPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SessionId, received.SessionId);
        Assert.AreEqual(packet.SkillId, received.SkillId);
        Assert.AreEqual(packet.ExecutionId, received.ExecutionId);
        Assert.AreEqual(packet.EffectKind, received.EffectKind);
        Assert.AreEqual(packet.Attack, received.Attack);
        Assert.AreEqual(packet.MaxHealth, received.MaxHealth);
        Assert.AreEqual(packet.PowerMultiplier, received.PowerMultiplier, 0.0001f);
        Assert.AreEqual(packet.DurationSec, received.DurationSec, 0.0001f);
        Assert.AreEqual(packet.Range, received.Range, 0.0001f);
        Assert.AreEqual(packet.HalfAngleDeg, received.HalfAngleDeg, 0.0001f);
        Assert.AreEqual(packet.ValuePercent, received.ValuePercent);
        Assert.AreEqual(packet.Distance, received.Distance, 0.0001f);
    }

    [Test]
    public void ExecuteSkillResultPacket_RoundTrip_PreservesAllFields()
    {
        var packet = new ExecuteSkillResultPacket
        {
            SessionId = "session-1234",
            SkillId = "skill_power_strike",
            ExecutionId = 9876543210L,
            Success = true,
            Reason = "OK",
        };

        var received = RoundTrip(packet);

        Assert.AreEqual(packet.SessionId, received.SessionId);
        Assert.AreEqual(packet.SkillId, received.SkillId);
        Assert.AreEqual(packet.ExecutionId, received.ExecutionId);
        Assert.AreEqual(packet.Success, received.Success);
        Assert.AreEqual(packet.Reason, received.Reason);
    }

    /// <summary>
    /// 実運用と同じ NetPacketProcessor を介して 1 パケットを書き戻し、購読側が受け取った値を返します。
    /// </summary>
    /// <typeparam name="T">対象のパケット型。</typeparam>
    /// <param name="packet">処理対象のパケット。</param>
    /// <returns>読み戻したパケット。</returns>
    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer    = new NetDataWriter();

        processor.Write(writer, packet);

        var reader   = new NetDataReader(writer.Data, 0, writer.Length);
        T   received = null;

        processor.SubscribeReusable<T>(h => { received = h; });
        processor.ReadAllPackets(reader);

        Assert.IsNotNull(received);
        return received;
    }
}
