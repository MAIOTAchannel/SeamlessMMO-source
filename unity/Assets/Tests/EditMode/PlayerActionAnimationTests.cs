using NUnit.Framework;
using UnityEngine;
using UnityEditor;
using UnityEngine.Animations;
using UnityEngine.Playables;
using NetworkPackets.Combat;
using System.Reflection;
using System.Collections.Generic;
using LiteNetLib.Utils;

public sealed class PlayerActionAnimationTests
{
    private GameObject _entity;
    private Animator _animator;
    private PlayerActionAnimationPresenter _presenter;

    private void CreateRealActor()
    {
        _entity = new GameObject("CombatAnimationTest");
        GameObject source = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/ThirdParty/UnityChanSSU/Prefabs/UnityChanSSU_DynCol.prefab");
        Assert.IsNotNull(source);
        GameObject avatar = Object.Instantiate(source, _entity.transform);
        _animator = avatar.GetComponentInChildren<Animator>();
        _animator.runtimeAnimatorController = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>("Assets/_Shared/ThirdParty/UnityChanSSU/Animations/UnityChanLocomotion.controller");
        Assert.IsNotNull(_animator.runtimeAnimatorController);
        Assert.IsTrue(_animator.isHuman);
        _animator.Rebind();
        _animator.Update(0f);
        _animator.SetBool("Grounded", true);
        EntityHealth.Ensure(_entity).Initialize(100);
        _presenter = _entity.AddComponent<PlayerActionAnimationPresenter>();
        _presenter.Initialize();
    }

    [TearDown]
    public void Cleanup()
    {
        if (_presenter != null) DisableForEditorTest();
        if (_entity != null) Object.DestroyImmediate(_entity);
    }

    [Test]
    public void RealAttackStartsImmediatelyAndKeepsRootStatic()
    {
        CreateRealActor();
        _presenter.Play(CombatActionKind.Attack, Vector3.right);
        Assert.IsTrue(_presenter.IsPlayingAction);
        _presenter.AdvanceAnimation(0.25f);
        Assert.AreEqual(0.25f, _presenter.ActionElapsedSeconds, 0.0001f);
        Assert.IsTrue(_presenter.TryGetActionFacing(out Quaternion facing));
        Assert.Less(Vector3.Angle(Vector3.right, facing * Vector3.forward), 0.01f);
        Assert.AreEqual(Vector3.zero, _entity.transform.position);
        Assert.AreEqual(Quaternion.identity, _entity.transform.rotation);
        Assert.IsFalse(_animator.applyRootMotion);
    }

    [Test]
    public void RecoveryClockDoesNotAdvanceDuringAttack()
    {
        CreateRealActor();
        _presenter.Play(CombatActionKind.Attack);
        _presenter.AdvanceAnimation(0.30f);
        object current = Field(_presenter, "_current");
        var recovery = (AnimationClipPlayable)Field(current, "_recovery");
        Assert.AreEqual(0d, recovery.GetTime(), 0.0001d);
        _presenter.AdvanceAnimation(0.20f);
        Assert.AreEqual((0.5d - 13d / 30d) * 1.6d, recovery.GetTime(), 0.003d);
    }

    [Test]
    public void RapidAcceptedAttackCrossfadesPreviousWithoutDelayingNewClock()
    {
        CreateRealActor();
        _presenter.Play(CombatActionKind.Attack);
        _presenter.AdvanceAnimation(0.3f);
        _presenter.Play(CombatActionKind.Attack);
        Assert.IsNotNull(Field(_presenter, "_outgoing"));
        _presenter.AdvanceAnimation(0.04f);
        var mixer = (AnimationMixerPlayable)Field(_presenter, "_actions");
        Assert.Greater(mixer.GetInputWeight(0), 0f);
        Assert.Greater(mixer.GetInputWeight(1), 0f);
        _presenter.AdvanceAnimation(0.21f);
        Assert.AreEqual(0.25f, _presenter.ActionElapsedSeconds, 0.0001f);
        Assert.IsNull(Field(_presenter, "_outgoing"));
    }

    [Test]
    public void RecoveryReturnsToLocomotionAndGraphSurvivesReenable()
    {
        CreateRealActor();
        _presenter.Play(CombatActionKind.Attack);
        _animator.SetFloat("Speed", 3f);
        _presenter.AdvanceAnimation(3f);
        Assert.IsFalse(_presenter.IsPlayingAction);
        DisableForEditorTest();
        _presenter.enabled = false;
        _presenter.enabled = true;
        _presenter.Initialize();
        _presenter.Play(CombatActionKind.Attack);
        _presenter.AdvanceAnimation(0.25f);
        Assert.IsTrue(_presenter.IsPlayingAction);
        Assert.AreEqual(1, System.Array.FindAll(_entity.GetComponentsInChildren<Transform>(true), t => t.name == "CombatSword").Length);
    }

    [Test]
    public void DodgeUsesAcceptedFacingAndDeathStopsAnimation()
    {
        CreateRealActor();
        _presenter.Play(CombatActionKind.Attack);
        _presenter.AdvanceAnimation(0.1f);
        _presenter.Play(CombatActionKind.Dodge, Vector3.right);
        Assert.IsTrue(_presenter.TryGetActionFacing(out Quaternion dodgeFacing));
        Assert.Less(Vector3.Angle(Vector3.right, dodgeFacing * Vector3.forward), 0.01f);
        Assert.IsTrue(_presenter.IsPlayingAction);
        _presenter.StopForDeath();
        Assert.IsTrue(_presenter.IsPlayingDeath);
        _presenter.AdvanceAnimation(3f);
        Assert.IsTrue(_presenter.IsPlayingDeath);
        _entity.GetComponent<EntityHealth>().SetFromServer(0, 100);
        _presenter.Play(CombatActionKind.Attack);
        Assert.IsTrue(_presenter.IsPlayingDeath);
    }

    [Test]
    public void WeaponHasNoPhysicsAndTrailOnlyDuringSwing()
    {
        CreateRealActor();
        Transform sword = System.Array.Find(_entity.GetComponentsInChildren<Transform>(), t => t.name == "CombatSword");
        Assert.IsNotNull(sword);
        Assert.IsEmpty(sword.GetComponentsInChildren<Collider>());
        TrailRenderer trail = sword.GetComponentInChildren<TrailRenderer>();
        _presenter.Play(CombatActionKind.Attack);
        _presenter.AdvanceAnimation(0.1f);
        Assert.IsFalse(trail.emitting);
        _presenter.AdvanceAnimation(0.15f);
        Assert.IsTrue(trail.emitting);
        _presenter.AdvanceAnimation(0.1f);
        Assert.IsFalse(trail.emitting);
    }

    [Test]
    public void AttackDoesNotCreateAnExtraWorldStatusObject()
    {
        CreateRealActor();

        _presenter.Play(CombatActionKind.Attack);

        Assert.IsNull(GameObject.Find($"ActionStatusVisual_{_entity.transform.GetInstanceID()}"));
        Assert.IsNull(GameObject.Find($"ActionStatusLabel_{_entity.transform.GetInstanceID()}"));
        Assert.IsTrue(_presenter.IsPlayingAction);
    }

    [Test]
    public void DeathCollapsesAndHoldsPoseUntilSameIdHealthRevives()
    {
        CreateRealActor();
        const int entityId = 187654321;
        NetworkEntityManager.RegisterEntity(entityId, _entity);
        var receiver = _entity.AddComponent<ClientCombatSystem>();
        var processor = new NetPacketProcessor();
        receiver.RegisterPacketHandlers(processor);
        try
        {
            SendPacket(processor, new EntityDiedPacket { EntityId = entityId, KillerEntityId = -1 });
            for (int i = 0; i < 90; i++) _presenter.AdvanceAnimation(1f / 30f);
            Assert.IsTrue(_presenter.IsPlayingDeath);
            Transform head = _animator.GetBoneTransform(HumanBodyBones.Head);
            Assert.Less(head.position.y, 0.6f, "Death must visibly collapse, not return to idle.");
            Vector3 held = head.position;
            _presenter.AdvanceAnimation(1f);
            Assert.Less(Vector3.Distance(held, head.position), 0.001f);
            SendPacket(processor, new EntityHealthPacket { EntityId = entityId, CurrentHealth = 100, MaxHealth = 100 });
            Assert.IsFalse(_presenter.IsPlayingDeath);
            for (int i = 0; i < 30; i++) _presenter.AdvanceAnimation(1f / 30f);
            Assert.Greater(head.position.y, 1f);
            _presenter.Play(CombatActionKind.Attack);
            Assert.IsTrue(_presenter.IsPlayingAction);
        }
        finally
        {
            ((Dictionary<int, GameObject>)typeof(NetworkEntityManager).GetField("entities", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null)).Remove(entityId);
        }
    }

    [Test]
    public void DodgeAndDeathStayAtGroundThroughoutAnimation()
    {
        CreateRealActor();
        foreach (bool death in new[] { false, true })
        {
            if (death) _presenter.StopForDeath();
            else _presenter.Play(CombatActionKind.Dodge);
            for (int i = 0; i < (death ? 360 : 120); i++)
            {
                _presenter.AdvanceAnimation(1f / 120f);
                float lowest = LowestSkinY();
                Assert.That(lowest, Is.InRange(-0.06f, 0.06f), $"{(death ? "death" : "dodge")} frame {i}: mesh ground contact");
                Assert.AreEqual(Vector3.zero, _entity.transform.position);
            }
        }
    }

    private float LowestSkinY()
    {
        Mesh mesh = new();
        float lowest = float.PositiveInfinity;
        try
        {
            foreach (var skin in _entity.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                skin.BakeMesh(mesh);
                foreach (Vector3 vertex in mesh.vertices)
                    lowest = Mathf.Min(lowest, skin.transform.TransformPoint(vertex).y);
                mesh.Clear();
            }
        }
        finally { Object.DestroyImmediate(mesh); }
        return lowest;
    }

    [Test]
    public void ReenabledDeadActorRestoresDeathAndCanRevive()
    {
        CreateRealActor();
        _entity.GetComponent<EntityHealth>().SetFromServer(0, 100);
        _presenter.StopForDeath();
        DisableForEditorTest();
        _presenter.Initialize();
        Assert.IsTrue(_presenter.IsPlayingDeath);
        _entity.GetComponent<EntityHealth>().SetFromServer(100, 100);
        _presenter.Revive();
        _presenter.Play(CombatActionKind.Dodge);
        Assert.IsTrue(_presenter.IsPlayingAction);
        Assert.IsFalse(_presenter.IsPlayingDeath);
    }

    private static void SendPacket<T>(NetPacketProcessor processor, T packet) where T : class, new()
    {
        var writer = new NetDataWriter();
        processor.Write(writer, packet);
        processor.ReadAllPackets(new NetDataReader(writer.CopyData()));
    }

    private static object Field(object obj, string name) => obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(obj);
    private void DisableForEditorTest() => _presenter.ReleaseAnimation();

    [Test]
    public void MissingAnimatorDoesNotStartAction()
    {
        var entity = new GameObject("ActionFacing");
        try
        {
            var presenter = entity.AddComponent<PlayerActionAnimationPresenter>();
            presenter.Play(NetworkPackets.Combat.CombatActionKind.Attack, Vector3.right);
            Assert.IsFalse(presenter.TryGetActionFacing(out _));
        }
        finally { Object.DestroyImmediate(entity); }
    }

    [Test]
    public void Presenter_Ensure_IsIdempotent()
    {
        var entity = new GameObject("ActionEnsure");
        try
        {
            Assert.AreSame(PlayerActionAnimationPresenter.Ensure(entity), PlayerActionAnimationPresenter.Ensure(entity));
        }
        finally { Object.DestroyImmediate(entity); }
    }
}
