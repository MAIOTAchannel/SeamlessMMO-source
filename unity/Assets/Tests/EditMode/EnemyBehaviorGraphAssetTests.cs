using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Unity.Behavior;
using UnityEditor;
using UnityEngine;

/// <summary>正式な Unity Behavior authoring asset と runtime subasset の配線を検証する。</summary>
[TestFixture]
public class EnemyBehaviorGraphAssetTests
{
    private const string DefinitionRoot = "Assets/_Shared/Enemy/Definitions/";
    private const string GraphRoot = DefinitionRoot + "BehaviorGraphs/";

    private static readonly object[] GraphCases =
    {
        new object[] { "EnemyDefault", "EnemyDefault_Behavior", typeof(EnemyRangedAttackAction) },
        new object[] { "Enemy01_Slime", "Enemy01_Slime_Behavior", typeof(EnemyMeleeAttackAction) },
        new object[] { "Enemy02_Archer", "Enemy02_Archer_Behavior", typeof(EnemyRangedAttackAction) },
        new object[] { "Enemy03_Guardian", "Enemy03_Guardian_Behavior", typeof(EnemyMeleeAttackAction) },
    };

    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                UnityEngine.Object.DestroyImmediate(obj);
        }
        _createdObjects.Clear();
    }

    [TestCaseSource(nameof(GraphCases))]
    public void AuthoringAsset_HasOneOwnerSelfOneStartAndOrderedBranches(
        string definitionName,
        string graphName,
        Type expectedAttackType)
    {
        string path = GraphRoot + graphName + ".asset";
        UnityEngine.Object mainAsset = AssetDatabase.LoadMainAssetAtPath(path);
        Assert.That(mainAsset, Is.Not.Null, path);
        Assert.That(mainAsset.GetType().FullName, Is.EqualTo("Unity.Behavior.BehaviorAuthoringGraph"));

        object authoringBlackboard = GetProperty(mainAsset, "MainBlackboardAuthoringAsset");
        Assert.That(authoringBlackboard, Is.Not.Null, "authoring Blackboard が必要です。");
        IReadOnlyList<object> variables = Enumerate(GetProperty(authoringBlackboard, "Variables"));
        Assert.That(variables.Count(variable => (string)GetProperty(variable, "Name") == "Self"), Is.EqualTo(1));
        AssertBlackboardVariables(variables);

        IReadOnlyList<object> nodes = Enumerate(GetProperty(mainAsset, "Nodes"));
        object start = nodes.Single(node => GetRuntimeNodeType(node) == TypeOfName("Unity.Behavior.Start"));
        Assert.That(nodes.Count(node => GetRuntimeNodeType(node) == TypeOfName("Unity.Behavior.Start")), Is.EqualTo(1));

        object reactiveRoot = GetSingleConnectedTarget(start);
        Assert.That(GetRuntimeNodeType(reactiveRoot), Is.EqualTo(typeof(EnemyReactivePriorityComposite)));

        IReadOnlyList<object> branches = GetConnectedTargets(reactiveRoot);
        Type[] expected =
        {
            typeof(EnemyDeadStopAction),
            typeof(EnemyFallRecoveryAction),
            typeof(EnemyReturnAction),
            expectedAttackType,
            typeof(EnemyChaseAction),
            typeof(EnemyAcquireTargetAction),
            typeof(EnemyWanderAction),
        };
        CollectionAssert.AreEqual(expected, branches.Select(GetRuntimeNodeType).ToArray());

        float[] xPositions = branches.Select(node => ((Vector2)GetProperty(node, "Position")).x).ToArray();
        Assert.That(xPositions, Is.Ordered.Ascending, "Reactive root の直下枝は左から右へ優先順を示す。");

        EnemyDefinition definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(DefinitionRoot + definitionName + ".asset");
        Assert.That(definition, Is.Not.Null);
        Assert.That(definition.BehaviorGraph, Is.SameAs(GetRuntimeGraph(path)));
    }

    [Test]
    public void RuntimeSubassets_HaveStartRootsAndDefinitionsUseDistinctGraphs()
    {
        var assignedGraphs = new HashSet<BehaviorGraph>();
        foreach (object[] graphCase in GraphCases)
        {
            string definitionName = (string)graphCase[0];
            string graphName = (string)graphCase[1];
            BehaviorGraph runtimeGraph = GetRuntimeGraph(GraphRoot + graphName + ".asset");
            object rootGraph = typeof(BehaviorGraph).GetProperty("RootGraph", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(runtimeGraph);
            Node root = (Node)rootGraph.GetType().GetField("Root", BindingFlags.Instance | BindingFlags.Public)
                .GetValue(rootGraph);

            Assert.That(root.GetType().FullName, Is.EqualTo("Unity.Behavior.Start"));
            Assert.That(((Modifier)root).Child, Is.TypeOf<EnemyReactivePriorityComposite>());
            Assert.That(((Composite)((Modifier)root).Child).Children, Has.Count.EqualTo(7));

            EnemyDefinition definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(DefinitionRoot + definitionName + ".asset");
            Assert.That(assignedGraphs.Add(definition.BehaviorGraph), Is.True, $"{definitionName} が別個の Graph を参照していません。");
        }
    }

    [Test]
    public void GraphAgents_UseSeparateBlackboardInstances()
    {
        BehaviorGraph source = GetRuntimeGraph(GraphRoot + "EnemyDefault_Behavior.asset");
        BehaviorGraphAgent first = CreateAgent("FirstBehaviorAgent", source);
        BehaviorGraphAgent second = CreateAgent("SecondBehaviorAgent", source);

        Assert.That(first.Graph, Is.Not.SameAs(source));
        Assert.That(second.Graph, Is.Not.SameAs(source));
        Assert.That(first.Graph, Is.Not.SameAs(second.Graph));

        Assert.That(first.BlackboardReference.SetVariableValue("TargetEntityId", 101), Is.True);
        Assert.That(second.BlackboardReference.GetVariableValue<int>("TargetEntityId", out int secondTarget), Is.True);
        Assert.That(secondTarget, Is.EqualTo(-1));
    }

    [Test]
    public void SlimeServerEquivalent_InitializesAndTicksItsMeleeGraph()
    {
        EnemyDefinition definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(DefinitionRoot + "Enemy01_Slime.asset");
        Assert.That(definition, Is.Not.Null);

        var owner = new GameObject("ServerEquivalentSlime");
        _createdObjects.Add(owner);
        owner.AddComponent<PlayerMovement>();
        BehaviorGraphAgent agent = owner.AddComponent<BehaviorGraphAgent>();
        agent.enabled = false;
        MeleeEnemy enemy = owner.AddComponent<MeleeEnemy>();

        // EditMode では Awake が自動実行されないため、共有 prefab のサーバー起動後を再現する。
        typeof(EnemyBase).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(enemy, null);
        typeof(EnemyBase).GetField("_isServer", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(enemy, true);

        Assert.DoesNotThrow(() => enemy.Configure(definition, null));
        Assert.That(agent.enabled, Is.True);
        Assert.That(agent.Graph, Is.Not.SameAs(definition.BehaviorGraph));
        Assert.That(typeof(EnemyBase).GetField("_behaviorGraphSource", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(enemy), Is.SameAs(definition.BehaviorGraph));
        Assert.That(agent.BlackboardReference.GetVariableValue<GameObject>("Self", out GameObject self), Is.True);
        Assert.That(self, Is.SameAs(owner));

        Node start = GetStartNode(agent.Graph);
        var root = (EnemyReactivePriorityComposite)((Modifier)start).Child;
        Assert.That(root.Children[3], Is.TypeOf<EnemyMeleeAttackAction>());
        Assert.DoesNotThrow(() =>
        {
            agent.Graph.Start();
            agent.Graph.Tick();
        });
        Assert.That(typeof(EnemyReactivePriorityComposite)
            .GetField("_activeChildIndex", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(root), Is.EqualTo(6), "標的なし Slime は実 graph の Wander 枝を実行する。");
    }

    private BehaviorGraphAgent CreateAgent(string name, BehaviorGraph source)
    {
        var owner = new GameObject(name);
        _createdObjects.Add(owner);
        BehaviorGraphAgent agent = owner.AddComponent<BehaviorGraphAgent>();
        agent.enabled = false;
        agent.Graph = source;
        agent.Init();
        return agent;
    }

    private static void AssertBlackboardVariables(IReadOnlyList<object> variables)
    {
        var expected = new Dictionary<string, Type>
        {
            ["Self"] = typeof(GameObject),
            ["State"] = typeof(int),
            ["Anchor"] = typeof(Vector3),
            ["WanderTarget"] = typeof(Vector3),
            ["TargetEntityId"] = typeof(int),
            ["NextRetargetTime"] = typeof(float),
            ["NextTargetSearchTime"] = typeof(float),
            ["NextAttackReadyTime"] = typeof(float),
            ["AttackReleaseTime"] = typeof(float),
            ["WindupStarted"] = typeof(bool),
            ["AppliedMoveSpeed"] = typeof(float),
        };

        Assert.That(variables.Count, Is.EqualTo(expected.Count));
        foreach (object variable in variables)
        {
            string name = (string)GetProperty(variable, "Name");
            Assert.That(expected.ContainsKey(name), Is.True, $"未定義 Blackboard: {name}");
            Assert.That((Type)GetProperty(variable, "Type"), Is.EqualTo(expected[name]), name);
        }
    }

    private static BehaviorGraph GetRuntimeGraph(string path)
    {
        BehaviorGraph[] graphs = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BehaviorGraph>().ToArray();
        Assert.That(graphs, Has.Length.EqualTo(1), $"runtime BehaviorGraph subasset が必要です: {path}");
        return graphs[0];
    }

    private static Node GetStartNode(BehaviorGraph graph)
    {
        object rootGraph = typeof(BehaviorGraph).GetProperty("RootGraph", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(graph);
        return (Node)rootGraph.GetType().GetField("Root", BindingFlags.Instance | BindingFlags.Public)
            .GetValue(rootGraph);
    }

    private static Type TypeOfName(string fullName)
    {
        Type type = typeof(BehaviorGraph).Assembly.GetType(fullName);
        Assert.That(type, Is.Not.Null, fullName);
        return type;
    }

    private static Type GetRuntimeNodeType(object node)
    {
        object serializableType = GetProperty(node, "NodeType");
        return (Type)GetProperty(serializableType, "Type");
    }

    private static object GetSingleConnectedTarget(object node)
    {
        IReadOnlyList<object> targets = GetConnectedTargets(node);
        Assert.That(targets.Count, Is.EqualTo(1));
        return targets[0];
    }

    private static IReadOnlyList<object> GetConnectedTargets(object node)
    {
        return Enumerate(GetProperty(node, "OutgoingConnections"))
            .Select(port => GetProperty(port, "NodeModel"))
            .ToArray();
    }

    private static IReadOnlyList<object> Enumerate(object value)
    {
        return ((IEnumerable)value).Cast<object>().ToArray();
    }

    private static object GetProperty(object target, string name)
    {
        PropertyInfo property = null;
        for (Type type = target.GetType(); type != null && property == null; type = type.BaseType)
        {
            property = type.GetProperty(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        }
        if (property != null)
            return property.GetValue(target);

        FieldInfo field = null;
        for (Type type = target.GetType(); type != null && field == null; type = type.BaseType)
        {
            field = type.GetField(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        }
        Assert.That(field, Is.Not.Null, $"{target.GetType().FullName}.{name} が見つかりません。");
        return field.GetValue(target);
    }
}
