using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Unity.Behavior;
using UnityEngine;

/// <summary>Unity Behavior 移行後も個体状態と攻撃委譲が独立していることを検証する。</summary>
[TestFixture]
public class EnemyBehaviorRuntimeTests
{
    private readonly List<UnityEngine.Object> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (UnityEngine.Object obj in _createdObjects)
        {
            if (obj != null)
                UnityEngine.Object.DestroyImmediate(obj);
        }
        _createdObjects.Clear();
    }

    [Test]
    public void Blackboard_IsNotSharedBetweenEnemyInstances()
    {
        var first = new EnemyBlackboard(null, new Vector3(1f, 0f, 0f));
        var second = new EnemyBlackboard(null, new Vector3(2f, 0f, 0f));

        first.State = EnemyBase.EnemyState.Attack;
        first.TargetEntityId = 10;
        first.AttackableEntityIds.Add(10);

        Assert.That(second.State, Is.EqualTo(EnemyBase.EnemyState.Wander));
        Assert.That(second.TargetEntityId, Is.EqualTo(-1));
        Assert.That(second.AttackableEntityIds, Is.Empty);
        Assert.That(second.Anchor, Is.EqualTo(new Vector3(2f, 0f, 0f)));
    }

    [Test]
    public void Definition_UsesOnlyUnityBehaviorGraphReference()
    {
        var definition = ScriptableObject.CreateInstance<EnemyDefinition>();
        _createdObjects.Add(definition);

        PropertyInfo[] properties = typeof(EnemyDefinition).GetProperties(BindingFlags.Instance | BindingFlags.Public);
        Assert.That(properties.Select(property => property.Name), Does.Contain(nameof(EnemyDefinition.BehaviorGraph)));
        Assert.That(properties.Select(property => property.Name), Has.None.Contains("Tree"));
        Assert.That(definition.BehaviorGraph, Is.Null);
    }

    [Test]
    public void ClientConfigure_DoesNotInitializeOrEnableBehaviorAgent()
    {
        Assert.That(Server.Instance, Is.Null, "EditMode では Server が存在しない前提で検証する。");

        var enemyObject = new GameObject("ClientEnemy");
        _createdObjects.Add(enemyObject);
        enemyObject.AddComponent<PlayerMovement>();
        BehaviorGraphAgent agent = enemyObject.AddComponent<BehaviorGraphAgent>();
        EnemyBase enemy = enemyObject.AddComponent<MeleeEnemy>();
        typeof(EnemyBase).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(enemy, null);

        Assert.That(enemy.enabled, Is.False, "クライアント側 EnemyBase は Awake で停止する。");
        Assert.That(agent.enabled, Is.False, "初回 Agent tick 前に停止する。");

        Assert.DoesNotThrow(() => enemy.Configure(null, null));
        Assert.That(agent.enabled, Is.False, "Configure 後も Agent を有効化しない。");
        Assert.That(typeof(EnemyBase).GetField("_blackboard", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(enemy), Is.Null, "クライアントでは公式 Blackboard instance を作らない。");
    }

    [Test]
    public void RuntimeNodes_AreIndependentUnityBehaviorTypes()
    {
        Assert.That(typeof(EnemyReactivePriorityComposite).IsSubclassOf(typeof(Composite)), Is.True);
        Assert.That(typeof(EnemyAttackAction).IsSubclassOf(typeof(Unity.Behavior.Action)), Is.True);
        Assert.That(typeof(EnemyIsDeadCondition).IsSubclassOf(typeof(Condition)), Is.True);
        Assert.That(typeof(EnemyAcquireTargetAction).IsSubclassOf(typeof(EnemyBehaviorActionBase)), Is.True);
    }

    [Test]
    public void ReactivePriority_SelectsAliveLowerBranchThenInterruptsItForHigherBranch()
    {
        var highPriority = new TestGuardAction { IsAvailable = false };
        var lowPriority = new TestGuardAction { IsAvailable = true };
        var root = new EnemyReactivePriorityComposite();
        root.Add(highPriority);
        root.Add(lowPriority);

        BehaviorGraph graph = CreateTestGraph(root);
        graph.Start();
        graph.Tick();

        Assert.That(lowPriority.StartCount, Is.EqualTo(1), "alive 時は Dead guard が Failure となり下位枝を選ぶ。");
        Assert.That(lowPriority.EndCount, Is.Zero);

        highPriority.IsAvailable = true;
        graph.Tick();

        Assert.That(highPriority.ProbeCount, Is.EqualTo(2), "上位 guard は毎 tick 再評価される。");
        Assert.That(highPriority.StartCount, Is.EqualTo(1), "選択されるまで上位枝の Action は開始しない。");
        Assert.That(lowPriority.EndCount, Is.EqualTo(1), "上位枝が選ばれると下位 Running 枝を中断する。");
        UnityEngine.Object.DestroyImmediate(graph);
    }

    [Test]
    public void ReactivePriority_ContinuesPastFailureWithoutSameTickWakeLoop()
    {
        var failingBranch = new TestFailingBranchAction();
        var lowerRunningBranch = new TestGuardAction { IsAvailable = true };
        var root = new EnemyReactivePriorityComposite();
        root.Add(failingBranch);
        root.Add(lowerRunningBranch);

        BehaviorGraph graph = CreateTestGraph(root);
        graph.Start();

        Assert.DoesNotThrow(() => graph.Tick());
        Assert.That(failingBranch.StartCount, Is.EqualTo(1), "Failure 枝は同一 tick に再起動しない。");
        Assert.That(lowerRunningBranch.StartCount, Is.EqualTo(1), "Failure 後も同じ評価で下位 Running 枝を選択する。");
        UnityEngine.Object.DestroyImmediate(graph);
    }

    [TestCase(typeof(EnemyMeleeAttackAction), typeof(RangedEnemy))]
    [TestCase(typeof(EnemyRangedAttackAction), typeof(MeleeEnemy))]
    public void SpecializedAttackActions_FailForTheWrongEnemySubclass(Type actionType, Type enemyType)
    {
        var enemyObject = new GameObject("WrongAttackEnemy");
        _createdObjects.Add(enemyObject);
        enemyObject.AddComponent<PlayerMovement>();
        EnemyBase enemy = (EnemyBase)enemyObject.AddComponent(enemyType);
        var board = new EnemyBlackboard(null, Vector3.zero) { State = EnemyBase.EnemyState.Attack };
        typeof(EnemyBase).GetField("_blackboard", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(enemy, board);

        var action = (Unity.Behavior.Action)Activator.CreateInstance(actionType);
        BehaviorGraph graph = CreateTestGraph(action, enemyObject);
        MethodInfo start = typeof(EnemyAttackAction).GetMethod("OnStart", BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.That((Node.Status)start.Invoke(action, null), Is.EqualTo(Node.Status.Failure));
        UnityEngine.Object.DestroyImmediate(graph);
    }

    [Test]
    public void AttackStrategy_DelegatesThroughEnemyBaseCompatibilityEntryPoint()
    {
        var enemyObject = new GameObject("MeleeEnemy");
        _createdObjects.Add(enemyObject);
        enemyObject.AddComponent<PlayerMovement>();
        MeleeEnemy enemy = enemyObject.AddComponent<MeleeEnemy>();

        MethodInfo method = typeof(EnemyBase).GetMethod("ExecuteAttack", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        Assert.DoesNotThrow(() => method.Invoke(enemy, new object[] { null }));
    }

    private BehaviorGraph CreateTestGraph(Node root, GameObject owner = null)
    {
        BehaviorGraph graph = ScriptableObject.CreateInstance<BehaviorGraph>();
        _createdObjects.Add(graph);

        Type moduleType = typeof(BehaviorGraph).Assembly.GetType("Unity.Behavior.BehaviorGraphModule");
        Assert.That(moduleType, Is.Not.Null);
        object module = Activator.CreateInstance(moduleType, nonPublic: true);
        moduleType.GetField("Root", BindingFlags.Instance | BindingFlags.Public).SetValue(module, root);

        Type listType = typeof(List<>).MakeGenericType(moduleType);
        var modules = (IList)Activator.CreateInstance(listType);
        modules.Add(module);
        typeof(BehaviorGraph).GetField("Graphs", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(graph, modules);

        owner ??= new GameObject("ReactivePriorityTestOwner");
        if (!_createdObjects.Contains(owner))
            _createdObjects.Add(owner);
        typeof(BehaviorGraph).GetMethod("InitializeInstance", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(graph, new object[] { owner });
        return graph;
    }

    [Serializable]
    private sealed class TestGuardAction : Unity.Behavior.Action, IEnemyReactiveBranch
    {
        public bool IsAvailable;
        public int StartCount;
        public int EndCount;
        public int ProbeCount;

        public bool CanRun
        {
            get
            {
                ProbeCount++;
                return IsAvailable;
            }
        }

        protected override Status OnStart()
        {
            StartCount++;
            return IsAvailable ? Status.Running : Status.Failure;
        }

        protected override Status OnUpdate() => IsAvailable ? Status.Running : Status.Failure;

        protected override void OnEnd()
        {
            EndCount++;
        }
    }

    [Serializable]
    private sealed class TestFailingBranchAction : Unity.Behavior.Action, IEnemyReactiveBranch
    {
        public int StartCount;

        public bool CanRun => true;

        protected override Status OnStart()
        {
            StartCount++;
            return Status.Failure;
        }
    }
}
